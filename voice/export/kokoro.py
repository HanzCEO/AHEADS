"""
Export-time Kokoro base TTS: misaki for phonemes, the exported Kokoro pieces (kokoro.json) for
audio. The C# voice server does the same with its own port of misaki's English lexicon rules.
"""

import json
import os

import numpy as np
import onnxruntime as ort

REPO = "onnx-community/Kokoro-82M-v1.0-ONNX"
MAX_TOKENS = 510


def voice_pack(hf, name):
    """A Kokoro voice: one 256-dim style vector per input length, [510, 1, 256]."""
    return np.fromfile(hf(REPO, f"voices/{name}.bin"), dtype="<f4").reshape(-1, 1, 256)


def is_british(name):
    return name[0] == "b"


class Kokoro:
    def __init__(self, models):
        with open(os.path.join(models, "frontend.json"), encoding="utf-8") as f:
            self.vocab = json.load(f)["vocab"]
        with open(os.path.join(models, "kokoro.json"), encoding="utf-8") as f:
            manifest = json.load(f)
        self.output = manifest["output"]
        self.pieces = [(p, ort.InferenceSession(os.path.join(models, p["file"]), providers=["CPUExecutionProvider"]))
                       for p in manifest["pieces"]]
        self._g2p = {}

    def phonemes(self, text, british):
        if british not in self._g2p:
            from misaki import en
            self._g2p[british] = en.G2P(trf=False, british=british, fallback=None, unk="")
        return self._g2p[british](text)[0]

    def ids(self, phonemes):
        return [self.vocab[c] for c in phonemes if c in self.vocab][:MAX_TOKENS - 2]

    def render(self, ids, pack, speed=1.0, f0_range=1.0, f0_raise=0.0):
        """24 kHz audio. The style row is picked by input length, as Kokoro's own pipeline does."""
        style = pack[max(0, min(len(ids) - 1, len(pack) - 1))]
        values = {
            "input_ids": np.array([[0, *ids, 0]], np.int64),
            "style": style.astype(np.float32),
            "speed": np.array([speed], np.float32),
            "f0_range": np.array([f0_range], np.float32),
            "f0_raise": np.array([f0_raise], np.float32),
        }
        for piece, session in self.pieces:
            outputs = session.run(piece["outputs"], {name: values[name] for name in piece["inputs"]})
            values.update(zip(piece["outputs"], outputs))
        return values[self.output].reshape(-1)

    def say(self, text, pack, british, speed=1.0, f0_range=1.0, f0_raise=0.0):
        return self.render(self.ids(self.phonemes(text, british)), pack, speed, f0_range, f0_raise)
