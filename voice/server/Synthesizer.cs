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
    /// <summary>
    /// One squad voice: a Kokoro base voice plus the OpenVoice embeddings of voices.json, and how the
    /// actor's delivery changes at full stress, measured from their calm and stressed recordings.
    /// </summary>
    internal sealed class SquadVoice
    {
        public int Id;
        public string Gender;
        public string Base;
        public bool British;
        public float[] Styles;   // Kokoro style pack, [510, 256]
        public float[] SourceSe; // the base voice's OpenVoice embedding, [256]
        public float[] TargetSe; // the calm reference clip's OpenVoice embedding, [256]
        public float[] StressedSe; // the stressed reference clip's, [256]
        public float StressedSpeed = 1f;
        public float StressedPitchRange = 1f;
        public float StressedPitchRaise;
    }

    /// <summary>One piece of Kokoro's graph, as voice/export splits it; see <see cref="Synthesizer"/>.</summary>
    internal sealed class KokoroPiece
    {
        public string File;
        public bool Cpu;
        public string[] Inputs;
        public string[] Outputs;
    }

    /// <summary>
    /// A line on its way through <see cref="Synthesizer"/>: what <see cref="Synthesizer.Prepare"/> made
    /// of the text, then the base voice audio from <see cref="Synthesizer.Speak"/>.
    /// </summary>
    internal sealed class Line
    {
        public SquadVoice Voice;
        public long[] Ids;
        public float[] Style;
        public float[] Target;
        public float Speed;
        public float PitchRange;
        public float PitchRaise;
        public float[] BaseAudio;
        public long G2pMs;
        public long KokoroMs;
        public int Tokens => Ids.Length - 2;
    }

    /// <summary>
    /// Text to speech in a squad voice, the same two steps as the export scripts: misaki's G2P and
    /// Kokoro speak the line in the base voice, then OpenVoice's converter gives it the reference
    /// voice's timbre.
    ///
    /// The steps can run on different threads at once, so lines overlap instead of queueing:
    /// <see cref="Prepare"/> (G2P) and <see cref="ApplyVoice"/> take a lock each, and Kokoro has
    /// <see cref="Lanes"/> copies of its sessions, so as many lines can be in <see cref="Speak"/> at
    /// once as there are lanes, each on its own lane. A DirectML session cannot be run from two
    /// threads at the same time, but two sessions on one GPU can.
    ///
    /// Kokoro comes as a chain of pieces (kokoro.json): its LSTMs run on the CPU, where they take a
    /// few milliseconds, because DirectML steps through them one frame at a time and spent most of
    /// each line there. Everything else runs on the GPU.
    ///
    /// On a GPU the converter also has a session per fixed input length (<see cref="ConvertBuckets"/>):
    /// DirectML can only compile a graph whose shapes are known, and otherwise dispatches each of
    /// its thousands of ops on its own, which made a fixed cost of a quarter second a line. A line is
    /// padded with silence to its bucket and the output trimmed back; only the trailing silence
    /// differs, at -60 dB. Kokoro cannot be padded the same way: its instance norms see the padding.
    /// </summary>
    internal sealed class Synthesizer : IDisposable
    {
        private const int StyleSize = 256;
        private const int MaxTokens = 510;

        /// <summary>Fixed converter input lengths on a GPU, in seconds of base voice audio.</summary>
        private static readonly int[] ConvertBuckets = { 3, 6, 12 };

        private readonly string _models;
        private readonly List<KokoroPiece> _kokoro = new List<KokoroPiece>();
        private readonly List<InferenceSession[]> _lanes = new List<InferenceSession[]>();
        private readonly List<RunOptions> _laneRuns = new List<RunOptions>();
        private readonly object _g2pLock = new object();
        private readonly object _convertLock = new object();
        private string _kokoroOutput;
        private InferenceSession _convert;
        private readonly List<KeyValuePair<int, InferenceSession>> _convertFixed = new List<KeyValuePair<int, InferenceSession>>();
        private readonly int _baseRate;
        private readonly RunOptions _run = new RunOptions();
        private readonly Dictionary<char, long> _vocab = new Dictionary<char, long>();
        private readonly string[] _graphemes;
        private readonly string[] _phonemes;
        private readonly Dictionary<bool, EnglishG2P> _g2p = new Dictionary<bool, EnglishG2P>();
        private readonly List<SquadVoice> _voices = new List<SquadVoice>();

        /// <param name="device">DirectX adapter index to run on with DirectML, or -1 for the CPU.</param>
        /// <param name="lanes">Copies of Kokoro's sessions: how many lines may be spoken at once.</param>
        internal Synthesizer(string models, int threads, int device, int lanes = 1)
        {
            lanes = Math.Max(1, lanes);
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
            _baseRate = Convert.ToInt32(frontend["base_sample_rate"]);

            LoadVoices(json);
            LoadKokoro(json);

            Device = "CPU";
            if (device >= 0)
            {
                try
                {
                    OpenSessions(threads, device, lanes);

                    // A GPU can accept a graph and still fail on one of its ops; find out now. This
                    // also gets each session's slow first run out of the way.
                    float[] probe = null;
                    for (int lane = 0; lane < _lanes.Count; lane++)
                    {
                        probe = RunKokoro(lane, new long[] { 0, 16, 0 }, new float[StyleSize], 1f, 1f, 0f);
                    }

                    RunConvert(_convert, probe, _voices[0].SourceSe, _voices[0].TargetSe);
                    foreach (var bucket in _convertFixed)
                    {
                        RunConvert(bucket.Value, new float[bucket.Key], _voices[0].SourceSe, _voices[0].TargetSe);
                    }

                    Device = "DirectML adapter " + device;
                }
                catch (OnnxRuntimeException e)
                {
                    CloseSessions();
                    Device = "CPU (DirectML failed: " + e.Message.Split('\n')[0] + ")";
                }
            }

            if (_convert == null)
            {
                OpenSessions(threads, -1, lanes);
            }

            // Load the lexicons for every accent in use now, not on the first line spoken.
            foreach (bool british in _voices.Select(v => v.British).Distinct())
            {
                G2P(british);
            }
        }

        private void LoadKokoro(JavaScriptSerializer json)
        {
            var manifest = (IDictionary)json.DeserializeObject(File.ReadAllText(Path.Combine(_models, "kokoro.json"), Encoding.UTF8));
            _kokoroOutput = (string)manifest["output"];
            foreach (IDictionary p in (IEnumerable)manifest["pieces"])
            {
                _kokoro.Add(new KokoroPiece
                {
                    File = (string)p["file"],
                    Cpu = (bool)p["cpu"],
                    Inputs = ((IEnumerable)p["inputs"]).Cast<string>().ToArray(),
                    Outputs = ((IEnumerable)p["outputs"]).Cast<string>().ToArray()
                });
            }
        }

        private void OpenSessions(int threads, int device, int lanes)
        {
            for (int lane = 0; lane < lanes; lane++)
            {
                var sessions = new InferenceSession[_kokoro.Count];
                for (int i = 0; i < _kokoro.Count; i++)
                {
                    var piece = _kokoro[i];
                    sessions[i] = new InferenceSession(Path.Combine(_models, piece.File), Options(threads, piece.Cpu ? -1 : device));
                }

                _lanes.Add(sessions);
                _laneRuns.Add(new RunOptions());
            }

            string convert = Path.Combine(_models, "convert.onnx");
            _convert = new InferenceSession(convert, Options(threads, device));
            if (device >= 0)
            {
                foreach (int seconds in ConvertBuckets)
                {
                    int length = seconds * _baseRate;
                    var options = Options(threads, device);
                    options.AddFreeDimensionOverrideByName("t", length);
                    _convertFixed.Add(new KeyValuePair<int, InferenceSession>(length, new InferenceSession(convert, options)));
                }
            }
        }

        private void CloseSessions()
        {
            foreach (var sessions in _lanes)
            {
                foreach (var session in sessions)
                {
                    session?.Dispose();
                }
            }

            _lanes.Clear();
            foreach (var run in _laneRuns)
            {
                run.Dispose();
            }

            _laneRuns.Clear();

            _convert?.Dispose();
            _convert = null;
            foreach (var bucket in _convertFixed)
            {
                bucket.Value.Dispose();
            }

            _convertFixed.Clear();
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

        /// <summary>How many lines may be in <see cref="Speak"/> at once, each on its own lane.</summary>
        internal int Lanes => _lanes.Count;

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
                    TargetSe = new float[StyleSize],
                    StressedSe = new float[StyleSize]
                };

                var stress = v["stress"] as IDictionary;
                if (stress != null)
                {
                    voice.StressedSpeed = Convert.ToSingle(stress["speed"]);
                    voice.StressedPitchRange = Convert.ToSingle(stress["pitch_range"]);
                    voice.StressedPitchRaise = Convert.ToSingle(stress["pitch_raise"]);
                }

                // voices.bin is [N, 3, 256]: source (base voice), calm target, stressed target.
                Array.Copy(embeddings, id * 3 * StyleSize, voice.SourceSe, 0, StyleSize);
                Array.Copy(embeddings, (id * 3 + 1) * StyleSize, voice.TargetSe, 0, StyleSize);
                Array.Copy(embeddings, (id * 3 + 2) * StyleSize, voice.StressedSe, 0, StyleSize);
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
            lock (_g2pLock)
            {
                return G2P(_voices[voice].British).Phonemize(text);
            }
        }

        /// <summary>
        /// Speaks one line, as stressed as <paramref name="stress"/> (0 calm, 1 the actor's stressed
        /// recording). Stress moves the voice's pace, pitch range and pitch towards the actor's own
        /// stressed delivery, and its timbre towards the stressed clip's. Returns mono samples at
        /// <see cref="SampleRate"/>; empty when nothing is speakable.
        /// </summary>
        internal float[] Say(int voice, string text, float stress, out string timing)
        {
            var line = Prepare(voice, text, stress);
            if (line == null)
            {
                timing = "nothing to say";
                return new float[0];
            }

            Speak(line, 0);
            return ApplyVoice(line, out timing);
        }

        /// <summary>
        /// The first step of <see cref="Say"/>: G2P and the voice's settings at this stress. Null when
        /// nothing is speakable. Thread-safe.
        /// </summary>
        internal Line Prepare(int voice, string text, float stress)
        {
            var v = _voices[voice];
            stress = Math.Max(0f, Math.Min(1f, stress));
            float speed = 1f + (v.StressedSpeed - 1f) * stress;
            float pitchRange = 1f + (v.StressedPitchRange - 1f) * stress;
            float pitchRaise = v.StressedPitchRaise * stress;
            var target = new float[StyleSize];
            for (int i = 0; i < StyleSize; i++)
            {
                target[i] = v.TargetSe[i] + (v.StressedSe[i] - v.TargetSe[i]) * stress;
            }

            var watch = Stopwatch.StartNew();

            string phonemes;
            lock (_g2pLock)
            {
                phonemes = G2P(v.British).Phonemize(text);
            }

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
            int tokens = ids.Count - 2;
            if (tokens == 0)
            {
                return null;
            }

            // Kokoro picks its style row by input length, as its own pipeline does.
            var style = new float[StyleSize];
            Array.Copy(v.Styles, Math.Min(tokens - 1, v.Styles.Length / StyleSize - 1) * StyleSize, style, 0, StyleSize);

            return new Line
            {
                Voice = v,
                Ids = ids.ToArray(),
                Style = style,
                Target = target,
                Speed = speed,
                PitchRange = pitchRange,
                PitchRaise = pitchRaise,
                G2pMs = watch.ElapsedMilliseconds
            };
        }

        /// <summary>
        /// The second step: Kokoro speaks the line in the base voice on <paramref name="lane"/>. Lines
        /// on different lanes may run at the same time; one lane runs one line at a time.
        /// </summary>
        internal void Speak(Line line, int lane)
        {
            var watch = Stopwatch.StartNew();
            line.BaseAudio = RunKokoro(lane, line.Ids, line.Style, line.Speed, line.PitchRange, line.PitchRaise);
            line.KokoroMs = watch.ElapsedMilliseconds;
        }

        /// <summary>
        /// The last step: the converter gives the spoken line the squad voice's timbre. Returns mono
        /// samples at <see cref="SampleRate"/>. Thread-safe; one line converts at a time.
        /// </summary>
        internal float[] ApplyVoice(Line line, out string timing)
        {
            var watch = Stopwatch.StartNew();
            float[] audio;
            lock (_convertLock)
            {
                audio = RunConvert(line.BaseAudio, line.Voice.SourceSe, line.Target);
            }

            long convertMs = watch.ElapsedMilliseconds;
            double seconds = audio.Length / (double)SampleRate;
            timing = string.Format("{0:0.00} s of audio (g2p {1} ms, kokoro {2}, convert {3}), {4} tokens",
                                   seconds, line.G2pMs, line.KokoroMs, convertMs, line.Tokens);
            return audio;
        }

        /// <summary>Kokoro: phoneme ids (padded with 0 at both ends) in the base voice, 24 kHz out.</summary>
        private float[] RunKokoro(int lane, long[] ids, float[] style, float speed, float pitchRange, float pitchRaise)
        {
            var sessions = _lanes[lane];
            var run = _laneRuns[lane];
            var owned = new List<IDisposable>();
            try
            {
                var values = new Dictionary<string, OrtValue>
                {
                    { "input_ids", OrtValue.CreateTensorValueFromMemory(ids, new long[] { 1, ids.Length }) },
                    { "style", OrtValue.CreateTensorValueFromMemory(style, new long[] { 1, StyleSize }) },
                    { "speed", OrtValue.CreateTensorValueFromMemory(new[] { speed }, new long[] { 1 }) },
                    { "f0_range", OrtValue.CreateTensorValueFromMemory(new[] { pitchRange }, new long[] { 1 }) },
                    { "f0_raise", OrtValue.CreateTensorValueFromMemory(new[] { pitchRaise }, new long[] { 1 }) }
                };
                owned.AddRange(values.Values);

                // Each piece's outputs come back in CPU memory and feed the pieces after it.
                for (int p = 0; p < _kokoro.Count; p++)
                {
                    var piece = _kokoro[p];
                    var inputs = piece.Inputs.ToDictionary(name => name, name => values[name]);
                    var outputs = sessions[p].Run(run, inputs, piece.Outputs);
                    owned.Add(outputs);
                    for (int i = 0; i < piece.Outputs.Length; i++)
                    {
                        values[piece.Outputs[i]] = outputs[i];
                    }
                }

                return values[_kokoroOutput].GetTensorDataAsSpan<float>().ToArray();
            }
            finally
            {
                foreach (var value in owned)
                {
                    value.Dispose();
                }
            }
        }

        /// <summary>OpenVoice: base voice audio in, the squad voice's timbre out at SampleRate.</summary>
        private float[] RunConvert(float[] baseAudio, float[] sourceSe, float[] targetSe)
        {
            foreach (var bucket in _convertFixed)
            {
                if (baseAudio.Length <= bucket.Key)
                {
                    var padded = new float[bucket.Key];
                    Array.Copy(baseAudio, padded, baseAudio.Length);
                    float[] converted = RunConvert(bucket.Value, padded, sourceSe, targetSe);
                    var trimmed = new float[(int)((long)converted.Length * baseAudio.Length / bucket.Key)];
                    Array.Copy(converted, trimmed, trimmed.Length);
                    return trimmed;
                }
            }

            return RunConvert(_convert, baseAudio, sourceSe, targetSe);
        }

        private float[] RunConvert(InferenceSession session, float[] baseAudio, float[] sourceSe, float[] targetSe)
        {
            using (var audioValue = OrtValue.CreateTensorValueFromMemory(baseAudio, new long[] { baseAudio.Length }))
            using (var src = OrtValue.CreateTensorValueFromMemory(sourceSe, new long[] { 1, StyleSize, 1 }))
            using (var tgt = OrtValue.CreateTensorValueFromMemory(targetSe, new long[] { 1, StyleSize, 1 }))
            using (var tau = OrtValue.CreateTensorValueFromMemory(new[] { Tau }, new long[] { 1 }))
            using (var outputs = session.Run(_run,
                       new Dictionary<string, OrtValue> { { "audio", audioValue }, { "src_se", src }, { "tgt_se", tgt }, { "tau", tau } },
                       session.OutputNames))
            {
                return outputs[0].GetTensorDataAsSpan<float>().ToArray();
            }
        }

        public void Dispose()
        {
            CloseSessions();
            _run.Dispose();
        }
    }
}
