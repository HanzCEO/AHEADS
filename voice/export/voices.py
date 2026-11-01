"""
Builds the squad voices from hand-picked reference clips. Nothing is pitch-shifted or edited.

Each voice is a reference clip plus a Kokoro base voice. OpenVoice copies the clip's timbre but
keeps the base voice's pitch and delivery, so every clip gets the Kokoro voice of its own gender
that speaks closest to its pitch (different clips get different base voices where the pitch
allows). Only the first --seconds of each clip are used (the main voice line); the trimmed copies
are kept in voice/build/references so the reference can be listened to.

A voice can come as a pair, a calm and a stressed recording of the same actor (--pair). The
stressed clip gives a second OpenVoice embedding, the strained timbre, and comparing the two
recordings gives how that actor's pitch, pitch range and pace change under stress. The server
blends towards both as a line gets more stressed; Kokoro generates the line at that pitch and
pace (see add_pitch_controls in export.py). The raise is then solved through the real chain so a
fully stressed line comes out at the stressed recording's pitch.

Outputs (in --out, default voice/build/models):
  voices.json         per voice: clips, gender, pitch, base voice, accent, stressed delivery
                      (speed, pitch_range, pitch_raise at full stress); plus attribution.
  voices.bin          float32 [N, 3, 256]: per voice, the base voice's embedding (OpenVoice's
                      source), the calm clip's (the target) and the stressed clip's (the stressed
                      target; the calm one again for a voice without a stressed clip).
  kokoro_voices/*.bin the Kokoro style packs of the base voices in use, [510, 1, 256] float32.
  bases.json          the measured pitch and gender of every candidate base voice, with the list
  bases.bin           and lines they were measured from; bases.bin is their float32 [N, 256]
                      embeddings. Measuring them is most of a run and never changes, so they are
                      measured once and reused (--rebuild-bases to measure them again).
and sample lines per voice in voice/build/check/voice_<id>_{calm,stressed}.wav.

  python -I voice/export/voices.py --work ../_tools/voice-work --pair calm.wav stressed.wav ...
  python -I voice/export/voices.py --work ../_tools/voice-work clip1.wav clip2.wav ...
  options: --base "clip.wav=kokoro_voice" picks a base by hand, --gender "clip.wav=Male" a gender.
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

# Stressed delivery for a voice without a stressed recording, and the bounds a measured one is
# kept in: a short clip gives a rough measurement, and stressed speech is never slower.
DEFAULT_STRESS = {"speed": 1.25, "pitch_range": 1.5, "pitch_raise": 5.0}
STRESS_BOUNDS = {"speed": (1.15, 1.4), "pitch_range": (1.0, 1.8), "pitch_raise": (-6.0, 10.0)}

# The measured base voices, reused across runs: see measure_bases.
BASES_CACHE = "bases.json"
BASES_CACHE_BIN = "bases.bin"
STYLE_SIZE = 256

ATTRIBUTION = ("Reference voices: clips chosen by the mod author. Base voices: Kokoro-82M "
               "(hexgrad, Apache-2.0). Tone colour conversion: OpenVoice V2 (MyShell, MIT).")


def pitch_track(audio, sr, fmax=400):
    """
    Pitch of the voiced frames. A breathy or quiet clip can leave pyin's voicing decision with
    almost nothing; then YIN's estimate over the loudest third of the frames stands in.
    """
    f0, voiced, _ = librosa.pyin(audio, fmin=50, fmax=fmax, sr=sr)
    if voiced.sum() >= 20:
        return f0[voiced]
    f0 = librosa.yin(audio, fmin=50, fmax=fmax, sr=sr)
    rms = librosa.feature.rms(y=audio)[0][:len(f0)]
    return f0[:len(rms)][rms >= np.percentile(rms, 67)]


def median_f0(audio, sr):
    return float(np.median(pitch_track(audio, sr)))


def delivery(audio, sr):
    """Median pitch, pitch span (10th to 90th percentile, semitones) and syllable rate of speech."""
    f0 = pitch_track(audio, sr, fmax=600)
    semitones = 12 * np.log2(f0)
    lo, hi = np.percentile(semitones, [10, 90])
    speech = sum(b - a for a, b in librosa.effects.split(audio, top_db=35)) / sr
    rate = len(librosa.onset.onset_detect(y=audio, sr=sr)) / max(speech, 0.1)
    return float(np.median(f0)), float(hi - lo), float(rate)


def stressed_delivery(calm, stressed):
    """How the actor's delivery changes from the calm clip to the stressed one, within bounds."""
    measured = {
        "speed": stressed[2] / calm[2],
        "pitch_range": stressed[1] / calm[1],
        "pitch_raise": 12 * np.log2(stressed[0] / calm[0]),
    }
    return {k: round(float(np.clip(v, *STRESS_BOUNDS[k])), 2) for k, v in measured.items()}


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


def measure_bases(hf, tts, converter, convert, out, rebuild=False):
    """
    Pitch and source embedding of every candidate base voice, from its own renders.

    This is 27 voices times six lines through the whole chain, most of a run, and the answer never
    changes: the base voices are the model's own and the lines are fixed here. So it is measured
    once and kept in bases.json/bases.bin next to the models, and only measured again when the list
    of bases or the lines change, or when --rebuild-bases asks for it.
    """
    cached = load_bases(out)
    if cached is not None and not rebuild:
        print(f"bases: {len(cached)} voices from {BASES_CACHE} (--rebuild-bases to measure again)")
        return cached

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
    save_bases(out, bases)
    return bases


def load_bases(out):
    """The bases measured by a previous run, or None when there are none or they are out of date."""
    try:
        with open(os.path.join(out, BASES_CACHE), encoding="utf-8") as f:
            cached = json.load(f)
        if cached.get("bases") != BASES or cached.get("lines") != BASE_LINES:
            return None
        voices = cached["voices"]
        packed = np.fromfile(os.path.join(out, BASES_CACHE_BIN), dtype="<f4")
    except (OSError, ValueError, KeyError, TypeError):
        return None
    if packed.size != len(BASES) * STYLE_SIZE:
        return None

    bases = {}
    for i, name in enumerate(BASES):
        bases[name] = {"f0": float(voices[name]["f0"]),
                       "se": packed[i * STYLE_SIZE:(i + 1) * STYLE_SIZE],
                       "gender": voices[name]["gender"]}
    return bases


def save_bases(out, bases):
    os.makedirs(out, exist_ok=True)
    with open(os.path.join(out, BASES_CACHE), "w", encoding="utf-8", newline="\n") as f:
        json.dump({"bases": BASES, "lines": BASE_LINES,
                   "voices": {name: {"f0": bases[name]["f0"], "gender": bases[name]["gender"]}
                              for name in BASES}}, f, indent=1)
    np.asarray([bases[name]["se"] for name in BASES], dtype="<f4").tofile(
        os.path.join(out, BASES_CACHE_BIN))


def pick_base(bases, gender, pitch, used):
    pool = sorted((abs(np.log(b["f0"] / pitch)), name) for name, b in bases.items() if b["gender"] == gender)
    best = pool[0][0]
    fresh = [name for dist, name in pool if dist <= best + SPREAD and name not in used]
    return fresh[0] if fresh else pool[0][1]


class Chain:
    """The exported graphs, speaking a line the way the server does at a given stress (0 to 1)."""

    def __init__(self, models):
        self.models = models
        self.tts = kokoro.Kokoro(models)
        self.convert = ort.InferenceSession(os.path.join(models, "convert.onnx"), providers=["CPUExecutionProvider"])
        self.packs = {}

    def say(self, text, voice, embedding, stress, tau=0.3):
        if voice["base"] not in self.packs:
            path = os.path.join(self.models, "kokoro_voices", voice["base"] + ".bin")
            self.packs[voice["base"]] = np.fromfile(path, dtype="<f4").reshape(-1, 1, 256)
        full = voice["stress"]
        base = self.tts.say(text, self.packs[voice["base"]], voice["british"],
                            speed=1 + (full["speed"] - 1) * stress,
                            f0_range=1 + (full["pitch_range"] - 1) * stress,
                            f0_raise=full["pitch_raise"] * stress)
        src, calm, stressed = embedding
        tgt = calm + (stressed - calm) * stress
        return self.convert.run(None, {
            "audio": base.astype(np.float32),
            "src_se": src.reshape(1, 256, 1).astype(np.float32),
            "tgt_se": tgt.reshape(1, 256, 1).astype(np.float32),
            "tau": np.array([tau], np.float32),
        })[0]


def calibrate_raise(chain, voice, embedding, sr, target_f0, rounds=2):
    """
    The pitch raise that makes a fully stressed line come out at the stressed recording's pitch.
    Blending towards the stressed clip's timbre raises the pitch by itself, by an amount that
    depends on the voice, so the raise measured between the recordings overshoots; this solves for
    it through the real chain instead.
    """
    # Frames pooled over all the lines: one line's octave error then cannot move the median much.
    def pitch():
        return float(np.median(np.concatenate([pitch_track(chain.say(t, voice, embedding, 1.0, tau=0.0), sr, fmax=600)
                                               for t in BASE_LINES])))

    for _ in range(rounds):
        error = 12 * np.log2(target_f0 / pitch())
        raised = voice["stress"]["pitch_raise"] + error
        voice["stress"]["pitch_raise"] = round(float(np.clip(raised, *STRESS_BOUNDS["pitch_raise"])), 2)
    return pitch()


def render_samples(chain, voices, embeddings, sr,
                   text="Taking fire! Enemy squad of six bearing 280 about 100 meters!"):
    """A calm and a fully stressed line per voice, in voice/build/check/voice_<id>_*.wav."""
    out_dir = os.path.join("voice", "build", "check")
    os.makedirs(out_dir, exist_ok=True)
    for voice, embedding in zip(voices, embeddings):
        for name, stress in (("calm", 0.0), ("stressed", 1.0)):
            audio = chain.say(text, voice, embedding, stress)
            path = os.path.join(out_dir, f"voice_{voice['id']}_{name}.wav")
            soundfile.write(path, audio, sr)
            print(f"  sample {path}: {median_f0(audio, sr):.0f} Hz, {len(audio) / sr:.2f} s")


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--work", required=True)
    p.add_argument("--out", default=os.path.join("voice", "build", "models"))
    p.add_argument("--seconds", type=float, default=10.0)
    p.add_argument("--base", action="append", default=[], help='"clip.wav=kokoro_voice" to choose a base by hand')
    p.add_argument("--gender", action="append", default=[], help='"clip.wav=Male" or "=Female" to set a gender by hand')
    p.add_argument("--pair", nargs=2, action="append", default=[], metavar=("CALM", "STRESSED"),
                   help="a calm and a stressed recording of the same actor")
    p.add_argument("--rebuild-bases", action="store_true",
                   help="measure every base voice again instead of using bases.json")
    p.add_argument("--attribution", default=ATTRIBUTION)
    p.add_argument("clips", nargs="*")
    args = p.parse_args()
    sources = [(calm, stressed) for calm, stressed in args.pair] + [(clip, None) for clip in args.clips]
    if not sources:
        p.error("no clips given")

    work = os.path.abspath(args.work)
    os.environ.setdefault("HF_HOME", os.path.join(work, "hf"))
    export.import_sources(work)
    from huggingface_hub import hf_hub_download as hf

    converter, conv_hps = export.load_converter(hf)
    convert = export.Convert(converter, conv_hps).eval()
    sr = conv_hps.data.sampling_rate
    tts = kokoro.Kokoro(args.out)
    bases = measure_bases(hf, tts, converter, convert, args.out, args.rebuild_bases)
    chosen_by_hand = dict(b.split("=", 1) for b in args.base)
    gender_by_hand = dict(g.split("=", 1) for g in args.gender)

    ref_dir = os.path.join("voice", "build", "references")
    os.makedirs(ref_dir, exist_ok=True)

    voices, embeddings, used = [], [], set()
    for clip, stressed_clip in sources:
        audio, _ = librosa.load(clip, sr=sr, duration=args.seconds)
        soundfile.write(os.path.join(ref_dir, f"voice_{len(voices)}.wav"), audio, sr)
        pitch = median_f0(audio, sr)
        name = os.path.basename(clip)
        gender = gender_by_hand.get(name) or ("Female" if pitch > FEMALE_F0 else "Male")
        segments = segments_of(audio, sr)
        calm_se = embedding(converter, convert, segments)

        voice = {"id": len(voices), "clip": name, "gender": gender, "reference_f0": round(pitch, 1),
                 "reference_seconds": round(sum(len(s) for s in segments) / sr, 1)}
        if stressed_clip:
            stressed, _ = librosa.load(stressed_clip, sr=sr, duration=args.seconds)
            soundfile.write(os.path.join(ref_dir, f"voice_{len(voices)}_stressed.wav"), stressed, sr)
            stressed_se = embedding(converter, convert, segments_of(stressed, sr))
            stress = stressed_delivery(delivery(audio, sr), delivery(stressed, sr))
            voice.update(stressed_clip=os.path.basename(stressed_clip), stressed_f0=round(median_f0(stressed, sr), 1))
        else:
            stressed_se, stress = calm_se, dict(DEFAULT_STRESS)

        base = chosen_by_hand.get(name) or pick_base(bases, gender, pitch, used)
        used.add(base)
        embeddings.append(np.stack([bases[base]["se"], calm_se, stressed_se]))
        voice.update(base=base, base_f0=round(bases[base]["f0"], 1), british=kokoro.is_british(base), stress=stress)
        voices.append(voice)
        print(f"voice {voice['id']}: {name:20} {gender:6} {pitch:5.0f} Hz -> base {base} "
              f"({bases[base]['f0']:.0f} Hz), stressed {stress}")

    models = args.out
    pack_dir = os.path.join(models, "kokoro_voices")
    if os.path.isdir(pack_dir):
        shutil.rmtree(pack_dir)
    os.makedirs(pack_dir)
    for name in sorted(used):
        shutil.copyfile(hf(kokoro.REPO, f"voices/{name}.bin"), os.path.join(pack_dir, name + ".bin"))

    chain = Chain(models)
    for voice, embedding_set in zip(voices, embeddings):
        if "stressed_f0" in voice:
            reached = calibrate_raise(chain, voice, embedding_set, sr, voice["stressed_f0"])
            print(f"voice {voice['id']}: raise {voice['stress']['pitch_raise']} st reaches {reached:.0f} Hz "
                  f"under full stress, the recording {voice['stressed_f0']:.0f} Hz")

    with open(os.path.join(models, "voices.json"), "w", encoding="utf-8", newline="\n") as f:
        json.dump({"attribution": args.attribution, "voices": voices}, f, indent=1)
    np.asarray(embeddings, dtype="<f4").tofile(os.path.join(models, "voices.bin"))
    print("wrote", len(voices), "voices,", len(used), "base voices")

    render_samples(chain, voices, embeddings, sr)


if __name__ == "__main__":
    main()
