using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace MissionGunner.Voice
{
    /// <summary>
    /// g2p_en's GRU encoder-decoder (g2p_en/g2p.py, G2p.predict), for words neither misaki lexicon
    /// knows: squadmate names, map names, modded vehicles. Its ARPAbet output is mapped onto
    /// misaki's phoneme set so Kokoro can read it.
    /// </summary>
    internal sealed class G2pEn
    {
        private readonly Dictionary<string, float[]> _w = new Dictionary<string, float[]>();
        private readonly Dictionary<char, int> _graphemes = new Dictionary<char, int>();
        private readonly string[] _phonemes;
        private readonly int _hidden;
        private readonly int _embed;
        private readonly int _outputs;
        private readonly bool _british;

        internal G2pEn(string path, string[] graphemes, string[] phonemes, bool british)
        {
            _british = british;
            _phonemes = phonemes;
            for (int i = 0; i < graphemes.Length; i++)
            {
                if (graphemes[i].Length == 1)
                {
                    _graphemes[graphemes[i][0]] = i;
                }
            }

            var shapes = new Dictionary<string, int[]>();
            using (var reader = new BinaryReader(File.OpenRead(path)))
            {
                int count = reader.ReadInt32();
                for (int v = 0; v < count; v++)
                {
                    string name = Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadInt32()));
                    var dims = new int[reader.ReadInt32()];
                    int size = 1;
                    for (int d = 0; d < dims.Length; d++)
                    {
                        dims[d] = reader.ReadInt32();
                        size *= dims[d];
                    }

                    var data = new float[size];
                    Buffer.BlockCopy(reader.ReadBytes(size * 4), 0, data, 0, size * 4);
                    _w[name] = data;
                    shapes[name] = dims;
                }
            }

            _hidden = shapes["enc_w_hh"][1];
            _embed = shapes["enc_emb"][1];
            _outputs = shapes["fc_b"][0];
        }

        private static float Sigmoid(float x)
        {
            return 1f / (1f + (float)Math.Exp(-x));
        }

        /// <summary>One GRU step: x [embed] (a row of emb at xOffset), h [hidden] updated in place.</summary>
        private void Cell(float[] emb, int xOffset, float[] h, string prefix)
        {
            float[] wih = _w[prefix + "_w_ih"], whh = _w[prefix + "_w_hh"];
            float[] bih = _w[prefix + "_b_ih"], bhh = _w[prefix + "_b_hh"];
            int n = _hidden;
            var gi = new float[3 * n];
            var gh = new float[3 * n];
            for (int row = 0; row < 3 * n; row++)
            {
                float a = bih[row], b = bhh[row];
                int ri = row * _embed, rh = row * n;
                for (int k = 0; k < _embed; k++)
                {
                    a += wih[ri + k] * emb[xOffset + k];
                }

                for (int k = 0; k < n; k++)
                {
                    b += whh[rh + k] * h[k];
                }

                gi[row] = a;
                gh[row] = b;
            }

            for (int k = 0; k < n; k++)
            {
                float r = Sigmoid(gi[k] + gh[k]);
                float z = Sigmoid(gi[n + k] + gh[n + k]);
                float cand = (float)Math.Tanh(gi[2 * n + k] + r * gh[2 * n + k]);
                h[k] = (1f - z) * cand + z * h[k];
            }
        }

        /// <summary>ARPAbet phonemes for a lowercase word, exactly as g2p_en predicts them.</summary>
        internal List<string> Predict(string word)
        {
            var h = new float[_hidden];
            float[] encEmb = _w["enc_emb"], decEmb = _w["dec_emb"];
            const int unk = 1; // <unk>

            var ids = new List<int>();
            foreach (char c in word)
            {
                int id;
                ids.Add(_graphemes.TryGetValue(c, out id) ? id : unk);
            }

            ids.Add(2); // </s>
            foreach (int id in ids)
            {
                Cell(encEmb, id * _embed, h, "enc");
            }

            float[] fcW = _w["fc_w"], fcB = _w["fc_b"];
            var result = new List<string>();
            int previous = 2; // <s>
            for (int step = 0; step < 20; step++)
            {
                Cell(decEmb, previous * _embed, h, "dec");
                int best = 0;
                float bestLogit = float.NegativeInfinity;
                for (int o = 0; o < _outputs; o++)
                {
                    float logit = fcB[o];
                    for (int k = 0; k < _hidden; k++)
                    {
                        logit += fcW[o * _hidden + k] * h[k];
                    }

                    if (logit > bestLogit)
                    {
                        bestLogit = logit;
                        best = o;
                    }
                }

                if (best == 3) // </s>
                {
                    break;
                }

                result.Add(best < _phonemes.Length ? _phonemes[best] : "<unk>");
                previous = best;
            }

            return result;
        }

        private static readonly Dictionary<string, string> Consonants = new Dictionary<string, string>
        {
            { "B", "b" }, { "CH", "ʧ" }, { "D", "d" }, { "DH", "ð" }, { "F", "f" }, { "G", "ɡ" }, { "HH", "h" },
            { "JH", "ʤ" }, { "K", "k" }, { "L", "l" }, { "M", "m" }, { "N", "n" }, { "NG", "ŋ" }, { "P", "p" },
            { "R", "ɹ" }, { "S", "s" }, { "SH", "ʃ" }, { "T", "t" }, { "TH", "θ" }, { "V", "v" }, { "W", "w" },
            { "Y", "j" }, { "Z", "z" }, { "ZH", "ʒ" }
        };

        private static readonly Dictionary<string, string> UsVowels = new Dictionary<string, string>
        {
            { "AA", "ɑ" }, { "AE", "æ" }, { "AO", "ɔ" }, { "AW", "W" }, { "AY", "I" }, { "EH", "ɛ" }, { "EY", "A" },
            { "IH", "ɪ" }, { "IY", "i" }, { "OW", "O" }, { "OY", "Y" }, { "UH", "ʊ" }, { "UW", "u" }
        };

        private static readonly Dictionary<string, string> GbVowels = new Dictionary<string, string>
        {
            { "AA", "ɑː" }, { "AE", "a" }, { "AO", "ɔː" }, { "AW", "W" }, { "AY", "I" }, { "EH", "ɛ" }, { "EY", "A" },
            { "IH", "ɪ" }, { "IY", "i" }, { "OW", "Q" }, { "OY", "Y" }, { "UH", "ʊ" }, { "UW", "uː" }
        };

        private static bool IsVowel(string arpa)
        {
            return arpa.Length > 0 && "AEIOU".IndexOf(arpa[0]) >= 0;
        }

        /// <summary>ARPAbet to misaki phonemes, stress marks in front of the stressed vowel.</summary>
        internal string ToMisaki(List<string> arpa)
        {
            var ps = new StringBuilder();
            for (int i = 0; i < arpa.Count; i++)
            {
                string p = arpa[i];
                char digit = p.Length > 0 ? p[p.Length - 1] : ' ';
                string bare = char.IsDigit(digit) ? p.Substring(0, p.Length - 1) : p;
                bool stressed = digit == '1' || digit == '2';

                if (!IsVowel(bare))
                {
                    string c;
                    if (!Consonants.TryGetValue(bare, out c))
                    {
                        continue;
                    }

                    // British English drops an R that no vowel follows.
                    if (_british && bare == "R" && (i + 1 >= arpa.Count || !IsVowel(arpa[i + 1])))
                    {
                        continue;
                    }

                    ps.Append(c);
                    continue;
                }

                if (digit == '1')
                {
                    ps.Append(Lexicon.Primary);
                }
                else if (digit == '2')
                {
                    ps.Append(Lexicon.Secondary);
                }

                string v;
                if (bare == "AH")
                {
                    v = stressed ? "ʌ" : "ə";
                }
                else if (bare == "ER")
                {
                    v = _british ? (stressed ? "ɜː" : "ə") : (stressed ? "ɜɹ" : "əɹ");
                }
                else if (!(_british ? GbVowels : UsVowels).TryGetValue(bare, out v))
                {
                    continue;
                }

                ps.Append(v);
            }

            return ps.ToString();
        }

        /// <summary>misaki's fallback hook: every run of letters in the token, read by the GRU.</summary>
        internal Reading Read(MToken tk)
        {
            var words = new List<string>();
            var run = new StringBuilder();
            foreach (char c in (tk.Alias ?? tk.Text).ToLowerInvariant() + " ")
            {
                if (c >= 'a' && c <= 'z')
                {
                    run.Append(c);
                }
                else if (run.Length > 0)
                {
                    words.Add(ToMisaki(Predict(run.ToString())));
                    run.Length = 0;
                }
            }

            words.RemoveAll(string.IsNullOrEmpty);
            return words.Count == 0 ? Reading.None : new Reading(string.Join(" ", words), 1);
        }
    }
}
