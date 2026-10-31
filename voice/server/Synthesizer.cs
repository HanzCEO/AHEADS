using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using Microsoft.ML.OnnxRuntime;

namespace MissionGunner.Voice
{
    /// <summary>One squad voice: a Kokoro base voice plus the OpenVoice embeddings of voices.json.</summary>
    internal sealed class SquadVoice
    {
        public int Id;
        public string Gender;
        public string Base;
        public bool British;
        public float[] Styles;   // Kokoro style pack, [510, 256]
        public float[] SourceSe; // the base voice's OpenVoice embedding, [256]
        public float[] TargetSe; // the reference clip's OpenVoice embedding, [256]
    }

    /// <summary>
    /// Text to speech in a squad voice, the same two steps as the export scripts: misaki's G2P and
    /// Kokoro speak the line in the base voice, then OpenVoice's converter gives it the reference
    /// voice's timbre. Not thread-safe; the server runs one line at a time.
    /// </summary>
    internal sealed class Synthesizer : IDisposable
    {
        private const int StyleSize = 256;
        private const int MaxTokens = 510;

        private readonly string _models;
        private readonly InferenceSession _kokoro;
        private readonly InferenceSession _convert;
        private readonly RunOptions _run = new RunOptions();
        private readonly Dictionary<char, long> _vocab = new Dictionary<char, long>();
        private readonly string[] _graphemes;
        private readonly string[] _phonemes;
        private readonly Dictionary<bool, EnglishG2P> _g2p = new Dictionary<bool, EnglishG2P>();
        private readonly List<SquadVoice> _voices = new List<SquadVoice>();

        /// <param name="device">DirectX adapter index to run on with DirectML, or -1 for the CPU.</param>
        internal Synthesizer(string models, int threads, int device)
        {
            _models = models;
            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

            var frontend = (IDictionary)json.DeserializeObject(File.ReadAllText(Path.Combine(models, "frontend.json"), Encoding.UTF8));
            foreach (DictionaryEntry entry in (IDictionary)frontend["vocab"])
            {
                var symbol = (string)entry.Key;
                if (symbol.Length == 1)
                {
                    _vocab[symbol[0]] = Convert.ToInt64(entry.Value);
                }
            }

            _graphemes = ((IEnumerable)frontend["g2p_graphemes"]).Cast<string>().ToArray();
            _phonemes = ((IEnumerable)frontend["g2p_phonemes"]).Cast<string>().ToArray();
            SampleRate = Convert.ToInt32(frontend["sample_rate"]);

            LoadVoices(json);

            Device = "CPU";
            if (device >= 0)
            {
                try
                {
                    _kokoro = new InferenceSession(Path.Combine(models, "kokoro.onnx"), Options(threads, device));
                    _convert = new InferenceSession(Path.Combine(models, "convert.onnx"), Options(threads, device));

                    // A GPU can accept a graph and still fail on one of its ops; find out now.
                    RunConvert(RunKokoro(new long[] { 0, 16, 0 }, new float[StyleSize], 1f), _voices[0]);
                    Device = "DirectML adapter " + device;
                }
                catch (OnnxRuntimeException e)
                {
                    _kokoro?.Dispose();
                    _convert?.Dispose();
                    _kokoro = null;
                    _convert = null;
                    Device = "CPU (DirectML failed: " + e.Message.Split('\n')[0] + ")";
                }
            }

            if (_kokoro == null)
            {
                _kokoro = new InferenceSession(Path.Combine(models, "kokoro.onnx"), Options(threads, -1));
                _convert = new InferenceSession(Path.Combine(models, "convert.onnx"), Options(threads, -1));
            }

            // Load the lexicons for every accent in use now, not on the first line spoken.
            foreach (bool british in _voices.Select(v => v.British).Distinct())
            {
                G2P(british);
            }
        }

        private static SessionOptions Options(int threads, int device)
        {
            var options = new SessionOptions
            {
                IntraOpNumThreads = threads,
                InterOpNumThreads = 1,
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR // not the graph cleanup notes
            };

            if (device >= 0)
            {
                // DirectML needs sequential execution and no memory pattern planning.
                options.EnableMemoryPattern = false;
                options.AppendExecutionProvider_DML(device);
            }

            return options;
        }

        /// <summary>Where the models run, for the log.</summary>
        internal string Device { get; }

        /// <summary>Output sample rate of <see cref="Say"/>.</summary>
        internal int SampleRate { get; }

        /// <summary>How much of the converter's sampling noise to keep (OpenVoice's tau).</summary>
        internal float Tau { get; set; } = 0.3f;

        internal IReadOnlyList<SquadVoice> Voices => _voices;

        private void LoadVoices(JavaScriptSerializer json)
        {
            var manifest = (IDictionary)json.DeserializeObject(File.ReadAllText(Path.Combine(_models, "voices.json"), Encoding.UTF8));
            float[] embeddings = ReadFloats(Path.Combine(_models, "voices.bin"));
            var packs = new Dictionary<string, float[]>();

            foreach (IDictionary v in (IEnumerable)manifest["voices"])
            {
                int id = Convert.ToInt32(v["id"]);
                string baseVoice = (string)v["base"];
                if (!packs.ContainsKey(baseVoice))
                {
                    packs[baseVoice] = ReadFloats(Path.Combine(_models, "kokoro_voices", baseVoice + ".bin"));
                }

                var voice = new SquadVoice
                {
                    Id = id,
                    Gender = (string)v["gender"],
                    Base = baseVoice,
                    British = (bool)v["british"],
                    Styles = packs[baseVoice],
                    SourceSe = new float[StyleSize],
                    TargetSe = new float[StyleSize]
                };

                // voices.bin is [N, 2, 256]: source (base voice) then target (reference clip).
                Array.Copy(embeddings, id * 2 * StyleSize, voice.SourceSe, 0, StyleSize);
                Array.Copy(embeddings, (id * 2 + 1) * StyleSize, voice.TargetSe, 0, StyleSize);
                _voices.Add(voice);
            }

            _voices.Sort((a, b) => a.Id.CompareTo(b.Id));
        }

        private static float[] ReadFloats(string path)
        {
            byte[] bytes = File.ReadAllBytes(path);
            var floats = new float[bytes.Length / 4];
            Buffer.BlockCopy(bytes, 0, floats, 0, floats.Length * 4);
            return floats;
        }

        private EnglishG2P G2P(bool british)
        {
            EnglishG2P g2p;
            if (!_g2p.TryGetValue(british, out g2p))
            {
                var gru = new G2pEn(Path.Combine(_models, "g2p.bin"), _graphemes, _phonemes, british);
                g2p = new EnglishG2P(new Lexicon(_models, british), gru.Read, "");
                _g2p[british] = g2p;
            }

            return g2p;
        }

        internal string Phonemize(int voice, string text)
        {
            return G2P(_voices[voice].British).Phonemize(text);
        }

        /// <summary>
        /// Speaks one line. <paramref name="speed"/> is Kokoro's speaking rate (1 is its natural
        /// pace). Returns mono samples at <see cref="SampleRate"/>; empty when nothing is speakable.
        /// </summary>
        internal float[] Say(int voice, string text, float speed, out string timing)
        {
            var v = _voices[voice];
            var watch = Stopwatch.StartNew();

            string phonemes = G2P(v.British).Phonemize(text);
            var ids = new List<long> { 0 };
            foreach (char c in phonemes)
            {
                long id;
                if (_vocab.TryGetValue(c, out id) && ids.Count < MaxTokens - 1)
                {
                    ids.Add(id);
                }
            }

            ids.Add(0);
            long g2pMs = watch.ElapsedMilliseconds;
            int tokens = ids.Count - 2;
            if (tokens == 0)
            {
                timing = "nothing to say";
                return new float[0];
            }

            // Kokoro picks its style row by input length, as its own pipeline does.
            var style = new float[StyleSize];
            Array.Copy(v.Styles, Math.Min(tokens - 1, v.Styles.Length / StyleSize - 1) * StyleSize, style, 0, StyleSize);

            float[] baseAudio = RunKokoro(ids.ToArray(), style, speed);
            long kokoroMs = watch.ElapsedMilliseconds - g2pMs;

            float[] audio = RunConvert(baseAudio, v);
            long convertMs = watch.ElapsedMilliseconds - g2pMs - kokoroMs;
            double seconds = audio.Length / (double)SampleRate;
            timing = string.Format("{0:0.00} s of audio in {1} ms (g2p {2}, kokoro {3}, convert {4}), {5} tokens",
                                   seconds, watch.ElapsedMilliseconds, g2pMs, kokoroMs, convertMs, tokens);
            return audio;
        }

        /// <summary>Kokoro: phoneme ids (padded with 0 at both ends) in the base voice, 24 kHz out.</summary>
        private float[] RunKokoro(long[] ids, float[] style, float speed)
        {
            using (var inputIds = OrtValue.CreateTensorValueFromMemory(ids, new long[] { 1, ids.Length }))
            using (var styleValue = OrtValue.CreateTensorValueFromMemory(style, new long[] { 1, StyleSize }))
            using (var speedValue = OrtValue.CreateTensorValueFromMemory(new[] { speed }, new long[] { 1 }))
            using (var outputs = _kokoro.Run(_run,
                       new Dictionary<string, OrtValue> { { "input_ids", inputIds }, { "style", styleValue }, { "speed", speedValue } },
                       _kokoro.OutputNames))
            {
                return outputs[0].GetTensorDataAsSpan<float>().ToArray();
            }
        }

        /// <summary>OpenVoice: base voice audio in, the squad voice's timbre out at SampleRate.</summary>
        private float[] RunConvert(float[] baseAudio, SquadVoice voice)
        {
            using (var audioValue = OrtValue.CreateTensorValueFromMemory(baseAudio, new long[] { baseAudio.Length }))
            using (var src = OrtValue.CreateTensorValueFromMemory(voice.SourceSe, new long[] { 1, StyleSize, 1 }))
            using (var tgt = OrtValue.CreateTensorValueFromMemory(voice.TargetSe, new long[] { 1, StyleSize, 1 }))
            using (var tau = OrtValue.CreateTensorValueFromMemory(new[] { Tau }, new long[] { 1 }))
            using (var outputs = _convert.Run(_run,
                       new Dictionary<string, OrtValue> { { "audio", audioValue }, { "src_se", src }, { "tgt_se", tgt }, { "tau", tau } },
                       _convert.OutputNames))
            {
                return outputs[0].GetTensorDataAsSpan<float>().ToArray();
            }
        }

        public void Dispose()
        {
            _kokoro.Dispose();
            _convert.Dispose();
            _run.Dispose();
        }
    }
}
