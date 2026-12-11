using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using BepInEx.Configuration;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Squad voices: every line a squadmate says in the chat box is also spoken, by the voice
    /// server (<see cref="VoiceClient"/>). Each bot keeps one voice for the whole level, and no two
    /// members of the fire team share one while there are voices to spare.
    ///
    /// Squad members hear their radio in 3D, with each transmission following its speaker.
    /// The squad leader hears squad radio on the left and platoon radio
    /// on the right. Squadmates talk over each other the way they would in a firefight: up
    /// to <see cref="VoiceOverlap"/> lines play at once. Nobody talks over themselves - a squadmate's
    /// next line waits until their last one is finished - and a line that waited too long to be
    /// spoken is dropped as stale. Playback starts as soon as a line has a little audio, on one
    /// streaming clip the engine keeps reading from while the rest is synthesised, so a
    /// transmission is a single voice and a single unbroken waveform.
    ///
    /// Each actor has two voices, from a calm and a stressed recording. Contact and incoming-fire
    /// reports use the stressed one, orders the calm one. Turning off <see cref="VoiceStressed"/>
    /// keeps every line calm.
    ///
    /// The server starts warming up with the last active voice device when the plugin loads.
    /// Once Ravenfield restores the match setup, the Squad Voices mutator controls the server.
    /// </summary>
    internal static partial class Lltb
    {
        internal static ConfigEntry<bool> VoiceEnabled;
        internal static Mutators.Setting<float> VoiceVolume;
        internal static Mutators.Setting<bool> VoiceStressed;
        internal static Mutators.Setting<int> VoiceOverlap;

        // The Squad Voices setting controls the distance at which the spatial voice reaches its floor.
        internal const string CarryId = "voiceCarry";
        internal const float DefaultCarry = 120f;
        private const float NearMetres = 3f;
        private const float DistanceFloorDb = -5f;

        private const bool StressedVoice = true;
        private const bool CalmVoice = false;
        private const float StaleSeconds = 8f;

        // Playback starts once this much of a line is ready, so a transmission begins well
        // before its synthesis finishes. The engine reads a little ahead of the playhead and
        // the server runs several times faster than realtime, so the lead only grows.
        private const float StartSeconds = 0.5f;

        private sealed class VoiceLine
        {
            internal int Id;
            internal Actor Speaker;
            internal float Requested;
            internal bool Platoon;
            internal bool Radio;
            internal VoicePcmBuffer Pcm;
            internal bool Complete;
            internal bool Started;
            internal bool Spatial;
            internal double StartDsp;
            internal bool StarveWarned;
        }

        private static VoiceClient _voice;
        private static string _voiceDevice;
        private static string _wantedDevice;
        private static ConfigEntry<string> _lastVoiceDevice;
        private static bool _voiceSetupRestored;
        private static float _nextVoiceSync;
        private static bool _lastLivingVoiceLeader;

        // A server that stops on its own - a worker killed for memory, a failed start -
        // is started again, further apart each time so a machine that cannot run it is
        // not relaunched every second. The count resets once a server is up.
        private static float _voiceRetryAt;
        private static int _voiceFailures;
        private const float FirstRetrySeconds = 2f;
        private const float LongestRetrySeconds = 60f;
        private sealed class PlayingLine
        {
            internal VoiceLine Line;
            internal AudioSource Source;

            // Held so the engine's callback is never collected while the clip plays.
            internal AudioClip.PCMReaderCallback Reader;
        }

        private static readonly List<VoiceLine> VoiceLines = new List<VoiceLine>();
        private static readonly Dictionary<int, VoiceLine> VoiceById = new Dictionary<int, VoiceLine>();
        private static readonly Dictionary<int, int> VoiceOf = new Dictionary<int, int>();
        private static readonly List<PlayingLine> VoicePlaying = new List<PlayingLine>();

        private static string PocketDirectory
        {
            get
            {
                string dir = Path.GetDirectoryName(typeof(Lltb).Assembly.Location);
                return Path.Combine(Path.Combine(dir, "voice"), "pocket");
            }
        }

        internal static string VoiceDevicesExe
        {
            get { return Path.Combine(PocketDirectory, "MissionGunner.VoiceDevices.exe"); }
        }

        private static bool VoiceOn
        {
            get { return VoiceEnabled.Value && Mutators.Active(Mutators.Feature.Voices); }
        }

        /// <summary>
        /// Distance in metres over which the spatial voice fades from full volume to its floor.
        /// </summary>
        private static float CarryMetres
        {
            get
            {
                return Mathf.Max(NearMetres + 1f,
                                 Mutators.Range(Mutators.Feature.Voices, CarryId, DefaultCarry));
            }
        }

        internal static void BeginVoiceWarmup(ConfigFile config)
        {
            _lastVoiceDevice = config.Bind("Squad voices", "Last active device", "",
                "Managed by Mission Gunner. Used to warm up squad voices while the game starts.");
            _voiceSetupRestored = false;
            _nextVoiceSync = 0f;

            // Only launch with well-formed device arguments from the previous session.
            string saved = _lastVoiceDevice.Value;
            string device = saved.Substring(saved.LastIndexOf('|') + 1);
            int index;
            if (VoiceEnabled.Value && (device == "cpu" || (device.StartsWith("cuda:", StringComparison.Ordinal) &&
                int.TryParse(device.Substring(5), NumberStyles.None, CultureInfo.InvariantCulture, out index))))
            {
                StartVoice(device);
            }
        }

        internal static void OnVoiceSetupRestored()
        {
            _voiceSetupRestored = true;
            _nextVoiceSync = Time.realtimeSinceStartup + 1f;
            string wanted = CurrentVoiceDevice();

            // The saved setup is restored after this callback, so the mutator can still read
            // as off here. Stopping the warm-up server now would only make SyncVoice start
            // another one a second later, paying for a second model load. Keep it and let
            // the next sync decide.
            if (wanted == null && _voice != null)
            {
                _wantedDevice = _voiceDevice;
                return;
            }

            _wantedDevice = wanted;
            MatchVoiceDevice(wanted);
        }

        private static string CurrentVoiceDevice()
        {
            return VoiceOn ? Mutators.VoiceDevice() : null;
        }

        /// <summary>
        /// Every second, from <see cref="HudRunner.Update"/>: starts, stops or moves the voice server
        /// to match the Squad Voices mutator and its device. A change has to hold for two checks in a
        /// row, so flicking through the dropdown does not restart the server each time.
        /// </summary>
        internal static void SyncVoice()
        {
            if (!_voiceSetupRestored || Time.realtimeSinceStartup < _nextVoiceSync)
            {
                return;
            }

            _nextVoiceSync = Time.realtimeSinceStartup + 1f;
            string wanted = CurrentVoiceDevice();
            if (wanted != _wantedDevice)
            {
                _wantedDevice = wanted;
                return;
            }

            MatchVoiceDevice(wanted);
        }

        private static void MatchVoiceDevice(string wanted)
        {
            if (wanted != _voiceDevice)
            {
                StopVoice();
                ClearVoice();
                VoiceOf.Clear();
                _voiceFailures = 0;
                _voiceRetryAt = 0f;
                if (wanted != null)
                {
                    StartVoice(wanted);
                }
            }
            else if (_voice != null && _voice.Ended)
            {
                // The server stopped on its own, so this match would have no voice at
                // all without starting another one.
                _voice.Stop();
                _voice = null;
                ClearVoice();
                RetryLater();
            }
            else if (_voice == null && wanted != null && _voiceRetryAt > 0f &&
                     Time.realtimeSinceStartup >= _voiceRetryAt)
            {
                _voiceRetryAt = 0f;
                StartVoice(wanted);
            }
            else if (_voice != null && _voice.Connected)
            {
                _voiceFailures = 0;
                _voiceRetryAt = 0f;
            }

            string saved = wanted ?? "";
            if (_lastVoiceDevice.Value != saved)
            {
                try
                {
                    _lastVoiceDevice.Value = saved;
                }
                catch (Exception e)
                {
                    MissionGunnerPlugin.Log.LogWarning("voice: could not save the warm-up device: " + e.Message);
                }
            }
        }

        /// <summary>Schedules the next start of a server that stopped, further out each time.</summary>
        private static void RetryLater()
        {
            _voiceFailures++;
            float delay = Mathf.Min(LongestRetrySeconds, FirstRetrySeconds * _voiceFailures);
            _voiceRetryAt = Time.realtimeSinceStartup + delay;
            MissionGunnerPlugin.Log.LogWarning("voice: Pocket TTS stopped (" + _voiceFailures +
                "); starting it again in " + delay.ToString("0") + " s");
        }

        private static void StartVoice(string device)
        {
            _voiceDevice = device;
            string pocket = PocketDirectory;
            string script = Path.Combine(pocket, "server.py");
            string runtime = Path.Combine(pocket, "runtime");
            string python = Path.Combine(runtime, "python.exe");
            if (!File.Exists(python))
            {
                python = Path.Combine(Path.Combine(runtime, "Scripts"), "python.exe");
            }

            if (!File.Exists(Path.Combine(pocket, "ready")) || !File.Exists(script) || !File.Exists(python))
            {
                MissionGunnerPlugin.Log.LogWarning("voice: Pocket TTS is missing from " + pocket);
                _voiceDevice = null;
                return;
            }

            try
            {
                MissionGunnerPlugin.Log.LogInfo("voice: preparing Pocket TTS on " + device);
                _voice = VoiceClient.Start(python, script, device, LogVoice);
            }
            catch (Exception e)
            {
                MissionGunnerPlugin.Log.LogWarning("voice: could not start the server: " + e.Message);
                _voice = null;
                _voiceDevice = null;
                RetryLater();
            }
        }

        internal static void StopVoice()
        {
            if (_voice != null)
            {
                _voice.Stop();
                _voice = null;
            }

            _voiceDevice = null;
        }

        private static void LogVoice(string line)
        {
            if (line.Contains("fatal") || line.Contains("failed") || line.Contains("lost") || line.Contains("exited"))
            {
                MissionGunnerPlugin.Log.LogWarning(line);
            }
            else if (Diagnostic.Value || !line.StartsWith("[voice] say ", StringComparison.Ordinal))
            {
                MissionGunnerPlugin.Log.LogInfo(line);
            }
        }

        /// <summary>Asks the server to speak a chat line in the actor's voice.</summary>
        private static void Speak(Actor speaker, string message, bool stressed, bool platoon = false,
                                  RadioLocalization.Contact contact = null)
        {
            if (_voice == null || !_voice.Connected || !VoiceOn || speaker == null ||
                (!speaker.aiControlled && speaker != LocalPlayer.actor) ||
                !CanHearVoice(speaker, platoon, PlayerHearsPlatoon()))
            {
                return;
            }

            // The chat box shows the line as it is written; the mouth says what a soldier would say
            // - "six niner" rather than "sixty nine", "anti air" rather than a noise. See Speech.
            int language = RadioLocalization.TeamLanguage(speaker.team);
            string code = RadioLocalization.Code(language);
            string translated = _voice.Supports(code) ? RadioLocalization.Translate(language, message, contact) : null;
            string spoken = translated ?? Speech.Say(message);

            int id = _voice.Say(VoiceFor(speaker), stressed && VoiceStressed.Value ? 1f : 0f, spoken,
                translated != null ? code : "english");
            if (id >= 0)
            {
                var line = new VoiceLine
                {
                    Id = id,
                    Speaker = speaker,
                    Requested = Time.realtimeSinceStartup,
                    Platoon = platoon,
                    Radio = speaker != LocalPlayer.actor
                };
                VoiceLines.Add(line);
                VoiceById[id] = line;

                if (Diagnostic.Value && spoken != message)
                {
                    MissionGunnerPlugin.Log.LogInfo("\"" + message + "\" is spoken as \"" + spoken + "\"");
                }
            }
        }

        /// <summary>
        /// The actor's voice for this level. The first pick comes from its actor index.
        /// Reserve the player's voice before picking one for a bot.
        /// </summary>
        private static int VoiceFor(Actor speaker)
        {
            int voice;
            if (VoiceOf.TryGetValue(speaker.actorIndex, out voice))
            {
                return voice;
            }

            int count = _voice.VoiceCount;
            var taken = new HashSet<int>();
            var player = LocalPlayer.actor;
            if (player != null && speaker != player) { taken.Add(VoiceFor(player)); }
            for (int i = 0; i < Roster.Count; i++)
            {
                int other;
                if (Roster[i] != speaker.actorIndex && VoiceOf.TryGetValue(Roster[i], out other))
                {
                    taken.Add(other);
                }
            }

            int first = (int)((uint)(speaker.actorIndex * 2654435761u) % (uint)count);
            voice = first;
            for (int step = 0; step < count; step++)
            {
                int candidate = (first + step) % count;
                if (!taken.Contains(candidate))
                {
                    voice = candidate;
                    break;
                }
            }

            VoiceOf[speaker.actorIndex] = voice;
            return voice;
        }

        private static void ClearVoice()
        {
            if (_voice != null)
            {
                _voice.Clear();
            }

            for (int i = 0; i < VoicePlaying.Count; i++)
            {
                StopVoiceSource(VoicePlaying[i].Source);
            }

            VoicePlaying.Clear();
            VoiceLines.Clear();
            VoiceById.Clear();
        }

        private static void ResetVoice()
        {
            ClearVoice();
            VoiceOf.Clear();
            _lastLivingVoiceLeader = false;
        }

        /// <summary>
        /// Starts a line as soon as it has a little audio, on a clip the engine keeps pulling
        /// from while the rest of the line is synthesised, so a transmission begins long
        /// before its synthesis finishes and stays one unbroken voice.
        /// </summary>
        internal static void UpdateVoice()
        {
            bool hearsPlatoon = PlayerHearsPlatoon();
            float now = Time.realtimeSinceStartup;
            double dspNow = AudioSettings.dspTime;
            VoiceClient.Result result;
            while (_voice != null && _voice.TryTake(out result))
            {
                VoiceLine line;
                if (!VoiceById.TryGetValue(result.Id, out line))
                {
                    continue;
                }

                if (result.Samples != null && result.Samples.Length > 0)
                {
                    if (line.Pcm == null)
                    {
                        line.Pcm = new VoicePcmBuffer(result.SampleRate, line.Radio);
                    }

                    if (line.Pcm.Rate != result.SampleRate)
                    {
                        DropLine(line);
                        continue;
                    }
                    line.Pcm.Append(result.Samples);
                }

                if (result.Complete)
                {
                    line.Complete = true;
                    if (line.Pcm != null)
                    {
                        line.Pcm.Finish();
                    }

                    if (Diagnostic.Value && result.Error != null && result.Error != "cleared")
                    {
                        MissionGunnerPlugin.Log.LogInfo("voice: line " + result.Id + " not completed: " + result.Error);
                    }
                }
            }

            // A line nobody can hear any more, one that waited too long to start, and one
            // that has played everything it has, all leave the same way. A line whose audio
            // ran dry while the server was still working on it has lost its server.
            for (int i = VoiceLines.Count - 1; i >= 0; i--)
            {
                var line = VoiceLines[i];
                if (!CanHearVoice(line.Speaker, line.Platoon, hearsPlatoon) ||
                    (line.Complete && line.Pcm == null) ||
                    (!line.Started && now - line.Requested > StaleSeconds) ||
                    (line.Started && !LineActive(line, dspNow)) ||
                    (line.Started && !line.Complete && dspNow > LineHeard(line) + 2.0))
                {
                    DropLine(line);
                }
            }

            int overlap = Mathf.Max(1, VoiceOverlap.Value);
            int active = 0;
            for (int i = 0; i < VoiceLines.Count; i++)
            {
                if (LineActive(VoiceLines[i], dspNow)) { active++; }
            }

            for (int i = 0; i < VoiceLines.Count; i++)
            {
                var line = VoiceLines[i];
                if (line.Pcm == null || line.Started) { continue; }
                if (!line.Complete && line.Pcm.Count < line.Pcm.Rate * StartSeconds) { continue; }
                if (active >= overlap || IsTalking(line.Speaker)) { continue; }

                Play(line, hearsPlatoon, dspNow);
                active++;
            }

            for (int i = 0; i < VoicePlaying.Count; i++)
            {
                var playing = VoicePlaying[i];
                if (!playing.Line.StarveWarned && playing.Line.Pcm.Starved > 0)
                {
                    playing.Line.StarveWarned = true;
                    MissionGunnerPlugin.Log.LogWarning("voice: line " + playing.Line.Id +
                        " ran dry; the engine asked for more audio than the server had ready");
                }

                playing.Source.volume = VoiceVolume.Value;
                playing.Source.bypassListenerEffects = playing.Line.Radio && EarPro.RadioBypasses;
                if (playing.Line.Spatial)
                {
                    playing.Source.transform.position = playing.Line.Speaker.CenterPosition();
                }
            }
        }

        /// <summary>Whether a line still owes audio, either unsynthesised or unplayed.</summary>
        private static bool LineActive(VoiceLine line, double dspNow)
        {
            if (!line.Started) { return false; }
            if (!line.Complete) { return true; }
            return dspNow < LineHeard(line);
        }

        /// <summary>
        /// When the audio this line has produced so far runs out, on the audio clock. Samples
        /// the engine had to fill with silence last as long as any other.
        /// </summary>
        private static double LineHeard(VoiceLine line)
        {
            var pcm = line.Pcm;
            return line.StartDsp + (pcm.Count + pcm.Starved) / (double)pcm.Rate;
        }

        /// <summary>Drops a line and stops the voice that is playing it.</summary>
        private static void DropLine(VoiceLine line)
        {
            for (int i = VoicePlaying.Count - 1; i >= 0; i--)
            {
                if (VoicePlaying[i].Line != line) { continue; }
                StopVoiceSource(VoicePlaying[i].Source);
                VoicePlaying.RemoveAt(i);
            }

            VoiceById.Remove(line.Id);
            VoiceLines.Remove(line);
        }

        private static void StopVoiceSource(AudioSource source)
        {
            if (source == null) { return; }
            source.Stop();
            UnityEngine.Object.Destroy(source.clip);
            UnityEngine.Object.Destroy(source.gameObject);
        }

        private static bool PlayerHearsPlatoon()
        {
            var player = LocalPlayer.actor;
            if (player == null) { return false; }
            if (!player.dead)
            {
                var squad = PlayerSquad();
                var leader = squad != null ? squad.Leader() : null;
                _lastLivingVoiceLeader = leader != null && leader.actor == player;
            }
            return _lastLivingVoiceLeader;
        }

        private static bool CanHearVoice(Actor speaker, bool platoon, bool hearsPlatoon)
        {
            return speaker != null && (platoon ? hearsPlatoon : speaker == LocalPlayer.actor || IsSquadNet(speaker));
        }

        private static bool IsTalking(Actor speaker)
        {
            double dspNow = AudioSettings.dspTime;
            for (int i = 0; i < VoiceLines.Count; i++)
            {
                if (VoiceLines[i].Speaker == speaker && LineActive(VoiceLines[i], dspNow))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Whether the speaker is on the player's own squad net, not another squad's.</summary>
        private static bool IsSquadNet(Actor speaker)
        {
            var fps = LocalPlayer.controller;
            var squad = fps != null ? fps.playerSquad : null;
            if (squad != null && squad.members != null)
            {
                for (int i = 0; i < squad.members.Count; i++)
                {
                    if (squad.members[i] != null && squad.members[i].actor == speaker)
                    {
                        return true;
                    }
                }

                return false;
            }

            return Roster.Contains(speaker.actorIndex);
        }

        /// <summary>
        /// One transmission on one voice. The clip is a stream the engine reads from the
        /// buffer as it plays, so blocks that arrive later join the waveform already sounding
        /// instead of starting a voice of their own and cutting it.
        /// </summary>
        private static void Play(VoiceLine line, bool hearsPlatoon, double dspNow)
        {
            bool radio = line.Radio;
            var pcm = line.Pcm;
            line.Started = true;
            line.Spatial = radio && !hearsPlatoon &&
                Mutators.Bool(Mutators.Feature.Voices, RadioLocalization.SpatialId, true);
            line.StartDsp = dspNow + 0.05;

            AudioClip.PCMReaderCallback reader = pcm.Read;
            var clip = AudioClip.Create("MissionGunner voice", pcm.Rate * VoicePcmBuffer.MaxSeconds,
                                        1, pcm.Rate, true, reader);
            var source = new GameObject("MissionGunner voice").AddComponent<AudioSource>();
            source.playOnAwake = false;
            source.clip = clip;
            source.volume = VoiceVolume.Value;
            source.dopplerLevel = 0f;
            source.bypassListenerEffects = radio && EarPro.RadioBypasses;
            source.spatialBlend = line.Spatial ? 1f : 0f;
            if (line.Spatial)
            {
                source.rolloffMode = AudioRolloffMode.Custom;
                source.minDistance = NearMetres;
                source.maxDistance = CarryMetres;
                float near = NearMetres / source.maxDistance;
                float floorGain = Mathf.Pow(10f, DistanceFloorDb / 20f);
                float slope = (floorGain - 1f) / (1f - near);
                source.SetCustomCurve(AudioSourceCurveType.CustomRolloff, new AnimationCurve(
                    new Keyframe(0f, 1f),
                    new Keyframe(near, 1f, 0f, slope),
                    new Keyframe(1f, floorGain, slope, 0f)));
                source.transform.position = line.Speaker.CenterPosition();
            }
            else if (radio)
            {
                source.panStereo = RadioLocalization.Pan(line.Platoon);
            }

            // Far enough ahead that the engine has the voice ready when its turn comes.
            source.PlayScheduled(line.StartDsp);
            VoicePlaying.Add(new PlayingLine { Line = line, Source = source, Reader = reader });
        }

        /// <summary>An RBJ cookbook biquad filter, Butterworth Q.</summary>
        private sealed class Biquad
        {
            private float _b0, _b1, _b2, _a1, _a2;
            private float _x1, _x2, _y1, _y2;

            internal static Biquad LowPass(int rate, float frequency)
            {
                return Make(rate, frequency, false);
            }

            internal static Biquad HighPass(int rate, float frequency)
            {
                return Make(rate, frequency, true);
            }

            private static Biquad Make(int rate, float frequency, bool high)
            {
                double w = 2.0 * Math.PI * frequency / rate;
                double alpha = Math.Sin(w) / (2.0 * 0.7071);
                double cos = Math.Cos(w);
                double a0 = 1.0 + alpha;
                double b1 = high ? -(1.0 + cos) : 1.0 - cos;
                double b0 = high ? (1.0 + cos) / 2.0 : (1.0 - cos) / 2.0;

                return new Biquad
                {
                    _b0 = (float)(b0 / a0),
                    _b1 = (float)(b1 / a0),
                    _b2 = (float)(b0 / a0),
                    _a1 = (float)(-2.0 * cos / a0),
                    _a2 = (float)((1.0 - alpha) / a0)
                };
            }

            internal float Next(float x)
            {
                float y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
                _x2 = _x1;
                _x1 = x;
                _y2 = _y1;
                _y1 = y;
                return y;
            }
        }
    }
}
