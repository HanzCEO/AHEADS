"""
One-time export of the voice models to ONNX, plus the text-frontend assets the C# voice server
needs. Nothing here runs at game time.

Speech is made in two steps, the way OpenVoice is meant to be used: a base TTS speaks the line
(Kokoro-82M, which has male and female English voices), then OpenVoice V2's tone colour converter
gives it the timbre of the squadmate's reference voice. Neither step edits the voice.

Outputs (in --out, default voice/build/models):
  kokoro_N.onnx, kokoro.json
                  Kokoro-82M v1.0 (the onnx-community export), phoneme ids + style -> 24 kHz, split
                  into a chain of pieces so its LSTMs can run on the CPU and the rest on the GPU.
                  kokoro.json lists each piece's file, side and input/output tensor names; the
                  chain computes exactly what the whole model does. Two inputs are added,
                  f0_range and f0_raise, to shape the pitch contour (see add_pitch_controls).
  convert.onnx    24 kHz -> 22.05 kHz resampler + linear spectrogram + OpenVoice V2 tone colour
                  converter. Base audio + source/target embeddings -> converted 22.05 kHz audio.
  lexicon_{us,gb}_{gold,silver}.tsv
                  misaki's English lexicons (as misaki's Lexicon loads them, capitalised forms
                  included), one "word<TAB>phonemes" line per word. Words whose reading depends on
                  the part of speech have "{TAG=phonemes|TAG=phonemes...}" instead.
  g2p.bin         g2p_en's GRU weights, for words missing from the lexicons.
  frontend.json   Kokoro's phoneme vocabulary, sample rates and g2p_en's alphabets.

Run from the repo root with the export venv:
  python -I voice/export/export.py --work ../_tools/voice-work
"""

import argparse
import json
import math
import os
import shutil
import struct
import sys

import numpy as np
import torch
from torch import nn
from torch.nn import functional as F

KOKORO = "onnx-community/Kokoro-82M-v1.0-ONNX"
BASE_RATE = 24000


def parse_args():
    p = argparse.ArgumentParser()
    p.add_argument("--work", required=True, help="folder holding the OpenVoice clone")
    p.add_argument("--out", default=os.path.join("voice", "build", "models"))
    return p.parse_args()


def import_sources(work):
    sys.path.insert(0, os.path.join(work, "OpenVoice"))


def load_json(path):
    with open(path, encoding="utf-8") as f:
        return json.load(f)


class Hps(dict):
    """Attribute access over a nested config dict, like OpenVoice's HParams."""

    def __getattr__(self, name):
        value = self[name]
        return Hps(value) if isinstance(value, dict) else value


def load_converter(hf):
    from openvoice.models import SynthesizerTrn

    hps = Hps(load_json(hf("myshell-ai/OpenVoiceV2", "converter/config.json")))
    model = SynthesizerTrn(
        len(hps.get("symbols", [])),
        hps.data.filter_length // 2 + 1,
        n_speakers=hps.data.n_speakers,
        **hps.model,
    )
    ckpt = torch.load(hf("myshell-ai/OpenVoiceV2", "converter/checkpoint.pth"), map_location="cpu", weights_only=False)
    model.load_state_dict(ckpt["model"], strict=False)
    model.eval()
    return model, hps


def resampler_kernel(src, dst, half_width=24, beta=8.0):
    """
    Polyphase windowed-sinc resampler from src to dst Hz as one strided conv1d. Output samples
    come in blocks of `up` for every `down` input samples; channel r of the conv computes output
    sample r of each block. Returns (weight [up, 1, taps], up, down, left_pad).
    """
    g = math.gcd(src, dst)
    up, down = dst // g, src // g
    cutoff = 0.5 * min(1.0, up / down) * 0.95  # cycles per input sample
    taps = down + 2 * half_width - 1
    weight = np.zeros((up, 1, taps))
    window = np.kaiser(2 * half_width, beta)
    k = np.arange(-half_width + 1, half_width + 1)
    for r in range(up):
        offset, frac = divmod(r * down / up, 1.0)
        h = 2 * cutoff * np.sinc(2 * cutoff * (frac - k)) * window
        weight[r, 0, int(offset) + k + half_width - 1] = h / h.sum()
    return torch.tensor(weight, dtype=torch.float32), up, down, half_width - 1


def fourier_basis(n_fft, win):
    """Real and imaginary DFT rows times a Hann window, as conv1d weights."""
    window = torch.hann_window(win, periodic=True, dtype=torch.float64)
    if win < n_fft:
        pad = (n_fft - win) // 2
        window = F.pad(window, (pad, n_fft - win - pad))
    k = torch.arange(n_fft // 2 + 1, dtype=torch.float64).view(-1, 1)
    t = torch.arange(n_fft, dtype=torch.float64).view(1, -1)
    angle = 2 * math.pi * k * t / n_fft
    real = torch.cos(angle) * window
    imag = -torch.sin(angle) * window
    return real.float().unsqueeze(1), imag.float().unsqueeze(1)


class Convert(nn.Module):
    """
    Base TTS audio -> 22.05 kHz -> linear spectrogram -> OpenVoice V2 tone colour conversion.
    Mirrors ToneColorConverter.convert, minus the WavMark watermark, which needs its own model.
    """

    def __init__(self, converter, conv_hps):
        super().__init__()
        self.converter = converter
        self.n_fft = conv_hps.data.filter_length
        self.hop = conv_hps.data.hop_length
        real, imag = fourier_basis(self.n_fft, conv_hps.data.win_length)
        self.register_buffer("basis_real", real)
        self.register_buffer("basis_imag", imag)
        kernel, self.up, self.down, self.left = resampler_kernel(BASE_RATE, conv_hps.data.sampling_rate)
        self.register_buffer("resample", kernel)

    def resampled(self, audio):
        # audio: [T] at 24 kHz -> [T * up / down] at 22.05 kHz
        n = audio.shape[0]
        right = self.resample.shape[-1] + self.down
        blocks = F.conv1d(F.pad(audio.view(1, 1, -1), (self.left, right)), self.resample, stride=self.down)
        return blocks[0].transpose(0, 1).reshape(-1)[: n * self.up // self.down]

    def spectrogram(self, audio):
        # OpenVoice's spectrogram_torch: reflect pad, Hann STFT, magnitude with a 1e-6 floor.
        side = (self.n_fft - self.hop) // 2
        padded = F.pad(audio.view(1, 1, -1), (side, side), mode="reflect")
        re = F.conv1d(padded, self.basis_real, stride=self.hop)
        im = F.conv1d(padded, self.basis_imag, stride=self.hop)
        return torch.sqrt(re * re + im * im + 1e-6)

    def forward(self, audio, src_se, tgt_se, tau):
        spec = self.spectrogram(self.resampled(audio))
        spec_lengths = torch.zeros(1, dtype=torch.long) + spec.shape[2]
        out = self.converter.voice_conversion(spec, spec_lengths, sid_src=src_se, sid_tgt=tgt_se, tau=tau[0])[0]
        return out.view(-1)


def export_convert(out, hf):
    converter, conv_hps = load_converter(hf)
    model = Convert(converter, conv_hps).eval()
    se = torch.randn(1, 256, 1)

    path = os.path.join(out, "convert.onnx")
    with torch.no_grad():
        torch.onnx.export(
            model, (torch.randn(BASE_RATE * 2) * 0.1, se, se, torch.tensor([0.3])), path,
            input_names=["audio", "src_se", "tgt_se", "tau"],
            output_names=["converted"],
            dynamic_axes={"audio": {0: "t"}, "converted": {0: "u"}},
            opset_version=17,
            dynamo=False,
        )
    print("wrote", path, f"{os.path.getsize(path) / 1e6:.1f} MB")
    return conv_hps


def unfold_depthwise_upsampling(model):
    """
    Rewrites Kokoro's depthwise ConvTranspose upsamplers (kernel 3, stride 2, pad 1, output
    padding 1), which DirectML rejects, as the identical computation it can run: interleave a zero
    after every sample, then a depthwise Conv with the kernel flipped. Returns how many it rewrote.
    """
    import onnx
    from onnx import helper, numpy_helper

    graph = model.graph
    weights = {init.name: init for init in graph.initializer}
    rewritten = 0
    for index, node in reversed(list(enumerate(graph.node))):
        if node.op_type != "ConvTranspose":
            continue
        attrs = {a.name: helper.get_attribute_value(a) for a in node.attribute}
        w = weights.get(node.input[1])
        if w is None or attrs.get("group", 1) != w.dims[0] or list(w.dims[1:]) != [1, 3] or \
                attrs.get("strides") != [2] or attrs.get("pads") != [1, 1] or attrs.get("output_padding") != [1]:
            continue

        name = node.name.replace("/", "_").strip("_")
        flipped = numpy_helper.from_array(numpy_helper.to_array(w)[:, :, ::-1].copy(), name + "_flipped")
        zero = numpy_helper.from_array(np.array(0, dtype=np.float32), name + "_zero")
        axis = numpy_helper.from_array(np.array([3], dtype=np.int64), name + "_axis")
        shape = numpy_helper.from_array(np.array([0, 0, -1], dtype=np.int64), name + "_shape")
        graph.initializer.extend([flipped, zero, axis, shape])

        x = node.input[0]
        nodes = [
            helper.make_node("Mul", [x, zero.name], [name + "_zeros"], name=name + "/zeros"),
            helper.make_node("Unsqueeze", [x, axis.name], [name + "_x4"], name=name + "/x4"),
            helper.make_node("Unsqueeze", [name + "_zeros", axis.name], [name + "_z4"], name=name + "/z4"),
            helper.make_node("Concat", [name + "_x4", name + "_z4"], [name + "_pairs"], axis=3, name=name + "/pairs"),
            helper.make_node("Reshape", [name + "_pairs", shape.name], [name + "_interleaved"], name=name + "/interleave"),
            helper.make_node("Conv", [name + "_interleaved", flipped.name] + list(node.input[2:]), list(node.output),
                             group=attrs["group"], kernel_shape=[3], pads=[1, 1], strides=[1], name=name + "/conv"),
        ]
        del graph.node[index]
        for offset, new in enumerate(nodes):
            graph.node.insert(index + offset, new)
        rewritten += 1

    onnx.checker.check_model(model)
    return rewritten


def add_pitch_controls(model):
    """
    Adds two inputs that set how Kokoro intones a line, for stressed delivery: f0_range scales the
    predicted pitch contour around the line's own mean pitch (1 keeps it), and f0_raise lifts it by
    that many semitones (0 keeps it). They act on the F0 curve the vocoder synthesises from, so the
    voice is still generated by Kokoro at that pitch, not shifted afterwards. Unvoiced frames stay.
    """
    from onnx import TensorProto, helper, numpy_helper

    graph = model.graph
    f0 = "/encoder/Squeeze_output_0"
    users = [n for n in graph.node if f0 in n.input]
    assert any(n.output[0] == f0 for n in graph.node) and users, "Kokoro's F0 curve not found"

    graph.input.extend([helper.make_tensor_value_info("f0_range", TensorProto.FLOAT, [1]),
                        helper.make_tensor_value_info("f0_raise", TensorProto.FLOAT, [1])])
    consts = {"voiced_hz": 30.0, "one": 1.0, "semitone": math.log(2.0) / 12.0}
    graph.initializer.extend(numpy_helper.from_array(np.array(v, np.float32), "f0c_" + k) for k, v in consts.items())

    def node(op, inputs, name, **attrs):
        graph.node.append(helper.make_node(op, inputs, ["f0c_" + name], name="/f0c/" + name, **attrs))
        return "f0c_" + name

    voiced = node("Greater", [f0, "f0c_voiced_hz"], "voiced")
    weight = node("Cast", [voiced], "weight", to=TensorProto.FLOAT)
    log_f0 = node("Log", [node("Max", [f0, "f0c_one"], "safe")], "log")
    count = node("Max", [node("ReduceSum", [weight], "count_raw", keepdims=1), "f0c_one"], "count")
    mean = node("Div", [node("ReduceSum", [node("Mul", [log_f0, weight], "weighted")], "sum", keepdims=1), count], "mean")
    spread = node("Mul", [node("Sub", [log_f0, mean], "centred"), "f0_range"], "spread")
    lift = node("Mul", ["f0_raise", "f0c_semitone"], "lift")
    shaped = node("Exp", [node("Add", [node("Add", [mean, spread], "shaped_log_raw"), lift], "shaped_log")], "shaped")
    out = node("Where", [voiced, shaped, f0], "out")
    for n in users:
        n.input[:] = [out if x == f0 else x for x in n.input]

    # The new nodes went on the end; put the graph back in topological order.
    order, done, pending = [], set(i.name for i in graph.initializer) | set(i.name for i in graph.input), list(graph.node)
    while pending:
        rest = []
        for n in pending:
            if all(not x or x in done for x in n.input):
                order.append(n)
                done.update(n.output)
            else:
                rest.append(n)
        assert len(rest) < len(pending), "cycle"
        pending = rest
    del graph.node[:]
    graph.node.extend(order)


def split_by_side(model, on_cpu):
    """
    Splits a graph into a chain of sub-graphs that alternate between GPU and CPU, the nodes for which
    on_cpu(node) is true going to CPU pieces. Nodes are scheduled greedily, staying on one side for
    as long as any of its nodes is ready, so the chain switches sides as rarely as it can. Returns
    [(cpu, model)]; each piece takes the graph inputs and earlier pieces' outputs it needs.
    """
    import collections

    from onnx import helper, shape_inference

    graph = model.graph
    inferred = shape_inference.infer_shapes(model).graph
    types = {vi.name: vi.type.tensor_type.elem_type
             for vi in list(inferred.value_info) + list(graph.input) + list(graph.output)}
    initializers = {i.name for i in graph.initializer}

    producer = {o: i for i, node in enumerate(graph.node) for o in node.output if o}
    users = collections.defaultdict(set)
    waiting = []
    for i, node in enumerate(graph.node):
        deps = {producer[x] for x in node.input if x in producer}
        waiting.append(len(deps))
        for d in deps:
            users[d].add(i)

    ready = {False: [], True: []}
    for i, node in enumerate(graph.node):
        if waiting[i] == 0:
            ready[bool(on_cpu(node))].append(i)

    schedule, side = [], False
    while ready[False] or ready[True]:
        if not ready[side]:
            side = not side
        piece = []
        while ready[side]:
            i = ready[side].pop(0)
            piece.append(i)
            for j in sorted(users[i]):
                waiting[j] -= 1
                if waiting[j] == 0:
                    ready[bool(on_cpu(graph.node[j]))].append(j)
        schedule.append((side, piece))
        side = not side
    assert sum(len(p) for _, p in schedule) == len(graph.node)

    graph_outputs = {o.name for o in graph.output}
    pieces = []
    for k, (cpu, piece) in enumerate(schedule):
        nodes = [graph.node[i] for i in piece]
        produced = {o for n in nodes for o in n.output if o}
        consumed = list(dict.fromkeys(x for n in nodes for x in n.input if x))
        later = {x for _, p in schedule[k + 1:] for i in p for x in graph.node[i].input}
        inputs = [x for x in consumed if x not in produced and x not in initializers]
        outputs = [o for o in dict.fromkeys(o for n in nodes for o in n.output if o)
                   if o in later or o in graph_outputs]
        needed = set(consumed)
        sub = helper.make_graph(
            nodes, f"piece{k}",
            [helper.make_tensor_value_info(x, types[x], None) for x in inputs],
            [helper.make_tensor_value_info(x, types[x], None) for x in outputs],
            [i for i in graph.initializer if i.name in needed])
        pieces.append((cpu, helper.make_model(sub, opset_imports=model.opset_import, ir_version=model.ir_version)))
    return pieces


def export_kokoro(out, hf):
    import onnx

    model = onnx.load(hf(KOKORO, "onnx/model.onnx"))
    rewritten = unfold_depthwise_upsampling(model)
    print(f"{rewritten} upsamplers unfolded for DirectML")
    add_pitch_controls(model)

    # DirectML steps through an LSTM one frame at a time, about a millisecond per frame, which was
    # most of each line on a GPU. On the CPU these LSTMs take a few milliseconds.
    manifest = {"output": model.graph.output[0].name, "pieces": []}
    for k, (cpu, piece) in enumerate(split_by_side(model, lambda node: node.op_type == "LSTM")):
        name = f"kokoro_{k}.onnx"
        onnx.save(piece, os.path.join(out, name))
        manifest["pieces"].append({
            "file": name,
            "cpu": cpu,
            "inputs": [i.name for i in piece.graph.input],
            "outputs": [o.name for o in piece.graph.output],
        })
        print("wrote", name, "cpu" if cpu else "gpu", len(piece.graph.node), "nodes")
    with open(os.path.join(out, "kokoro.json"), "w", encoding="utf-8", newline="\n") as f:
        json.dump(manifest, f, indent=1)
    return load_json(hf(KOKORO, "tokenizer.json"))["model"]["vocab"]


def export_lexicons(out):
    from misaki.en import Lexicon

    for british in (False, True):
        lexicon = Lexicon(british)
        accent = "gb" if british else "us"
        for kind, entries in (("gold", lexicon.golds), ("silver", lexicon.silvers)):
            path = os.path.join(out, f"lexicon_{accent}_{kind}.tsv")
            with open(path, "w", encoding="utf-8", newline="\n") as f:
                for word, ps in sorted(entries.items()):
                    if isinstance(ps, dict):
                        ps = "{" + "|".join(f"{tag}={p or ''}" for tag, p in ps.items()) + "}"
                    f.write(f"{word}\t{ps}\n")
            print("wrote", path, len(entries), "words")


def export_g2p(out):
    """g2p_en's GRU encoder-decoder, as little-endian float32 arrays with name/shape headers."""
    # Importing g2p_en downloads NLTK corpora, so read its package files without importing it.
    import ast
    import importlib.util

    package = os.path.dirname(importlib.util.find_spec("g2p_en").origin)
    variables = np.load(os.path.join(package, "checkpoint20.npz"))
    path = os.path.join(out, "g2p.bin")
    with open(path, "wb") as f:
        f.write(struct.pack("<i", len(variables.files)))
        for name in sorted(variables.files):
            arr = np.ascontiguousarray(variables[name], dtype="<f4")
            encoded = name.encode("utf-8")
            f.write(struct.pack("<i", len(encoded)))
            f.write(encoded)
            f.write(struct.pack("<i", arr.ndim))
            for dim in arr.shape:
                f.write(struct.pack("<i", dim))
            f.write(arr.tobytes())
    print("wrote", path, {n: variables[n].shape for n in sorted(variables.files)})

    # The alphabets are the self.graphemes / self.phonemes literals in G2p.__init__.
    with open(os.path.join(package, "g2p.py"), encoding="utf-8") as f:
        tree = ast.parse(f.read())
    alphabets = {}
    for node in ast.walk(tree):
        if isinstance(node, ast.Assign) and isinstance(node.targets[0], ast.Attribute) \
                and node.targets[0].attr in ("graphemes", "phonemes"):
            alphabets[node.targets[0].attr] = eval(compile(ast.Expression(node.value), "g2p.py", "eval"))
    return alphabets["graphemes"], alphabets["phonemes"]


def write_frontend(out, vocab, conv_hps, graphemes, phonemes):
    frontend = {
        "vocab": vocab,
        "base_sample_rate": BASE_RATE,
        "sample_rate": conv_hps.data.sampling_rate,
        "g2p_graphemes": graphemes,
        "g2p_phonemes": phonemes,
    }
    path = os.path.join(out, "frontend.json")
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        json.dump(frontend, f, indent=1, ensure_ascii=False)
    print("wrote", path)


def main():
    args = parse_args()
    work = os.path.abspath(args.work)
    out = os.path.abspath(args.out)
    os.makedirs(out, exist_ok=True)
    os.environ.setdefault("HF_HOME", os.path.join(work, "hf"))
    import_sources(work)

    from huggingface_hub import hf_hub_download as hf

    # Models from the MeloTTS pipeline this replaced, the unsplit Kokoro, and an older split.
    for stale in os.listdir(out):
        if stale in ("speak.onnx", "bert.onnx", "cmudict.txt", "vocab.txt", "kokoro.onnx") or \
                (stale.startswith("kokoro_") and stale.endswith(".onnx")):
            os.remove(os.path.join(out, stale))

    conv_hps = export_convert(out, hf)
    vocab = export_kokoro(out, hf)
    export_lexicons(out)
    graphemes, phonemes = export_g2p(out)
    write_frontend(out, vocab, conv_hps, graphemes, phonemes)


if __name__ == "__main__":
    main()
