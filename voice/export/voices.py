"""
Builds the squad voices from hand-picked reference clips. Nothing is pitch-shifted or edited.

Each voice is a reference clip plus a Kokoro base voice. OpenVoice copies the clip's timbre but
keeps the base voice's pitch and delivery, so every clip gets the Kokoro voice of its own gender
that speaks closest to its pitch (different clips get different base voices where the pitch
allows). Only the first --seconds of each clip are used (the main voice line); the trimmed copies
are kept in voice/build/references so the reference can be listened to.

Outputs (in --out, default voice/build/models):
  voices.json         per voice: clip, gender, pitch, base voice, accent; plus attribution.
  voices.bin          float32 [N, 2, 256]: per voice, the base voice's embedding (OpenVoice's
                      source) then the reference clip's (the target).
  kokoro_voices/*.bin the Kokoro style packs of the base voices in use, [510, 1, 256] float32.
and a sample line per voice in voice/build/check/voice_<id>.wav.

  python -I voice/export/voices.py --work ../_tools/voice-work clip1.wav clip2.wav ...
  python -I voice/export/voices.py --work ../_tools/voice-work --base "clip1.wav=am_onyx" ...
"""

import argparse
import json
import os
import shutil
import sys

import librosa
import numpy as np
import onnxruntime as ort
import soundfile
import torch

sys.path.insert(0, os.path.dirname(__file__))
import export  # noqa: E402
import kokoro  # noqa: E402

# Kokoro's English voices that can serve as a base. The Santa voices are novelty voices.
BASES = ["am_adam", "am_echo", "am_eric", "am_fenrir", "am_liam", "am_michael", "am_onyx", "am_puck",
         "bm_daniel", "bm_fable", "bm_george", "bm_lewis",
         "af_alloy", "af_aoede", "af_bella", "af_heart", "af_jessica", "af_kore", "af_nicole", "af_nova",
         "af_river", "af_sarah", "af_sky", "bf_alice", "bf_emma", "bf_isabella", "bf_lily"]

# Lines each base voice speaks to measure its pitch and its OpenVoice embedding.
BASE_LINES = [
    "Enemy squad of six bearing 280 about 100 meters!",
    "Taking fire from bearing 90!",
    "Move out! We're taking the airfield!",
    "Dig in, we're holding the bridge, bearing 40 about 300 meters!",
    "Mount up, get in the jeep!",
    "We're roaming. Eyes open!",
]

# Median speaking pitch above which a clip is taken to be a female voice.
FEMALE_F0 = 165.0
# A base voice this much further in pitch (log ratio, about 6%) than the closest is still fine,
# so clips of similar pitch can get different base voices.
SPREAD = 0.06

ATTRIBUTION = ("Reference voices: clips chosen by the mod author. Base voices: Kokoro-82M "
               "(hexgrad, Apache-2.0). Tone colour conversion: OpenVoice V2 (MyShell, MIT).")


def median_f0(audio, sr):
    f0, voiced, _ = librosa.pyin(audio, fmin=50, fmax=400, sr=sr)
    return float(np.nanmedian(f0[voiced]))


def segments_of(audio, sr):
    """Voiced regions joined up to at least a second each, like extract_se's VAD segments."""
    segments = []
    for a, b in librosa.effects.split(audio, top_db=35):
        if segments and len(segments[-1]) < sr:
            segments[-1] = np.concatenate([segments[-1], audio[a:b]])
        else:
            segments.append(audio[a:b])
    return [s for s in segments if len(s) >= sr] or [audio]


def embedding(converter, convert, segments):
    """OpenVoice's extract_se over 22.05 kHz segments, averaged: [256]."""
    with torch.no_grad():
        gs = [converter.ref_enc(convert.spectrogram(torch.tensor(s)).transpose(1, 2)).unsqueeze(-1)
              for s in segments]
    return torch.stack(gs).mean(0).view(256).numpy()


def measure_bases(hf, tts, converter, convert):
    """Pitch and source embedding of every candidate base voice, from its own renders."""
    bases = {}
    for name in BASES:
        pack = kokoro.voice_pack(hf, name)
        lines = []
        for text in BASE_LINES:
            with torch.no_grad():
                lines.append(convert.resampled(torch.tensor(tts.say(text, pack, kokoro.is_british(name)))).numpy())
        sr = 22050
        bases[name] = {
            "f0": float(np.median([median_f0(y, sr) for y in lines])),
            "se": embedding(converter, convert, lines),
            "gender": "Female" if name[1] == "f" else "Male",
        }
        print(f"base {name:11} {bases[name]['f0']:5.0f} Hz")
    return bases


def pick_base(bases, gender, pitch, used):
    pool = sorted((abs(np.log(b["f0"] / pitch)), name) for name, b in bases.items() if b["gender"] == gender)
    best = pool[0][0]
    fresh = [name for dist, name in pool if dist <= best + SPREAD and name not in used]
    return fresh[0] if fresh else pool[0][1]


def render_samples(hf, models, voices, embeddings,
                   text="Enemy squad of six bearing 280 about 100 meters!"):
    """One sample line per voice through the exported graphs, in voice/build/check/voice_<id>.wav."""
    tts = kokoro.Kokoro(models)
    convert = ort.InferenceSession(os.path.join(models, "convert.onnx"), providers=["CPUExecutionProvider"])
    out_dir = os.path.join("voice", "build", "check")
    os.makedirs(out_dir, exist_ok=True)
    for voice, (src, tgt) in zip(voices, embeddings):
        pack = np.fromfile(os.path.join(models, "kokoro_voices", voice["base"] + ".bin"), dtype="<f4").reshape(-1, 1, 256)
        base = tts.say(text, pack, voice["british"])
        audio = convert.run(None, {
            "audio": base.astype(np.float32),
            "src_se": src.reshape(1, 256, 1).astype(np.float32),
            "tgt_se": tgt.reshape(1, 256, 1).astype(np.float32),
            "tau": np.array([0.3], np.float32),
        })[0]
        path = os.path.join(out_dir, f"voice_{voice['id']}.wav")
        soundfile.write(path, audio, 22050)
        print(f"  sample {path}: {voice['clip']} ({voice['reference_f0']:.0f} Hz) on {voice['base']} "
              f"-> {median_f0(audio, 22050):.0f} Hz")


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--work", required=True)
    p.add_argument("--out", default=os.path.join("voice", "build", "models"))
    p.add_argument("--seconds", type=float, default=10.0)
    p.add_argument("--base", action="append", default=[], help='"clip.wav=kokoro_voice" to choose a base by hand')
    p.add_argument("--attribution", default=ATTRIBUTION)
    p.add_argument("clips", nargs="+")
    args = p.parse_args()

    work = os.path.abspath(args.work)
    os.environ.setdefault("HF_HOME", os.path.join(work, "hf"))
    export.import_sources(work)
    from huggingface_hub import hf_hub_download as hf

    converter, conv_hps = export.load_converter(hf)
    convert = export.Convert(converter, conv_hps).eval()
    sr = conv_hps.data.sampling_rate
    tts = kokoro.Kokoro(args.out)
    bases = measure_bases(hf, tts, converter, convert)
    chosen_by_hand = dict(b.split("=", 1) for b in args.base)

    ref_dir = os.path.join("voice", "build", "references")
    os.makedirs(ref_dir, exist_ok=True)

    voices, embeddings, used = [], [], set()
    for clip in args.clips:
        audio, _ = librosa.load(clip, sr=sr, duration=args.seconds)
        soundfile.write(os.path.join(ref_dir, f"voice_{len(voices)}.wav"), audio, sr)
        pitch = median_f0(audio, sr)
        gender = "Female" if pitch > FEMALE_F0 else "Male"
        segments = segments_of(audio, sr)

        base = chosen_by_hand.get(os.path.basename(clip)) or pick_base(bases, gender, pitch, used)
        used.add(base)
        embeddings.append(np.stack([bases[base]["se"], embedding(converter, convert, segments)]))
        voices.append({
            "id": len(voices),
            "clip": os.path.basename(clip),
            "gender": gender,
            "reference_f0": round(pitch, 1),
            "reference_seconds": round(sum(len(s) for s in segments) / sr, 1),
            "base": base,
            "base_f0": round(bases[base]["f0"], 1),
            "british": kokoro.is_british(base),
        })
        print(f"voice {len(voices) - 1}: {os.path.basename(clip):16} {gender:6} {pitch:5.0f} Hz -> base {base} "
              f"({bases[base]['f0']:.0f} Hz)")

    models = args.out
    pack_dir = os.path.join(models, "kokoro_voices")
    if os.path.isdir(pack_dir):
        shutil.rmtree(pack_dir)
    os.makedirs(pack_dir)
    for name in sorted(used):
        shutil.copyfile(hf(kokoro.REPO, f"voices/{name}.bin"), os.path.join(pack_dir, name + ".bin"))

    with open(os.path.join(models, "voices.json"), "w", encoding="utf-8", newline="\n") as f:
        json.dump({"attribution": args.attribution, "voices": voices}, f, indent=1)
    np.asarray(embeddings, dtype="<f4").tofile(os.path.join(models, "voices.bin"))
    print("wrote", len(voices), "voices,", len(used), "base voices")

    render_samples(hf, models, voices, embeddings)


if __name__ == "__main__":
    main()
