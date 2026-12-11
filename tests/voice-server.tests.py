"""Standalone tests for voice/pocket/server.py, the squad voice sidecar.

These run the real server against the real Pocket TTS model and speak the same
protocol the plugin speaks, so they check the sidecar without Ravenfield.

    python tests/voice-server.tests.py [path to server.py]

The second test covers the failure that made voice go silent for a whole match:
one synthesis process that never reports its port used to hold up the server, so
the game waited forever. It now joins the pool late or not at all, and the voice
system serves lines on the workers it already has.
"""

import io
import importlib.util
import json
import socket
import subprocess
import sys
import threading
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SERVER = (Path(sys.argv[1]).resolve() if len(sys.argv) > 1
          else ROOT / "voice" / "pocket" / "server.py")
FAILURES = []

# Where results go. The stalled worker test captures the module's own stdout and
# stderr, and its results still have to reach the console.
OUT = sys.stdout


def check(condition, message):
    if condition:
        print(f"  ok   {message}", file=OUT, flush=True)
    else:
        print(f"  FAIL {message}", file=OUT, flush=True)
        FAILURES.append(message)


def read_message(reader):
    """A protocol header and its payload, or None when the stream ended."""
    raw = reader.readline()
    if not raw or not raw.endswith(b"\n"):
        return None
    header = raw[:-1]
    parts = header.split(b" ")
    if parts[0] in (b"CHUNK", b"AUDIO"):
        size = int(parts[3]) * 2
        payload = reader.read(size)
        if payload is None or len(payload) < size:
            return None
        return header, payload
    return header, b""


def say(stream, ident, voice, stress, text, language=None):
    line = f"SAY {ident} {voice} {stress:.2f} {text}"
    if language:
        line = f"SAYLANG {ident} {voice} {stress:.2f} {language} {text}"
    stream.write(line.encode() + b"\n")
    stream.flush()


def collect(reader, expected, timeout):
    """Every message for the expected ids, stopping once each has a terminal one.

    The wait is bounded per message rather than per call, and the caller passes
    the ids it asked for, so a quiet socket is never left to time out in the
    middle of a buffered read.
    """
    messages = {}
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if all(messages.get(ident, {}).get("terminal") for ident in expected):
            break
        try:
            message = read_message(reader)
        except (socket.timeout, OSError):
            break
        if message is None:
            break
        header, payload = message
        parts = header.split(b" ")
        ident = int(parts[1])
        entry = messages.setdefault(ident, {"blocks": 0, "samples": 0, "terminal": None})
        if parts[0] == b"CHUNK":
            entry["blocks"] += 1
            entry["samples"] += len(payload) // 2
        else:
            entry["terminal"] = header.decode()
    return messages


def start_server(workers):
    """Runs server.py the way the plugin does and waits for its port."""
    process = subprocess.Popen(
        [sys.executable, "-I", "-u", str(SERVER), "--device", "cpu", "--workers", str(workers)],
        cwd=str(SERVER.parent), stdin=subprocess.PIPE,
        stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    port = None
    deadline = time.monotonic() + 300
    while time.monotonic() < deadline:
        raw = process.stdout.readline()
        if not raw:
            print("  server stopped before it reported a port:")
            print("  " + process.stderr.read().decode("utf-8", "replace").replace("\n", "\n  "))
            break
        line = raw.decode("utf-8", "replace").strip()
        if line.startswith("READY "):
            port = int(line[6:])
            break
    return process, port


def connect(port):
    connection = socket.create_connection(("127.0.0.1", port))
    connection.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
    connection.settimeout(30)
    return connection, connection.makefile("rb"), connection.makefile("wb")


def test_protocol():
    print("protocol, two workers")
    process, port = start_server(2)
    try:
        check(port is not None, "the server reports a port")
        if port is None:
            return
        connection, reader, stream = connect(port)
        header, _ = read_message(reader)
        greeting = header.decode().split(" ")
        check(greeting[0] == "VOICES", "the greeting is a VOICES line")
        check(int(greeting[1]) == 10, "the greeting counts ten voices")

        started = time.monotonic()
        say(stream, 1, 0, 0.0, "Squad, move up to the ridge.")
        messages = collect(reader, [1], 90)
        check(messages.get(1, {}).get("terminal") == "END 1", "a line ends with END")
        check(messages.get(1, {}).get("samples", 0) > 8000, "a line carries more than half a second of audio")
        check(messages.get(1, {}).get("blocks", 0) > 1, "a line arrives in several blocks")

        started = time.monotonic()
        say(stream, 2, 0, 0.0, "Squad, move up to the ridge.")
        messages = collect(reader, [2], 90)
        check(messages.get(2, {}).get("terminal") == "END 2", "a repeated line is answered from the cache")
        check(time.monotonic() - started < 5, "the cached line comes back at once")

        started = time.monotonic()
        say(stream, 3, 99, 0.0, "This voice does not exist.")
        messages = collect(reader, [3], 30)
        check(messages.get(3, {}).get("terminal") == "FAIL 3 invalid request",
              "a request the worker cannot read is answered instead of left waiting")

        started = time.monotonic()
        say(stream, 4, 1, 0.0, "Contact, enemy infantry bearing two eight zero!")
        say(stream, 5, 2, 1.0, "Taking fire, suppressing!")
        messages = collect(reader, [4, 5], 120)
        check(messages.get(4, {}).get("terminal") == "END 4", "the first of two lines ends")
        check(messages.get(5, {}).get("terminal") == "END 5", "the second of two lines ends")

        stream.close()
        connection.close()
    finally:
        process.kill()
        process.wait()
        print(f"  server exit code {process.returncode}")
        errors = process.stderr.read().decode("utf-8", "replace")
        for line in errors.splitlines():
            print("  server: " + line)


def test_stalled_worker():
    print("a worker that never reports its port")
    spec = importlib.util.spec_from_file_location("voice_server", SERVER)
    server = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(server)
    server.WORKER_READY_SECONDS = 3

    real_spawn = server.spawn_worker

    def spawn(device_name, index):
        if index == 0:
            return real_spawn(device_name, index)
        # A process that starts and then never says anything, which is what a
        # worker thrashing on the page file looks like from the outside.
        return subprocess.Popen([sys.executable, "-I", "-c", "import time; time.sleep(600)"],
                                stdin=subprocess.DEVNULL,
                                stdout=subprocess.PIPE, stderr=subprocess.PIPE)

    server.spawn_worker = spawn

    global OUT
    out = io.StringIO()
    err = io.StringIO()
    real_out, real_err = sys.stdout, sys.stderr
    OUT = real_out
    sys.stdout, sys.stderr = out, err
    thread = threading.Thread(target=server.supervise, args=("cpu", 2), daemon=True)
    thread.start()

    port = None
    deadline = time.monotonic() + 300
    try:
        while time.monotonic() < deadline:
            match = [line for line in out.getvalue().splitlines() if line.startswith("READY ")]
            if match:
                port = int(match[0][6:])
                break
            if not thread.is_alive():
                break
            time.sleep(0.2)

        check(port is not None, "the server reports a port with a stalled second worker")
        if port is None:
            return

        connection, reader, stream = connect(port)
        header, _ = read_message(reader)
        check(header.decode().startswith("VOICES 10 "), "the greeting still describes ten voices")

        say(stream, 1, 0, 0.0, "Squad, hold this position.")
        messages = collect(reader, [1], 90)
        check(messages.get(1, {}).get("terminal") == "END 1", "the first worker still speaks")
        check(messages.get(1, {}).get("samples", 0) > 8000, "the line carries audio")

        # The stalled worker is given up on after its deadline, and said so.
        for _ in range(60):
            if "did not start" in err.getvalue():
                break
            time.sleep(0.5)
        check("voice worker 2 of 2 did not start" in err.getvalue(),
              "the stalled worker is reported and given up on")

        stream.close()
        connection.close()
        thread.join(30)
    finally:
        sys.stdout, sys.stderr = real_out, real_err


def main():
    server = SERVER
    if not server.is_file():
        print(f"no server at {server}")
        return 1
    if not (server.parent / "ready").is_file():
        print(f"no prepared voices at {server.parent}, run --prepare first")
        return 1
    print(f"server {server}")
    test_protocol()
    test_stalled_worker()
    if FAILURES:
        print(f"{len(FAILURES)} failed")
        return 1
    print("all passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())
