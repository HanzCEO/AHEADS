"""
Compares the C# G2P (voice/server, built as voice/build/tools/G2pCheck.exe) with misaki, the
G2P Kokoro was trained with, on every chat line the mod produces plus a general English corpus
(the MARTTS radio dialogue scripts). Both run without an out-of-vocabulary fallback so the
lexicon logic is compared on its own. Also checks the C# port of g2p_en's GRU against g2p_en's
own numpy code.

  python -I voice/export/check_g2p.py
"""

import collections
import itertools
import json
import os
import random
import re
import subprocess
import sys

import numpy as np

MODELS = os.path.join("voice", "build", "models")
TOOL = os.path.join("voice", "build", "tools", "G2pCheck.exe")
WORK = os.path.join("voice", "build", "check")

VEHICLES = ["Jeep", "Jeep (Mounted Gun)", "Quad Bike", "Tank", "APC", "Humvee", "RHIB", "Attack Boat",
            "Transport Helicopter", "Attack Helicopter", "Fighter Plane", "Bomber", "Anti-Air", "Rowboat",
            "M1A2 Abrams", "T-72", "AH-64 Apache", "UH-1 Huey", "Bradley IFV"]
POINTS = ["Airfield", "Harbor", "Radio Tower", "Bunker", "Base", "A", "B", "C", "Bridge", "Lighthouse",
          "Village", "Hill 3", "Outpost Alpha", "Checkpoint Charlie", "the Dam", "Fort Nelson"]


def mod_lines():
    rnd = random.Random(1)
    lines = []
    for _ in range(120):
        bearing = rnd.randrange(360)
        metres = rnd.choice([rnd.randrange(1, 10), rnd.randrange(1, 60) * 10])
        what = rnd.choice(["Enemy infantry", f"Enemy squad of {rnd.randrange(2, 9)}", "Enemy " + rnd.choice(VEHICLES)])
        lines.append(f"{what} bearing {bearing} about {metres} meters!")
        lines.append(f"Taking fire from bearing {bearing}!")
        where = rnd.choice(POINTS)
        lines += [
            f"Move out! We're taking {where}, bearing {bearing} about {metres} meters!",
            f"Dig in, we're holding {where}!",
            f"On me, moving to {where}, bearing {bearing} about {metres} meters!",
            f"Patrolling around {where}!",
            f"Mount up, get in the {rnd.choice(VEHICLES)}!",
        ]
    lines += ["Move out! We're going in!", "Dig in, we hold here!", "We're roaming. Eyes open!",
              "Moving to patch up our vehicles!", "On me, we're moving!", "Patrolling the area!",
              "Patrolling the route. Stay tight!", "Dismount! Everybody out!"]
    for n in range(2, 9):
        for role in ["Team Leader", "Grenadier", "Automatic Rifleman", "Rifleman"]:
            lines.append(f"Long Live The Brotherhood: {n}-man fire team formed. You are {role}.")
    return sorted(set(lines))


def corpus_lines():
    from huggingface_hub import hf_hub_download as hf
    path = hf("bonalor/synthetic_maritime_radio_communication", "scenarios_preprocessed.jsonl", repo_type="dataset")
    lines = []
    with open(path, encoding="utf-8") as f:
        for line in f:
            for u in json.loads(line)["utterances"]:
                lines.append(" ".join(u["text"].split()))
    return sorted(set(lines))


def misaki(lines, british):
    from misaki import en
    g2p = en.G2P(trf=False, british=british, fallback=None, unk="❓")
    out = []
    for text in lines:
        _, tokens = g2p(text)
        # As Kokoro's KPipeline joins them.
        ps = "".join(("❓" if t.phonemes is None else t.phonemes) + (" " if t.whitespace else "") for t in tokens)
        out.append(ps.strip())
    return out


def csharp(lines, *flags):
    src = os.path.join(WORK, "g2p_in.txt")
    dst = os.path.join(WORK, "g2p_out.txt")
    with open(src, "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(lines) + "\n")
    subprocess.run([TOOL, MODELS, src, dst, *flags], check=True)
    with open(dst, encoding="utf-8") as f:
        return f.read().split("\n")[:len(lines)]


def compare(name, lines, british):
    want = misaki(lines, british)
    got = csharp(lines, "--no-fallback", *(["--british"] if british else []))
    bad = [(t, w, g) for t, w, g in zip(lines, want, got) if w != g]
    words = sum(len(w.split()) for w in want)
    pairs = collections.Counter()
    for t, w, g in bad:
        a, b = w.split(), g.split()
        if len(a) == len(b):
            pairs.update((x, y) for x, y in zip(a, b) if x != y)
        else:
            pairs[("<" + t + ">", "<different word count>")] += 1
    print(f"{name}: {len(lines) - len(bad)}/{len(lines)} lines identical, "
          f"{sum(pairs.values())} of {words} words differ")
    for (x, y), n in pairs.most_common(15):
        print(f"  {n:4}x  misaki {x:28} c# {y}")
    return bad


def g2p_en_predict(words):
    """g2p_en's G2p.predict, verbatim, on its own checkpoint (importing g2p_en downloads NLTK data)."""
    import importlib.util
    package = os.path.dirname(importlib.util.find_spec("g2p_en").origin)
    v = np.load(os.path.join(package, "checkpoint20.npz"))
    frontend = json.load(open(os.path.join(MODELS, "frontend.json"), encoding="utf-8"))
    g2idx = {g: i for i, g in enumerate(frontend["g2p_graphemes"])}
    idx2p = dict(enumerate(frontend["g2p_phonemes"]))

    def cell(x, h, p):
        ih = x @ v[p + "_w_ih"].T + v[p + "_b_ih"]
        hh = h @ v[p + "_w_hh"].T + v[p + "_b_hh"]
        n = ih.shape[-1] // 3
        rz = 1 / (1 + np.exp(-(ih[:, :2 * n] + hh[:, :2 * n])))
        r, z = rz[:, :n], rz[:, n:]
        c = np.tanh(ih[:, 2 * n:] + r * hh[:, 2 * n:])
        return (1 - z) * c + z * h

    out = []
    for word in words:
        h = np.zeros((1, v["enc_w_hh"].shape[-1]), np.float32)
        for ch in list(word) + ["</s>"]:
            h = cell(v["enc_emb"][[g2idx.get(ch, g2idx["<unk>"])]], h, "enc")
        dec, preds = v["dec_emb"][[2]], []
        for _ in range(20):
            h = cell(dec, h, "dec")
            pred = int((h @ v["fc_w"].T + v["fc_b"]).argmax())
            if pred == 3:
                break
            preds.append(pred)
            dec = v["dec_emb"][[pred]]
        out.append(" ".join(idx2p.get(i, "<unk>") for i in preds))
    return out


def main():
    os.makedirs(WORK, exist_ok=True)
    mod = mod_lines()
    corpus = corpus_lines()
    bad_mod = compare("mod chat lines (US)", mod, False)
    compare("mod chat lines (GB)", mod, True)
    compare("radio dialogue corpus (US)", corpus, False)
    compare("radio dialogue corpus (GB)", corpus, True)

    words = sorted({w.lower() for line in corpus for w in re.findall(r"[A-Za-z]+", line)})
    words = [w for w in words if len(w) > 1][:400] + ["humvee", "rhib", "abrams", "ravenfield", "brotherhood",
                                                       "mcallister", "zhukov", "okonkwo", "fitzgerald"]
    want = g2p_en_predict(words)
    got = csharp(words, "--predict")
    same = sum(w == g for w, g in zip(want, got))
    print(f"g2p_en GRU: {same}/{len(words)} words identical")
    for word, w, g in itertools.islice(((x, y, z) for x, y, z in zip(words, want, got) if y != z), 8):
        print(f"  {word}: g2p_en {w} | c# {g}")

    # With the fallback on, nothing in the mod's own lines should be left unread.
    full = csharp(mod)
    print("mod lines with unread words after fallback:", sum("❓" in line for line in full))
    sys.exit(1 if bad_mod else 0)


if __name__ == "__main__":
    main()
