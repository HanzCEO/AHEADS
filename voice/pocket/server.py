"""Pocket TTS sidecar for Mission Gunner's localhost voice protocol."""

import argparse
from collections import OrderedDict, deque
from contextlib import closing
import ctypes
from ctypes import wintypes
from dataclasses import dataclass, field
from importlib.resources import files
import json
import os
from pathlib import Path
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
RADIO_LANGUAGES = ("french", "german")
WARM_LINES = {
    "english": ("Squad, ready to move. Stay with the team.",
                "Contact, enemy infantry bearing two eight zero, one hundred meters!"),
    "french": ("Section prête. Restez groupés.",
               "Contact, infanterie ennemie, cap deux huit zéro, cent mètres !"),
    "german": ("Trupp bereit. Bleibt zusammen.",
               "Feindkontakt, Peilung zwei acht null, einhundert Meter!"),
}
MAX_QUEUED = 8
STALE_SECONDS = 8
MAX_CACHED_LINES = 64
MAX_AUDIO_SECONDS = 30


def log(message):
    print(f"[voice] {message}", file=sys.stderr, flush=True)


def language_root(language):
    return ROOT if language == "english" else ROOT / "languages" / language


def load_model(language="english"):
    variant = VARIANT if language == "english" else language
    root = language_root(language)
    source = files("pocket_tts").joinpath(f"config/{variant}.yaml")
    config = yaml.safe_load(source.read_text(encoding="utf-8"))
    config["weights_path"] = (root / "model.safetensors").as_posix()
    config.pop("weights_path_without_voice_cloning", None)
    config["flow_lm"]["lookup_table"]["tokenizer_path"] = (root / "tokenizer.model").as_posix()
    with tempfile.TemporaryDirectory(prefix="missiongunner-voice-") as directory:
        path = Path(directory) / "model.yaml"
        path.write_text(yaml.safe_dump(config), encoding="utf-8")
        return TTSModel.load_model(config=path)


def state_path(voice, stressed, language="english"):
    suffix = "_stressed" if stressed else ""
    return language_root(language) / "voices" / f"voice_{voice}{suffix}.safetensors"


def prepare(references, manifest, language):
    actors = json.loads(manifest.read_text(encoding="utf-8-sig"))["voices"]
    root = language_root(language)
    model = load_model(language)
    (root / "voices").mkdir(exist_ok=True)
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
            export_model_state(state, state_path(index, is_stressed, language))

    if not genders:
        raise ValueError("no reference voices")
    ready = root / "ready.tmp"
    ready.write_text(json.dumps(genders), encoding="utf-8")
    ready.replace(root / "ready")
    log(f"prepared {len(genders)} Pocket TTS voices for {language}")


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
    language: str = "english"
    created: float = field(default_factory=monotonic)
    cancelled: Event = field(default_factory=Event)


def serve(connection, models, genders):
    connection.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
    languages = " ".join(language for language in models if language != "english")
    connection.sendall(f"VOICES {len(genders)} {' '.join(genders)} {languages}\n".encode())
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
        model, states = models[request.language]
        key = (request.language, request.voice, request.stressed, request.text)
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
        result = (model.sample_rate, data)
        cache[key] = result
        if len(cache) > MAX_CACHED_LINES:
            cache.popitem(last=False)
        return result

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
                audio = None
                started = monotonic()
                if monotonic() - request.created > STALE_SECONDS:
                    failure = "stale"
                elif not request.cancelled.is_set():
                    try:
                        audio = speak(request)
                    except OSError:
                        raise
                    except Exception as error:
                        log(f"say {request.ident} failed: {error}")
                        failure = "synthesis failed"
                with changed:
                    active = None
                    if request.cancelled.is_set():
                        failure = "cleared"
                if failure is None and (audio is None or monotonic() - request.created > STALE_SECONDS):
                    failure = "stale"
                if failure:
                    send(f"FAIL {request.ident} {failure}")
                else:
                    rate, pcm = audio
                    send(f"AUDIO {request.ident} {rate} {len(pcm) // 2}", pcm)
                    log(f"say {request.ident} {request.language} voice {request.voice}: {len(pcm) * 500 // rate} ms audio"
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
                    language = "english"
                    if command == "SAYLANG":
                        language, text = text.split(" ", 1)
                    request = Request(int(ident), int(voice), float(stress) >= 0.5, text, language)
                    if (command not in {"SAY", "SAYLANG"} or language not in models or
                            not 0 <= request.voice < len(genders) or not text.strip()):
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


def load_and_warm(device, voice_count, language="english"):
    model = load_model(language).to(device).eval()
    states = [
        tuple(model.get_state_for_audio_prompt(state_path(voice, stressed, language)) for stressed in (False, True))
        for voice in range(voice_count)
    ]
    model.generate_audio(states[0][False], WARM_LINES[language][0])
    model.generate_audio(states[0][True], WARM_LINES[language][1])
    return model, states


def warm_for_device(device, voice_count):
    if device.type == "cuda":
        if torch.cuda.is_available() and (device.index or 0) < torch.cuda.device_count():
            torch.set_float32_matmul_precision("high")
        else:
            log(f"CUDA device {device} unavailable; using CPU")
            device = torch.device("cpu")
    try:
        model, states = load_and_warm(device, voice_count)
        return device, model, states
    except (RuntimeError, OSError) as error:
        if device.type != "cuda":
            raise
        log(f"CUDA startup failed: {error}; retrying Pocket TTS on CPU")

    try:
        torch.cuda.empty_cache()
    except RuntimeError as error:
        log(f"CUDA cache cleanup failed: {error}")
    torch.set_float32_matmul_precision("highest")
    device = torch.device("cpu")
    model, states = load_and_warm(device, voice_count)
    return device, model, states


def run(device_name):
    genders = json.loads((ROOT / "ready").read_text(encoding="utf-8"))
    device, model, states = warm_for_device(torch.device(device_name), len(genders))
    log(f"Pocket TTS 18.2M ReFL ready on {device}, {len(genders)} voices")
    models = {"english": (model, states)}
    for language in RADIO_LANGUAGES:
        stamp = language_root(language) / "ready"
        if not stamp.is_file():
            continue
        try:
            if json.loads(stamp.read_text(encoding="utf-8")) != genders:
                raise ValueError("voice manifest differs from the main pack")
            models[language] = load_and_warm(torch.device("cpu"), len(genders), language)
            log(f"Pocket TTS {language} ready on CPU")
        except (OSError, ValueError, RuntimeError) as error:
            log(f"could not start {language} radio: {error}")
    if device.type == "cuda":
        log(f"CUDA allocator holding {torch.cuda.memory_reserved(device) // (1024 ** 2)} MiB after warm-up")
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        listener.listen(1)
        print(f"READY {listener.getsockname()[1]}", flush=True)
        connection, _ = listener.accept()
        with connection:
            serve(connection, models, genders)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--parent", type=int)
    parser.add_argument("--device", default="cpu")
    parser.add_argument("--prepare", nargs=2, type=Path, metavar=("REFERENCES", "MANIFEST"))
    parser.add_argument("--language", choices=("english", *RADIO_LANGUAGES), default="english")
    args = parser.parse_args()
    torch.set_num_threads(2)
    if args.prepare:
        prepare(*args.prepare, args.language)
    else:
        if args.parent:
            watch_parent(args.parent)
        run(args.device)


if __name__ == "__main__":
    main()
