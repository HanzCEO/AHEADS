"""Build a relocatable Pocket TTS player ZIP using the installed Pocket environment."""

import argparse
from pathlib import Path, PurePosixPath
import sys
import sysconfig
from zipfile import ZIP_DEFLATED, ZipFile


def add_tree(archive, source, destination, skip_dirs=()):
    for path in sorted(source.rglob("*")):
        relative = path.relative_to(source)
        if (path.is_file() and path.suffix.lower() not in {".lib", ".pdb", ".pyc"} and
                not any(part in skip_dirs or part == "__pycache__" for part in relative.parts[:-1])):
            archive.write(path, destination / relative.as_posix())


def package(plugin, pocket, output):
    base = Path(sys.base_prefix)
    packages = Path(sysconfig.get_path("purelib"))
    root = PurePosixPath("BepInEx/plugins/MissionGunner")
    voice = root / "voice/pocket"
    runtime = voice / "runtime"
    temporary = output.with_suffix(".zip.tmp")
    try:
        with ZipFile(temporary, "w", ZIP_DEFLATED, compresslevel=1, strict_timestamps=False) as archive:
            archive.write(plugin, root / "MissionGunner.dll")
            for name in ("server.py", "MissionGunner.VoiceDevices.exe", "model.safetensors", "tokenizer.model", "ready"):
                archive.write(pocket / name, voice / name)
            add_tree(archive, pocket / "voices", voice / "voices")
            add_tree(archive, pocket / "languages", voice / "languages")

            print("Packaging portable Python and Pocket TTS dependencies...", flush=True)
            for name in ("python.exe", "python3.dll", f"python{sys.version_info.major}{sys.version_info.minor}.dll",
                         "LICENSE.txt"):
                archive.write(base / name, runtime / name)
            for path in base.glob("vcruntime*.dll"):
                archive.write(path, runtime / path.name)
            add_tree(archive, base / "DLLs", runtime / "DLLs")
            add_tree(archive, base / "Lib", runtime / "Lib", skip_dirs=("site-packages",))
            add_tree(archive, packages, runtime / "Lib/site-packages")
            archive.writestr(
                "INSTALL.txt",
                "Mission Gunner for Ravenfield (Windows x64)\r\n\r\n"
                "Requires BepInEx 5. Extract the BepInEx folder into your Ravenfield install.\r\n"
                "Launch Ravenfield normally and enable Squad Voices under AHEADS: The Brotherhood.\r\n"
                "The mod starts the bundled Pocket TTS engine automatically.\r\n",
            )
        temporary.replace(output)
        print(f"Player ZIP built: {output} ({output.stat().st_size / 1024 ** 3:.2f} GiB)", flush=True)
    finally:
        temporary.unlink(missing_ok=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("plugin", type=Path)
    parser.add_argument("pocket", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    package(args.plugin, args.pocket, args.output)
