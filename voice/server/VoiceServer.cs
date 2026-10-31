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
    ///   MissionGunner.Voice.exe --say VOICE "text" out.wav [STRESS]   (one line to a wav, for testing)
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
    /// Lines are spoken one at a time in the order received.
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

            try
            {
                var load = Stopwatch.StartNew();
                using (var synth = new Synthesizer(models, threads, device))
                {
                    Log("models loaded in " + load.ElapsedMilliseconds + " ms on " + synth.Device + ", " +
                        synth.Voices.Count + " voices");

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

            int index;
            if (int.TryParse(choice, NumberStyles.Integer, CultureInfo.InvariantCulture, out index))
            {
                return index;
            }

            var adapters = Adapters.List().OrderBy(a => a.DedicatedMemory).ToList();
            foreach (var a in adapters)
            {
                Log("adapter " + a);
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

            var worker = new Thread(() =>
            {
                foreach (var request in queue.GetConsumingEnumerable())
                {
                    try
                    {
                        string timing;
                        float[] audio = synth.Say(request.Voice, request.Text, request.Stress, out timing);
                        Log("say " + request.Id + " voice " + request.Voice + ": " + timing);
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
            }) { IsBackground = true, Name = "synthesis" };
            worker.Start();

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
                worker.Join();
            }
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
