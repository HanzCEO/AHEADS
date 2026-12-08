"""Pocket TTS sidecar for Mission Gunner's localhost voice protocol."""

import argparse
from collections import OrderedDict, deque
from contextlib import closing
import ctypes
from ctypes import wintypes
from dataclasses import dataclass, field
from importlib.resources import files
import json
import msvcrt
import os
from pathlib import Path
import secrets
import socket
import sys
import tempfile
from threading import Condition, Event, Thread
from time import monotonic

import torch
import yaml
from pocket_tts import TTSModel, export_model_state


ROOT = Path(__file__).resolve().parent
VARIANT = "english_18m_refl_2026-10"
MAX_QUEUED = 8
STALE_SECONDS = 8
MAX_CACHED_LINES = 64
MAX_AUDIO_SECONDS = 30
PREWARM_TIMEOUT = 15 * 60


def log(message):
    print(f"[voice] {message}", file=sys.stderr, flush=True)


def load_model():
    source = files("pocket_tts").joinpath(f"config/{VARIANT}.yaml")
    config = yaml.safe_load(source.read_text(encoding="utf-8"))
    config["weights_path"] = (ROOT / "model.safetensors").as_posix()
    config.pop("weights_path_without_voice_cloning", None)
    config["flow_lm"]["lookup_table"]["tokenizer_path"] = (ROOT / "tokenizer.model").as_posix()
    with tempfile.TemporaryDirectory(prefix="missiongunner-voice-") as directory:
        path = Path(directory) / "model.yaml"
        path.write_text(yaml.safe_dump(config), encoding="utf-8")
        return TTSModel.load_model(config=path)


def state_path(voice, stressed):
    suffix = "_stressed" if stressed else ""
    return ROOT / "voices" / f"voice_{voice}{suffix}.safetensors"


def prepare(references, manifest):
    actors = json.loads(manifest.read_text(encoding="utf-8-sig"))["voices"]
    model = load_model()
    (ROOT / "voices").mkdir(exist_ok=True)
    genders = []
    for index, actor in enumerate(actors):
        if actor["id"] != index:
            raise ValueError("voice IDs must be contiguous")
        genders.append(actor["gender"][0])
        calm = references / f"voice_{index}.wav"
        stressed = references / f"voice_{index}_stressed.wav"
        for is_stressed in (False, True):
            reference = stressed if is_stressed and stressed.is_file() else calm
            state = model.get_state_for_audio_prompt(reference)
            export_model_state(state, state_path(index, is_stressed))

    if not genders:
        raise ValueError("no reference voices")
    ready = ROOT / "ready.tmp"
    ready.write_text(json.dumps(genders), encoding="utf-8")
    ready.replace(ROOT / "ready")
    log(f"prepared {len(genders)} Pocket TTS voices")


def watch_parent(pid):
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.OpenProcess.argtypes = (wintypes.DWORD, wintypes.BOOL, wintypes.DWORD)
    kernel.OpenProcess.restype = wintypes.HANDLE
    kernel.WaitForSingleObject.argtypes = (wintypes.HANDLE, wintypes.DWORD)
    kernel.CloseHandle.argtypes = (wintypes.HANDLE,)
    handle = kernel.OpenProcess(0x00100000, False, pid)  # SYNCHRONIZE
    if not handle:
        raise ctypes.WinError(ctypes.get_last_error())

    def wait():
        kernel.WaitForSingleObject(handle, 0xFFFFFFFF)
        kernel.CloseHandle(handle)
        os._exit(0)

    Thread(target=wait, daemon=True, name="parent watch").start()

    def watch_pipe():
        # The plugin closes this pipe when the voice setting changes, including during startup.
        sys.stdin.buffer.read()
        os._exit(0)

    Thread(target=watch_pipe, daemon=True, name="host pipe watch").start()


@dataclass
class Request:
    ident: int
    voice: int
    stressed: bool
    text: str
    created: float = field(default_factory=monotonic)
    cancelled: Event = field(default_factory=Event)


def serve(connection, model, states, genders):
    connection.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
    connection.sendall(f"VOICES {len(genders)} {' '.join(genders)}\n".encode())
    queue = deque()
    changed = Condition()
    active = None
    closed = False
    # Only the synthesis thread writes to the socket. Dropped IDs are reported
    # by that thread before it starts another line.
    dropped = {}
    cache = OrderedDict()

    def send(message, pcm=b""):
        connection.sendall(message.encode() + b"\n" + pcm)

    def speak(request):
        key = (request.voice, request.stressed, request.text)
        if key in cache:
            cache.move_to_end(key)
            return cache[key]

        audio = []
        samples = 0
        with closing(model.generate_audio_stream(states[request.voice][request.stressed], request.text)) as chunks:
            for chunk in chunks:
                if request.cancelled.is_set():
                    return None
                if monotonic() - request.created > STALE_SECONDS:
                    return None
                count = chunk.numel()
                samples += count
                if samples > model.sample_rate * MAX_AUDIO_SECONDS:
                    raise ValueError("line exceeds the audio length limit")
                if count:
                    audio.append(chunk)
        if not audio:
            raise ValueError("empty audio")

        # Convert and copy the complete line once to avoid synchronizing CUDA for each frame.
        pcm = (torch.cat(audio).float().clamp(-1, 1) * 32767).round().short().cpu()
        data = pcm.numpy().astype("<i2", copy=False).tobytes()
        cache[key] = data
        if len(cache) > MAX_CACHED_LINES:
            cache.popitem(last=False)
        return data

    def work():
        nonlocal active
        try:
            while True:
                with changed:
                    changed.wait_for(lambda: closed or queue or dropped)
                    if closed:
                        return
                    failures = list(dropped.items())
                    dropped.clear()
                    active = queue.popleft() if queue else None
                    request = active
                for ident, reason in failures:
                    send(f"FAIL {ident} {reason}")
                if request is None:
                    continue
                failure = None
                pcm = None
                started = monotonic()
                if monotonic() - request.created > STALE_SECONDS:
                    failure = "stale"
                elif not request.cancelled.is_set():
                    try:
                        pcm = speak(request)
                    except OSError:
                        raise
                    except Exception as error:
                        log(f"say {request.ident} failed: {error}")
                        failure = "synthesis failed"
                with changed:
                    active = None
                    if request.cancelled.is_set():
                        failure = "cleared"
                if failure is None and (pcm is None or monotonic() - request.created > STALE_SECONDS):
                    failure = "stale"
                if failure:
                    send(f"FAIL {request.ident} {failure}")
                else:
                    send(f"AUDIO {request.ident} {model.sample_rate} {len(pcm) // 2}", pcm)
                    log(f"say {request.ident} voice {request.voice}: {len(pcm) * 500 // model.sample_rate} ms audio"
                        f" in {round((monotonic() - started) * 1000)} ms")
        except OSError:
            try:
                connection.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass

    worker = Thread(target=work, name="Pocket TTS synthesis", daemon=True)
    worker.start()
    try:
        with connection.makefile("rb") as reader:
            while raw := reader.readline(4096):
                if not raw.endswith(b"\n"):
                    break
                line = raw.decode("utf-8").strip()
                if line == "CLEAR":
                    with changed:
                        if active is not None:
                            active.cancelled.set()
                        for request in queue:
                            dropped[request.ident] = "cleared"
                        queue.clear()
                        changed.notify()
                    continue

                try:
                    command, ident, voice, stress, text = line.split(" ", 4)
                    request = Request(int(ident), int(voice), float(stress) >= 0.5, text)
                    if command != "SAY" or not 0 <= request.voice < len(states) or not text.strip():
                        raise ValueError()
                except ValueError:
                    log("invalid voice request")
                    continue

                with changed:
                    if len(queue) == MAX_QUEUED:
                        dropped[queue.popleft().ident] = "dropped"
                    queue.append(request)
                    changed.notify()
    finally:
        with changed:
            closed = True
            if active is not None:
                active.cancelled.set()
            changed.notify()
        try:
            connection.shutdown(socket.SHUT_RDWR)
        except OSError:
            pass
        worker.join()


def run(device_name, prewarm):
    device = torch.device(device_name)
    if device.type == "cuda":
        cuda_available = torch.cuda.is_available() and (device.index or 0) < torch.cuda.device_count()
        if prewarm and not cuda_available:
            raise RuntimeError(f"CUDA device {device} is unavailable")
        if cuda_available:
            torch.set_float32_matmul_precision("high")
        else:
            log(f"CUDA device {device} unavailable; using CPU")
            device = torch.device("cpu")
    genders = json.loads((ROOT / "ready").read_text(encoding="utf-8"))
    model = load_model().to(device).eval()
    states = [
        tuple(model.get_state_for_audio_prompt(state_path(voice, stressed)) for stressed in (False, True))
        for voice in range(len(genders))
    ]
    model.generate_audio(states[0][False], "Squad, ready to move. Stay with the team.")
    model.generate_audio(states[0][True], "Contact, enemy infantry bearing two eight zero, one hundred meters!")
    log(f"Pocket TTS 18.2M ReFL ready on {device}, {len(genders)} voices")
    if device.type == "cuda":
        log(f"CUDA allocator holding {torch.cuda.memory_reserved(device) // (1024 ** 2)} MiB after warm-up")
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        listener.listen(1)
        port = listener.getsockname()[1]
        if prewarm:
            connection = accept_prewarmed(listener, device_name, port)
        else:
            print(f"READY {port}", flush=True)
            connection, _ = listener.accept()
        if connection is None:
            return
        with connection:
            serve(connection, model, states, genders)


def accept_prewarmed(listener, device, port):
    token = secrets.token_hex(24)
    marker = ROOT / "prewarmed"
    temporary = marker.with_suffix(".tmp")
    temporary.write_text(f"{device} {port} {token}\n", encoding="ascii")
    temporary.replace(marker)
    log(f"Ready for Ravenfield on {device}. Waiting up to {PREWARM_TIMEOUT // 60} minutes for Squad Voices.")
    try:
        deadline = monotonic() + PREWARM_TIMEOUT
        while monotonic() < deadline:
            listener.settimeout(max(0.001, deadline - monotonic()))
            try:
                connection, _ = listener.accept()
            except TimeoutError:
                break
            try:
                connection.settimeout(2)
                with connection.makefile("rb") as reader:
                    authenticated = secrets.compare_digest(reader.readline(128), f"ATTACH {token}\n".encode("ascii"))
                if authenticated:
                    connection.settimeout(None)
                    log("Ravenfield connected to the prewarmed voice server")
                    return connection
            except OSError:
                pass
            connection.close()
        log("Prewarm timed out waiting for Squad Voices")
    finally:
        marker.unlink(missing_ok=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--parent", type=int)
    parser.add_argument("--device", default="cpu")
    parser.add_argument("--prewarm", action="store_true")
    parser.add_argument("--prepare", nargs=2, type=Path, metavar=("REFERENCES", "MANIFEST"))
    args = parser.parse_args()
    torch.set_num_threads(2)
    if args.prepare:
        prepare(*args.prepare)
    elif args.prewarm:
        # Hold the lock through the game session so a second warm-up cannot replace our marker.
        with (ROOT / "prewarm.lock").open("a+b") as lock:
            lock.seek(0)
            try:
                msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
            except OSError:
                parser.error("a prewarmed voice server is already running")
            run(args.device, prewarm=True)
    else:
        if args.parent:
            watch_parent(args.parent)
        run(args.device, prewarm=False)


if __name__ == "__main__":
    main()
