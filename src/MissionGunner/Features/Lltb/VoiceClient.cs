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
    /// Connects to a prewarmed Pocket TTS server or starts a voice server. PCM responses wait in
    /// <see cref="TryTake"/> for the main thread.
    ///
    /// A server started by the game gets --parent. A prewarmed server exits when its client disconnects.
    /// See voice\server\VoiceServer.cs for the protocol.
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

        /// <summary>Starts the server at <paramref name="exe"/>; connection happens in the background.</summary>
        internal static VoiceClient Start(string exe, string script, string device, Action<string> log)
        {
            var client = new VoiceClient(log);
            var info = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = (script == null ? "" : "-u \"" + script + "\" ") +
                            "--device " + device + " --parent " + Process.GetCurrentProcess().Id,
                WorkingDirectory = Path.GetDirectoryName(exe),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = script != null
            };

            client.Background("voice connect", () =>
            {
                try { client.ConnectAndRead(info, script, device); }
                finally { client._ended = true; }
            });
            return client;
        }

        /// <summary>
        /// Asks for one line, as stressed as <paramref name="stress"/> (0 calm, 1 the actor's
        /// stressed recording); returns its id, or -1 when the server is not ready.
        /// </summary>
        internal int Say(int voice, float stress, string text)
        {
            if (!Connected)
            {
                return -1;
            }

            int id = Interlocked.Increment(ref _nextId);
            text = text.Replace('\r', ' ').Replace('\n', ' ');
            Send("SAY " + id + " " + voice + " " + stress.ToString("0.00", CultureInfo.InvariantCulture) + " " + text);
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
                        if (_process.StartInfo.RedirectStandardInput)
                        {
                            _process.StandardInput.Close();
                        }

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

        private void ConnectAndRead(ProcessStartInfo info, string script, string device)
        {
            if (script != null && TryAttach(script, device))
            {
                ReadResults();
                return;
            }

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

        private bool TryAttach(string script, string device)
        {
            string marker = Path.Combine(Path.GetDirectoryName(script), "prewarmed");
            if (!File.Exists(marker)) { return false; }

            try
            {
                string[] fields = File.ReadAllText(marker).Trim().Split(' ');
                int port;
                if (fields.Length != 3 || fields[0] != device || fields[2].Length != 48 ||
                    !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out port) ||
                    port <= 0 || port > 65535)
                {
                    return false;
                }

                var stream = OpenSocket(port);
                stream.ReadTimeout = 3000;
                byte[] hello = Encoding.ASCII.GetBytes("ATTACH " + fields[2] + "\n");
                stream.Write(hello, 0, hello.Length);
                ReadGreeting(port);
                stream.ReadTimeout = Timeout.Infinite;
                _log("voice: using prewarmed Pocket TTS on " + device);
                return true;
            }
            catch (Exception e)
            {
                lock (_lock) { CloseSocket(); }
                if (!_stopped)
                {
                    _log("voice: prewarm handoff failed: " + e.Message + "; starting Pocket TTS");
                }
                return false;
            }
        }

        private int ReadReadyPort(Process process)
        {
            // The server prints "READY port" once its models are loaded and warmed up.
            string line;
            int port = -1;
            while ((line = process.StandardOutput.ReadLine()) != null)
            {
                if (line.StartsWith("READY ", StringComparison.Ordinal))
                {
                    port = int.Parse(line.Substring(6), CultureInfo.InvariantCulture);
                    break;
                }
            }

            if (port < 0 && !_stopped)
            {
                _log("voice: the server exited before it was ready");
            }
            return port;
        }

        private NetworkStream OpenSocket(int port)
        {
            lock (_lock)
            {
                if (_stopped) { throw new IOException("voice client stopped"); }
                _client = new TcpClient();
                _client.NoDelay = true;
                _client.Connect("127.0.0.1", port);
                _stream = _client.GetStream();
                return _stream;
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
