"""
Checks convert.onnx against the PyTorch converter it came from, at input lengths other than the
one used for export, and its built-in resampler against librosa's. The converter's noise is
switched off (tau 0) so the two must agree. Writes the base and converted audio as wavs.

  python -I voice/export/check.py --work ../_tools/voice-work
"""

import argparse
import os
import sys

import librosa
import numpy as np
import onnxruntime as ort
import soundfile
import torch

sys.path.insert(0, os.path.dirname(__file__))
import export  # noqa: E402
import kokoro  # noqa: E402


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--work", required=True)
    p.add_argument("--models", default=os.path.join("voice", "build", "models"))
    args = p.parse_args()

    work = os.path.abspath(args.work)
    os.environ.setdefault("HF_HOME", os.path.join(work, "hf"))
    export.import_sources(work)
    from huggingface_hub import hf_hub_download as hf

    converter, conv_hps = export.load_converter(hf)
    convert_ref = export.Convert(converter, conv_hps).eval()
    convert_onnx = ort.InferenceSession(os.path.join(args.models, "convert.onnx"), providers=["CPUExecutionProvider"])
    tts = kokoro.Kokoro(args.models)
    pack = kokoro.voice_pack(hf, "am_michael")
    sr = conv_hps.data.sampling_rate

    out_dir = os.path.join("voice", "build", "check")
    os.makedirs(out_dir, exist_ok=True)

    texts = [
        "Enemy squad of six bearing 280 about 100 meters!",
        "Move out!",
        "Dig in, we're holding the airfield, bearing 90 about 300 meters!",
    ]
    for n, text in enumerate(texts):
        base = tts.say(text, pack, british=False)

        with torch.no_grad():
            resampled = convert_ref.resampled(torch.tensor(base)).numpy()
        reference = librosa.resample(base, orig_sr=kokoro_rate(), target_sr=sr, res_type="soxr_vhq")
        m = min(len(resampled), len(reference))
        noise = resampled[:m] - reference[:m]
        snr = 10 * np.log10(np.sum(reference[:m] ** 2) / np.sum(noise ** 2))

        with torch.no_grad():
            se = converter.ref_enc(convert_ref.spectrogram(torch.tensor(resampled)).transpose(1, 2)).unsqueeze(-1)
        feeds = {"audio": base.astype(np.float32), "src_se": se.numpy(), "tgt_se": se.numpy(),
                 "tau": np.array([0.0], np.float32)}
        with torch.no_grad():
            ref_audio = convert_ref(*[torch.tensor(feeds[k]) for k in ("audio", "src_se", "tgt_se", "tau")]).numpy()
        audio = convert_onnx.run(None, feeds)[0]
        diff = np.abs(ref_audio[:len(audio)] - audio[:len(ref_audio)]).max()
        print(f"[{n}] base {len(base) / 24000:.2f} s  resampler vs soxr {snr:.1f} dB  "
              f"converted onnx={len(audio)} torch={len(ref_audio)} max|diff|={diff:.2e}")

        soundfile.write(os.path.join(out_dir, f"check{n}_base.wav"), base, kokoro_rate())
        soundfile.write(os.path.join(out_dir, f"check{n}.wav"), audio, sr)


def kokoro_rate():
    return export.BASE_RATE


if __name__ == "__main__":
    main()
