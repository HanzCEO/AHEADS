using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace MissionGunner
{
    /// <summary>
    /// Starts the local Pocket TTS server in the background. PCM responses wait in
    /// <see cref="TryTake"/> for the main thread.
    ///
    /// The server gets --parent so it shuts down with the game.
    /// See voice\pocket\server.py for the protocol.
    /// </summary>
    internal sealed class VoiceClient
    {
        /// <summary>One block of PCM, an end-of-line marker, or a failure.</summary>
        internal sealed class Result
        {
            internal int Id;
            internal int SampleRate;
            internal float[] Samples;
            internal bool Complete;
            internal string Error;
        }

        private readonly object _lock = new object();
        private readonly Queue<Result> _results = new Queue<Result>();
        private readonly Action<string> _log;
        private Process _process;
        private TcpClient _client;
        private NetworkStream _stream;
        private volatile bool _stopped;
        private volatile bool _ended;
        private int _nextId;
        private volatile string[] _languages = new string[0];

        /// <summary>
        /// How long the server gets to report its port. The workers load a model before
        /// they can speak and the game is loading its mods at the same time, so this is
        /// generous; but a server that never reports must not leave the plugin waiting
        /// for the rest of the session with no voice and no reason in the log.
        /// </summary>
        private const int ReadySeconds = 240;

        private VoiceClient(Action<string> log)
        {
            _log = log;
        }

        /// <summary>Number of squad voices, once connected; 0 until then.</summary>
        internal int VoiceCount { get; private set; }

        /// <summary>"M" or "F" per voice, once connected.</summary>
        internal string[] Genders { get; private set; }

        internal bool Connected
        {
            get { return VoiceCount > 0 && !_stopped && !_ended; }
        }

        internal bool Ended { get { return _ended; } }

        /// <summary>Starts Pocket TTS and connects in the background.</summary>
        internal static VoiceClient Start(string python, string script, string device, Action<string> log)
        {
            var client = new VoiceClient(log);
            var info = new ProcessStartInfo
            {
                FileName = python,
                Arguments = "-I -u \"" + script + "\" " +
                            "--device " + device + " --parent " + Process.GetCurrentProcess().Id +
                            " --watch-stdin",
                WorkingDirectory = Path.GetDirectoryName(script),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true
            };

            client.Background("voice connect", () =>
            {
                try { client.ConnectAndRead(info); }
                finally { client._ended = true; }
            });
            return client;
        }

        /// <summary>
        /// Asks for one line, as stressed as <paramref name="stress"/> (0 calm, 1 the actor's
        /// stressed recording); returns its id, or -1 when the server is not ready.
        /// </summary>
        internal bool Supports(string language)
        {
            return language == "english" || Array.IndexOf(_languages, language) >= 0;
        }

        internal int Say(int voice, float stress, string text, string language)
        {
            if (!Connected)
            {
                return -1;
            }

            int id = Interlocked.Increment(ref _nextId);
            text = text.Replace('\r', ' ').Replace('\n', ' ');
            string request = id + " " + voice + " " + stress.ToString("0.00", CultureInfo.InvariantCulture) + " ";
            Send(language == "english" ? "SAY " + request + text : "SAYLANG " + request + language + " " + text);
            return id;
        }

        /// <summary>Drops every line the server has not started on yet.</summary>
        internal void Clear()
        {
            if (Connected)
            {
                Send("CLEAR");
            }
        }

        internal bool TryTake(out Result result)
        {
            lock (_lock)
            {
                if (_results.Count > 0)
                {
                    result = _results.Dequeue();
                    return true;
                }
            }

            result = null;
            return false;
        }

        internal void Stop()
        {
            _stopped = true;
            try
            {
                lock (_lock)
                {
                    CloseSocket();

                    if (_process != null && !_process.HasExited)
                    {
                        _process.StandardInput.Close();
                        _process.Kill();
                    }
                }
            }
            catch (Exception)
            {
                // Already gone.
            }
        }

        private void Background(string name, ThreadStart work)
        {
            var thread = new Thread(() =>
            {
                try
                {
                    work();
                }
                catch (Exception e)
                {
                    VoiceCount = 0;
                    if (!_stopped)
                    {
                        _log("voice: " + name + " failed: " + e.Message);
                    }
                }
            }) { IsBackground = true, Name = "MissionGunner " + name };
            thread.Start();
        }

        private void ForwardLog(Process process)
        {
            string line;
            while ((line = process.StandardError.ReadLine()) != null)
            {
                _log(line);
            }
        }

        private void ConnectAndRead(ProcessStartInfo info)
        {
            Process process;
            lock (_lock)
            {
                if (_stopped) { return; }
                _process = process = Process.Start(info);
            }
            Background("voice log", () => ForwardLog(process));

            int port = ReadReadyPort(process);
            if (port < 0) { return; }
            OpenSocket(port);
            ReadGreeting(port);
            ReadResults();
        }

        private int ReadReadyPort(Process process)
        {
            // The server prints "READY port" once its models are loaded and warmed up.
            // The wait is bounded, so a server that never gets there is reported and
            // abandoned instead of holding this thread forever.
            int port = -1;
            var found = new ManualResetEvent(false);
            var reader = new Thread(() =>
            {
                try
                {
                    string line;
                    while ((line = process.StandardOutput.ReadLine()) != null)
                    {
                        if (line.StartsWith("READY ", StringComparison.Ordinal))
                        {
                            port = int.Parse(line.Substring(6), CultureInfo.InvariantCulture);
                            break;
                        }
                    }
                }
                catch (Exception)
                {
                    // The process went away mid-read; the caller reports the timeout.
                }
                finally
                {
                    found.Set();
                }
            }) { IsBackground = true, Name = "MissionGunner voice ready" };
            reader.Start();

            float deadline = ReadySeconds;
            var waited = Stopwatch.StartNew();
            while (!found.WaitOne(200))
            {
                if (_stopped || waited.Elapsed.TotalSeconds >= deadline)
                {
                    break;
                }
            }

            if (port < 0 && !_stopped)
            {
                _log("voice: the server did not report a port within " + ReadySeconds +
                     " s, so squad voices are off for this match");
            }
            return port;
        }

        private void OpenSocket(int port)
        {
            lock (_lock)
            {
                if (_stopped) { throw new IOException("voice client stopped"); }
                _client = new TcpClient();
                _client.NoDelay = true;
                _client.Connect("127.0.0.1", port);
                _stream = _client.GetStream();
            }
        }

        private void CloseSocket()
        {
            if (_client == null) { return; }
            _client.Close();
            _client = null;
        }

        private void ReadGreeting(int port)
        {
            string[] hello = ReadLine().Split(' ');
            if (hello.Length < 2 || hello[0] != "VOICES")
            {
                throw new IOException("unexpected greeting: " + string.Join(" ", hello));
            }

            int count = int.Parse(hello[1], CultureInfo.InvariantCulture);
            if (count <= 0 || count > 1024)
            {
                throw new IOException("invalid voice count");
            }
            var genders = new string[count];
            for (int i = 0; i < count; i++)
            {
                genders[i] = i + 2 < hello.Length ? hello[i + 2] : "M";
            }

            Genders = genders;
            int start = Math.Min(hello.Length, 2 + count);
            var languages = new string[hello.Length - start];
            Array.Copy(hello, start, languages, 0, languages.Length);
            _languages = languages;
            VoiceCount = count;
            _log("voice: connected on port " + port + ", " + count + " voices");
        }

        private void ReadResults()
        {
            while (!_stopped)
            {
                string[] header = ReadLine().Split(new[] { ' ' }, 4);
                var result = new Result { Id = int.Parse(header[1], CultureInfo.InvariantCulture) };

                result.Complete = header[0] != "CHUNK";
                if (header[0] == "AUDIO" || header[0] == "CHUNK")
                {
                    result.SampleRate = int.Parse(header[2], CultureInfo.InvariantCulture);
                    int samples = int.Parse(header[3], CultureInfo.InvariantCulture);
                    if (result.SampleRate < 8000 || result.SampleRate > 48000 ||
                        samples < 0 || samples > result.SampleRate * 30)
                    {
                        throw new IOException("invalid voice PCM block");
                    }
                    byte[] pcm = ReadExactly(samples * 2);
                    result.Samples = new float[samples];
                    for (int i = 0; i < samples; i++)
                    {
                        result.Samples[i] = (short)(pcm[2 * i] | (pcm[2 * i + 1] << 8)) / 32768f;
                    }
                }
                else if (header[0] != "END")
                {
                    result.Error = header.Length > 2 ? header[2] + (header.Length > 3 ? " " + header[3] : "") : header[0];
                }

                lock (_lock)
                {
                    _results.Enqueue(result);
                }
            }
        }

        private void Send(string line)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
            try
            {
                lock (_stream)
                {
                    _stream.Write(bytes, 0, bytes.Length);
                }
            }
            catch (Exception e)
            {
                _log("voice: lost the server: " + e.Message);
                _ended = true;
            }
        }

        private string ReadLine()
        {
            var bytes = new List<byte>();
            while (true)
            {
                int b = _stream.ReadByte();
                if (b < 0)
                {
                    throw new IOException("the server closed the connection");
                }

                if (b == '\n')
                {
                    return Encoding.UTF8.GetString(bytes.ToArray());
                }

                bytes.Add((byte)b);
            }
        }

        private byte[] ReadExactly(int count)
        {
            var buffer = new byte[count];
            int read = 0;
            while (read < count)
            {
                int n = _stream.Read(buffer, read, count - read);
                if (n <= 0)
                {
                    throw new IOException("the server closed the connection");
                }

                read += n;
            }

            return buffer;
        }
    }
}
