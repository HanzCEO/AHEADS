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
    /// Runs the squad voice server (voice\MissionGunner.Voice.exe next to the plugin) and talks to
    /// it over its localhost socket. Plain .NET, no Unity: everything here runs on background
    /// threads, and finished lines wait in <see cref="TryTake"/> for the main thread.
    ///
    /// The server is started with --parent, so it exits with the game even when the game crashes.
    /// See voice\server\VoiceServer.cs for the protocol.
    /// </summary>
    internal sealed class VoiceClient
    {
        /// <summary>One finished line; Samples is null when the server could not speak it.</summary>
        internal sealed class Result
        {
            internal int Id;
            internal int SampleRate;
            internal float[] Samples;
            internal string Error;
        }

        private readonly object _lock = new object();
        private readonly Queue<Result> _results = new Queue<Result>();
        private readonly Action<string> _log;
        private Process _process;
        private TcpClient _client;
        private NetworkStream _stream;
        private volatile bool _stopped;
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
            get { return VoiceCount > 0 && !_stopped; }
        }

        /// <summary>Starts the server at <paramref name="exe"/>; connection happens in the background.</summary>
        internal static VoiceClient Start(string exe, string device, Action<string> log)
        {
            var client = new VoiceClient(log);
            var info = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "--device " + device + " --parent " + Process.GetCurrentProcess().Id,
                WorkingDirectory = Path.GetDirectoryName(exe),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            client._process = Process.Start(info);
            client.Background("voice log", client.ForwardLog);
            client.Background("voice connect", client.ConnectAndRead);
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
                if (_client != null)
                {
                    _client.Close();
                }

                if (_process != null && !_process.HasExited)
                {
                    _process.Kill();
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

        private void ForwardLog()
        {
            string line;
            while ((line = _process.StandardError.ReadLine()) != null)
            {
                _log(line);
            }
        }

        private void ConnectAndRead()
        {
            // The server prints "READY port" once its models are loaded and warmed up.
            string line;
            int port = -1;
            while ((line = _process.StandardOutput.ReadLine()) != null)
            {
                if (line.StartsWith("READY ", StringComparison.Ordinal))
                {
                    port = int.Parse(line.Substring(6), CultureInfo.InvariantCulture);
                    break;
                }
            }

            if (port < 0)
            {
                if (!_stopped)
                {
                    _log("voice: the server exited before it was ready");
                }

                return;
            }

            _client = new TcpClient();
            _client.NoDelay = true;
            _client.Connect("127.0.0.1", port);
            _stream = _client.GetStream();

            string[] hello = ReadLine().Split(' ');
            if (hello.Length < 2 || hello[0] != "VOICES")
            {
                throw new IOException("unexpected greeting: " + string.Join(" ", hello));
            }

            int count = int.Parse(hello[1], CultureInfo.InvariantCulture);
            var genders = new string[count];
            for (int i = 0; i < count; i++)
            {
                genders[i] = i + 2 < hello.Length ? hello[i + 2] : "M";
            }

            Genders = genders;
            VoiceCount = count;
            _log("voice: connected on port " + port + ", " + count + " voices");

            while (!_stopped)
            {
                string[] header = ReadLine().Split(new[] { ' ' }, 4);
                var result = new Result { Id = int.Parse(header[1], CultureInfo.InvariantCulture) };

                if (header[0] == "AUDIO")
                {
                    result.SampleRate = int.Parse(header[2], CultureInfo.InvariantCulture);
                    int samples = int.Parse(header[3], CultureInfo.InvariantCulture);
                    byte[] pcm = ReadExactly(samples * 2);
                    result.Samples = new float[samples];
                    for (int i = 0; i < samples; i++)
                    {
                        result.Samples[i] = (short)(pcm[2 * i] | (pcm[2 * i + 1] << 8)) / 32768f;
                    }
                }
                else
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
                VoiceCount = 0;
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
