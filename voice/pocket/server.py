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
import subprocess
import sys
import tempfile
from threading import Condition, Event, Lock, Thread
from time import monotonic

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
# A cached line is replayed in blocks of this size, the same shape as a generated one.
CACHE_BLOCK_SECONDS = 0.25
MAX_WORKERS = 3
DEFAULT_WORKERS = 2

def log(message):
    print(f"[voice] {message}", file=sys.stderr, flush=True)

def language_root(language):
    return ROOT if language == "english" else ROOT / "languages" / language

def load_model(language="english"):
    import torch  # noqa: F401  (pocket_tts needs torch imported first)
    import yaml
    from pocket_tts import TTSModel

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
    from pocket_tts import export_model_state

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

def watch_parent(pid, watch_stdin):
    """Exits this process when the game exits or closes the pipe it started us with."""
    if pid:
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

    if not watch_stdin:
        return

    def watch_pipe():
        # The plugin closes this pipe when the voice setting changes, including during startup.
        sys.stdin.buffer.read()
        os._exit(0)

    Thread(target=watch_pipe, daemon=True, name="host pipe watch").start()

def to_pcm(chunk):
    """One block of a generated line as signed 16 bit little endian samples."""
    pcm = (chunk.float().clamp(-1, 1) * 32767).round().short().cpu()
    return pcm.numpy().astype("<i2", copy=False).tobytes()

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
    """One connection, one synthesis worker, audio streamed block by block."""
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
    # A block is a header and its payload, and both go out under one lock, so
    # blocks from two workers can never interleave inside a payload.
    write_lock = Lock()

    def send(header, pcm=b""):
        with write_lock:
            connection.sendall(header.encode() + b"\n" + pcm)

    def run_line(request):
        """Speaks one line, sending each block as it is decoded.

        Returns the failure reason and how many blocks went out, so a line that
        was already partly heard is ended rather than reported as failed.
        """
        model, states = models[request.language]
        key = (request.language, request.voice, request.stressed, request.text)
        cached = cache.get(key)
        if cached is not None:
            cache.move_to_end(key)
            rate, data = cached
            step = max(2, (int(rate * CACHE_BLOCK_SECONDS) // 2) * 2)
            blocks = 0
            for start in range(0, len(data), step):
                if request.cancelled.is_set():
                    return "cleared", blocks
                block = data[start:start + step]
                send(f"CHUNK {request.ident} {rate} {len(block) // 2}", block)
                blocks += 1
            return None, blocks

        rate = model.sample_rate
        limit = rate * MAX_AUDIO_SECONDS
        blocks = []
        samples = 0
        with closing(model.generate_audio_stream(states[request.voice][request.stressed], request.text)) as chunks:
            for chunk in chunks:
                if request.cancelled.is_set():
                    return "cleared", len(blocks)
                if monotonic() - request.created > STALE_SECONDS:
                    return "stale", len(blocks)
                count = chunk.numel()
                samples += count
                if samples > limit:
                    raise ValueError("line exceeds the audio length limit")
                if not count:
                    continue
                pcm = to_pcm(chunk)
                blocks.append(pcm)
                send(f"CHUNK {request.ident} {rate} {len(pcm) // 2}", pcm)
        if not blocks:
            raise ValueError("empty audio")

        cache[key] = (rate, b"".join(blocks))
        if len(cache) > MAX_CACHED_LINES:
            cache.popitem(last=False)
        return None, len(blocks)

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
                blocks = 0
                started = monotonic()
                if monotonic() - request.created > STALE_SECONDS:
                    failure = "stale"
                elif not request.cancelled.is_set():
                    try:
                        failure, blocks = run_line(request)
                    except OSError:
                        raise
                    except Exception as error:
                        log(f"say {request.ident} failed: {error}")
                        failure, blocks = "synthesis failed", 0
                with changed:
                    active = None
                    if request.cancelled.is_set():
                        failure = "cleared"
                # Blocks already sent are heard whatever happens next, so a line
                # that got this far is ended instead of failed.
                if failure is not None and blocks == 0:
                    send(f"FAIL {request.ident} {failure}")
                else:
                    if failure is None:
                        log(f"say {request.ident} {request.language} voice {request.voice} in "
                            f"{round((monotonic() - started) * 1000)} ms")
                    send(f"END {request.ident}")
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
    import torch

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

def listen():
    listener = socket.socket()
    listener.bind(("127.0.0.1", 0))
    listener.listen(1)
    return listener

def run(device_name, languages=True):
    """Loads the models and serves the game on its own port."""
    import torch

    genders = json.loads((ROOT / "ready").read_text(encoding="utf-8"))
    device, model, states = warm_for_device(torch.device(device_name), len(genders))
    log(f"Pocket TTS 18.2M ReFL ready on {device}, {len(genders)} voices")
    models = {"english": (model, states)}
    if languages:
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
    with listen() as listener:
        print(f"READY {listener.getsockname()[1]}", flush=True)
        connection, _ = listener.accept()
        with connection:
            serve(connection, models, genders)

class Child:
    """One worker process, its port, and how many lines it still owes."""

    def __init__(self, process, port):
        self.process = process
        self.port = port
        self.busy = 0
        self.dead = False
        self.connection = None
        self.reader = None

def read_message(reader):
    """A protocol header and its payload, or None when the stream ended."""
    raw = reader.readline()
    if not raw or not raw.endswith(b"\n"):
        return None
    header = raw[:-1]
    parts = header.split(b" ")
    if parts[0] in (b"CHUNK", b"AUDIO"):
        try:
            size = int(parts[3]) * 2
        except (IndexError, ValueError):
            return None
        payload = reader.read(size)
        if payload is None or len(payload) < size:
            return None
        return header, payload
    return header, b""

def forward_logs(process):
    for raw in process.stderr:
        sys.stderr.write(raw.decode("utf-8", "replace"))
        sys.stderr.flush()

def read_ready(process):
    while True:
        raw = process.stdout.readline()
        if not raw:
            raise RuntimeError("a voice worker exited before it was ready")
        line = raw.decode("utf-8", "replace").strip()
        if line.startswith("READY "):
            return int(line[6:])

def default_workers(device_name):
    """How many synthesis processes to run.

    Each worker is a whole process, because a second thread would spend its time
    waiting for the interpreter lock the first one holds. The CPU path is faster
    than the CUDA path for this model, and every CUDA process costs its own
    context on the card, so a GPU keeps one worker. Each process holds about
    0.7 GiB, so a machine without the memory for two gets one.
    """
    if device_name.startswith("cuda"):
        return 1
    if (os.cpu_count() or 2) < 4 or available_gigabytes() < 4.0:
        return 1
    return DEFAULT_WORKERS

def available_gigabytes():
    """Physical memory Windows says is free right now."""
    try:
        class MemoryStatus(ctypes.Structure):
            _fields_ = [("dwLength", wintypes.DWORD), ("dwMemoryLoad", wintypes.DWORD),
                        ("ullTotalPhys", ctypes.c_ulonglong), ("ullAvailPhys", ctypes.c_ulonglong),
                        ("ullTotalPageFile", ctypes.c_ulonglong), ("ullAvailPageFile", ctypes.c_ulonglong),
                        ("ullTotalVirtual", ctypes.c_ulonglong), ("ullAvailVirtual", ctypes.c_ulonglong),
                        ("ullAvailExtendedVirtual", ctypes.c_ulonglong)]
        status = MemoryStatus()
        status.dwLength = ctypes.sizeof(MemoryStatus)
        if not ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(status)):
            return 0.0
        return status.ullAvailPhys / (1024 ** 3)
    except (AttributeError, OSError):
        return 0.0

def supervise(device_name, workers):
    """Runs the workers and relays the game's single connection to them."""
    children = []
    try:
        for index in range(workers):
            command = [sys.executable, "-I", "-u", str(Path(__file__).resolve()),
                       "--device", device_name, "--workers", "1",
                       "--parent", str(os.getpid())]
            if index:
                # Only the first worker loads the radio languages, and only it is
                # given the lines that need them.
                command.append("--no-languages")
            process = subprocess.Popen(command, cwd=str(ROOT), stdin=subprocess.DEVNULL,
                                       stdout=subprocess.PIPE, stderr=subprocess.PIPE)
            Thread(target=forward_logs, args=(process,), daemon=True, name="voice worker log").start()
            child = Child(process, read_ready(process))
            children.append(child)
            log(f"voice worker {index + 1} of {workers} ready on port {child.port}")

        greetings = []
        for child in children:
            child.connection = socket.create_connection(("127.0.0.1", child.port))
            child.connection.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            child.reader = child.connection.makefile("rb")
            greetings.append(read_message(child.reader))

        write_lock = Lock()

        def relay(connection, child):
            reader = child.reader
            while True:
                message = read_message(reader)
                if message is None:
                    child.dead = True
                    return
                header, payload = message
                with write_lock:
                    connection.sendall(header + b"\n" + payload)
                if header.startswith((b"END", b"FAIL")):
                    child.busy = max(0, child.busy - 1)

        def pick(line):
            if line.startswith("SAYLANG"):
                return children[0] if not children[0].dead else None
            best = None
            for child in children:
                if child.dead:
                    continue
                if best is None or child.busy < best.busy:
                    best = child
            return best

        with listen() as listener:
            print(f"READY {listener.getsockname()[1]}", flush=True)
            connection, _ = listener.accept()
            with connection:
                connection.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
                header, payload = greetings[0]
                with write_lock:
                    connection.sendall(header + b"\n" + payload)
                for child in children:
                    Thread(target=relay, args=(connection, child), daemon=True,
                           name="voice worker relay").start()

                with connection.makefile("rb") as reader:
                    while raw := reader.readline(4096):
                        if not raw.endswith(b"\n"):
                            break
                        line = raw.decode("utf-8").strip()
                        if line == "CLEAR":
                            for child in children:
                                if not child.dead:
                                    child.connection.sendall(b"CLEAR\n")
                            continue
                        child = pick(line)
                        if child is None:
                            continue
                        child.busy += 1
                        child.connection.sendall(raw)
    finally:
        for child in children:
            try:
                child.process.kill()
            except OSError:
                pass

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--parent", type=int)
    parser.add_argument("--device", default="cpu")
    parser.add_argument("--workers", type=int, default=0)
    parser.add_argument("--prepare", nargs=2, type=Path, metavar=("REFERENCES", "MANIFEST"))
    parser.add_argument("--language", choices=("english", *RADIO_LANGUAGES), default="english")
    parser.add_argument("--no-languages", action="store_true")
    parser.add_argument("--watch-stdin", action="store_true")
    args = parser.parse_args()
    if args.prepare:
        prepare(*args.prepare, args.language)
        return
    if args.parent or args.watch_stdin:
        watch_parent(args.parent, args.watch_stdin)
    workers = args.workers or default_workers(args.device)
    if workers > 1:
        supervise(args.device, min(workers, MAX_WORKERS))
        return

    import torch

    torch.set_num_threads(2)
    run(args.device, not args.no_languages)

if __name__ == "__main__":
    main()
