using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace MissionGunner.Voice
{
    /// <summary>
    /// The squad voice server. The mod starts it and talks to it over a localhost TCP socket; it
    /// never touches the game itself.
    ///
    ///   MissionGunner.Voice.exe [--models DIR] [--port N] [--threads N] [--device N] [--parent PID]
    ///
    /// --device picks the GPU the models run on with DirectML: auto (default: the dedicated GPU when
    /// there is one), integrated, discrete, an adapter index (see --adapters), or cpu, which runs
    /// them on --threads threads (default 2). The LSTMs run on the CPU either way.
    /// --lanes N is how many lines are synthesized at once (default 2 on a GPU, 1 on the CPU); each
    /// lane holds its own copy of Kokoro's sessions.
    ///   MissionGunner.Voice.exe --say VOICE "text" out.wav [STRESS]   (one line to a wav, for testing)
    ///   MissionGunner.Voice.exe --bench N                             (N lines one at a time, then on every lane)
    ///
    /// Once the models are loaded it prints "READY port" on stdout; everything else goes to stderr.
    /// With --parent it exits when that process does, so a crashed game never leaves it behind.
    ///
    /// Protocol, UTF-8 lines:
    ///   server: VOICES n gender0 gender1 ...                  on connect (M or F per voice)
    ///   client: SAY id voice stress text                      speak text; id is the client's;
    ///                                                         stress from 0 (calm) to 1
    ///   client: CLEAR                                         drop every line not yet started
    ///   server: AUDIO id sampleRate samples\n + samples * 2 bytes of 16-bit little-endian PCM
    ///   server: FAIL id reason
    /// Lines are synthesized on every lane at once, and each is sent as soon as it is ready, so AUDIO
    /// may come back in a different order from the SAYs.
    /// </summary>
    internal static class VoiceServer
    {
        private const int MaxQueued = 8;

        private sealed class Request
        {
            public string Id;
            public int Voice;
            public float Stress;
            public string Text;
        }

        private static int Main(string[] args)
        {
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            string models = Option(args, "--models") ?? Path.Combine(exeDir, "models");
            int port = int.Parse(Option(args, "--port") ?? "0", CultureInfo.InvariantCulture);
            int threads = int.Parse(Option(args, "--threads") ?? "2", CultureInfo.InvariantCulture);
            string parent = Option(args, "--parent");
            if (args.Contains("--adapters"))
            {
                foreach (var a in Adapters.List())
                {
                    Console.Out.WriteLine(a);
                }

                return 0;
            }

            int device = PickDevice(Option(args, "--device") ?? "auto");

            // Two lanes on a GPU, where two lines' work overlaps; one on the CPU, which the game needs.
            int lanes = int.Parse(Option(args, "--lanes") ?? (device >= 0 ? "2" : "1"), CultureInfo.InvariantCulture);

            try
            {
                var load = Stopwatch.StartNew();
                using (var synth = new Synthesizer(models, threads, device, lanes))
                {
                    Log("models loaded in " + load.ElapsedMilliseconds + " ms on " + synth.Device + ", " +
                        synth.Voices.Count + " voices, " + synth.Lanes + " lanes");

                    string bench = Option(args, "--bench");
                    if (bench != null)
                    {
                        return Bench(synth, int.Parse(bench, CultureInfo.InvariantCulture));
                    }

                    int sayAt = Array.IndexOf(args, "--say");
                    if (sayAt >= 0)
                    {
                        float stress = sayAt + 4 < args.Length ? float.Parse(args[sayAt + 4], CultureInfo.InvariantCulture) : 0f;
                        return SayToFile(synth, int.Parse(args[sayAt + 1], CultureInfo.InvariantCulture), args[sayAt + 2], args[sayAt + 3], stress);
                    }

                    // The first run of each graph is the slow one; get it out of the way now.
                    string timing;
                    synth.Say(0, "Ready.", 0f, out timing);
                    Log("warm-up: " + timing);

                    if (parent != null)
                    {
                        WatchParent(int.Parse(parent, CultureInfo.InvariantCulture));
                    }

                    var listener = new TcpListener(IPAddress.Loopback, port);
                    listener.Start();
                    Console.Out.WriteLine("READY " + ((IPEndPoint)listener.LocalEndpoint).Port);
                    Console.Out.Flush();

                    while (true)
                    {
                        using (var client = listener.AcceptTcpClient())
                        {
                            Log("client connected");
                            Serve(client, synth);
                            Log("client disconnected");
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Log("fatal: " + e);
                return 1;
            }
        }

        /// <summary>
        /// --device: "cpu", an adapter index, "discrete" (most dedicated memory), "integrated"
        /// (least), or "auto", the same as discrete: the fastest GPU, about three times the speed of
        /// a laptop's integrated one, even with the game rendering on it.
        /// </summary>
        private static int PickDevice(string choice)
        {
            if (choice == "cpu")
            {
                return -1;
            }

            var adapters = Adapters.List().OrderBy(a => a.DedicatedMemory).ToList();
            foreach (var a in adapters)
            {
                Log("adapter " + a);
            }

            int index;
            if (int.TryParse(choice, NumberStyles.Integer, CultureInfo.InvariantCulture, out index))
            {
                if (adapters.Any(a => a.Index == index))
                {
                    return index;
                }

                // A GPU picked on another machine, or one since removed: take the best one there is.
                Log("no adapter " + index + "; using the one with the most dedicated memory");
                choice = "auto";
            }

            if (adapters.Count == 0)
            {
                return -1;
            }

            return choice == "integrated" ? adapters[0].Index : adapters[adapters.Count - 1].Index;
        }

        private static string Option(string[] args, string name)
        {
            int at = Array.IndexOf(args, name);
            return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
        }

        private static void Log(string message)
        {
            Console.Error.WriteLine("[voice] " + message);
            Console.Error.Flush();
        }

        private static void WatchParent(int pid)
        {
            Process process;
            try
            {
                process = Process.GetProcessById(pid);
            }
            catch (ArgumentException)
            {
                Log("parent " + pid + " is gone; exiting");
                Environment.Exit(0);
                return;
            }

            var thread = new Thread(() =>
            {
                process.WaitForExit();
                Log("parent exited; exiting");
                Environment.Exit(0);
            }) { IsBackground = true, Name = "parent watch" };
            thread.Start();
        }

        private static void Serve(TcpClient client, Synthesizer synth)
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            var writeLock = new object();
            var queue = new BlockingCollection<Request>();
            var reader = new StreamReader(stream, new UTF8Encoding(false));

            Send(stream, writeLock, "VOICES " + synth.Voices.Count + " " +
                                    string.Join(" ", synth.Voices.Select(v => v.Gender.Substring(0, 1))));

            // One worker per Kokoro lane, each speaking a whole line and sending it the moment it is
            // done. Lines overlap and may finish out of order: a squad in a firefight talks over itself.
            var workers = new Thread[synth.Lanes];
            for (int w = 0; w < workers.Length; w++)
            {
                int lane = w;
                workers[w] = new Thread(() =>
                {
                    foreach (var request in queue.GetConsumingEnumerable())
                    {
                        try
                        {
                            string timing;
                            float[] audio = Say(synth, lane, request.Voice, request.Text, request.Stress, out timing);
                            Log("say " + request.Id + " voice " + request.Voice + " lane " + lane + ": " + timing);
                            SendAudio(stream, writeLock, request.Id, synth.SampleRate, audio);
                        }
                        catch (IOException)
                        {
                            return;
                        }
                        catch (Exception e)
                        {
                            Log("say " + request.Id + " failed: " + e.Message);
                            TrySend(stream, writeLock, "FAIL " + request.Id + " " + e.Message.Replace('\n', ' '));
                        }
                    }
                }) { IsBackground = true, Name = "synthesis " + lane };
                workers[w].Start();
            }

            try
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (line == "CLEAR")
                    {
                        Request dropped;
                        while (queue.TryTake(out dropped))
                        {
                            TrySend(stream, writeLock, "FAIL " + dropped.Id + " cleared");
                        }

                        continue;
                    }

                    string[] parts = line.Split(new[] { ' ' }, 5);
                    if (parts.Length < 5 || parts[0] != "SAY")
                    {
                        Log("bad request: " + line);
                        continue;
                    }

                    var request = new Request { Id = parts[1], Text = parts[4] };
                    if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out request.Voice) ||
                        request.Voice < 0 || request.Voice >= synth.Voices.Count ||
                        !float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out request.Stress))
                    {
                        TrySend(stream, writeLock, "FAIL " + request.Id + " bad voice or stress");
                        continue;
                    }


                    // A radio line that waits too long is stale; keep the queue short.
                    Request oldest;
                    while (queue.Count >= MaxQueued && queue.TryTake(out oldest))
                    {
                        TrySend(stream, writeLock, "FAIL " + oldest.Id + " dropped");
                    }

                    queue.Add(request);
                }
            }
            catch (IOException)
            {
            }
            finally
            {
                queue.CompleteAdding();
                foreach (var worker in workers)
                {
                    worker.Join();
                }
            }
        }

        private static float[] Say(Synthesizer synth, int lane, int voice, string text, float stress, out string timing)
        {
            var watch = Stopwatch.StartNew();
            var line = synth.Prepare(voice, text, stress);
            if (line == null)
            {
                timing = "nothing to say";
                return new float[0];
            }

            synth.Speak(line, lane);
            float[] audio = synth.ApplyVoice(line, out timing);
            timing += ", " + watch.ElapsedMilliseconds + " ms";
            return audio;
        }

        /// <summary>
        /// --bench N: speaks N lines one after another, then the same N all at once on every lane, and
        /// prints how long each took. The second is how a burst of radio lines is served.
        /// </summary>
        private static int Bench(Synthesizer synth, int count)
        {
            string[] lines =
            {
                "Enemy squad of 4 bearing 280 about 100 meters!",
                "Taking fire from bearing 45!",
                "Enemy infantry close, bearing 120, 40 meters!",
                "Move out! We're taking Alpha, bearing 200 about 300 meters!",
                "Enemy squad of 6 moving, now bearing 300 about 150 meters!",
                "Squad 3 here, flanking your contact from the left!"
            };

            string timing;
            var watch = Stopwatch.StartNew();
            for (int i = 0; i < count; i++)
            {
                synth.Say(i % synth.Voices.Count, lines[i % lines.Length], i % 2, out timing);
            }

            long sequential = watch.ElapsedMilliseconds;

            var queue = new BlockingCollection<int>();
            for (int i = 0; i < count; i++)
            {
                queue.Add(i);
            }

            queue.CompleteAdding();
            watch.Restart();
            var threads = Enumerable.Range(0, synth.Lanes).Select(lane => new Thread(() =>
            {
                string t;
                foreach (int i in queue.GetConsumingEnumerable())
                {
                    Say(synth, lane, i % synth.Voices.Count, lines[i % lines.Length], i % 2, out t);
                    Log("bench lane " + lane + ": " + t);
                }
            })).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => t.Join());
            long concurrent = watch.ElapsedMilliseconds;

            Console.Out.WriteLine(count + " lines: one at a time " + sequential + " ms, on " + synth.Lanes +
                                  " lanes " + concurrent + " ms");
            return 0;
        }

        private static void Send(Stream stream, object writeLock, string line)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
            lock (writeLock)
            {
                stream.Write(bytes, 0, bytes.Length);
            }
        }

        private static void TrySend(Stream stream, object writeLock, string line)
        {
            try
            {
                Send(stream, writeLock, line);
            }
            catch (IOException)
            {
            }
        }

        private static void SendAudio(Stream stream, object writeLock, string id, int sampleRate, float[] audio)
        {
            byte[] header = Encoding.UTF8.GetBytes("AUDIO " + id + " " + sampleRate + " " + audio.Length + "\n");
            var pcm = new byte[audio.Length * 2];
            for (int i = 0; i < audio.Length; i++)
            {
                short s = (short)Math.Round(Math.Max(-1f, Math.Min(1f, audio[i])) * short.MaxValue);
                pcm[2 * i] = (byte)s;
                pcm[2 * i + 1] = (byte)(s >> 8);
            }

            lock (writeLock)
            {
                stream.Write(header, 0, header.Length);
                stream.Write(pcm, 0, pcm.Length);
            }
        }

        private static int SayToFile(Synthesizer synth, int voice, string text, string path, float stress)
        {
            Log("phonemes: " + synth.Phonemize(voice, text));
            string timing;
            synth.Say(voice, text, stress, out timing); // warm-up
            float[] audio = synth.Say(voice, text, stress, out timing);
            Log(timing);

            using (var w = new BinaryWriter(File.Create(path)))
            {
                int bytes = audio.Length * 2;
                w.Write(Encoding.ASCII.GetBytes("RIFF"));
                w.Write(36 + bytes);
                w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                w.Write(16);
                w.Write((short)1);
                w.Write((short)1);
                w.Write(synth.SampleRate);
                w.Write(synth.SampleRate * 2);
                w.Write((short)2);
                w.Write((short)16);
                w.Write(Encoding.ASCII.GetBytes("data"));
                w.Write(bytes);
                foreach (float f in audio)
                {
                    w.Write((short)Math.Round(Math.Max(-1f, Math.Min(1f, f)) * short.MaxValue));
                }
            }

            return 0;
        }
    }
}
