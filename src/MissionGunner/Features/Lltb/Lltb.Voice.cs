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
    /// spoken is dropped as stale. Playback starts once the complete line is available.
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
        private const float TransmissionGap = 0.25f;

        private sealed class VoiceLine
        {
            internal int Id;
            internal Actor Speaker;
            internal float Requested;
            internal bool Platoon;
            internal VoicePcmBuffer Pcm;
        }

        private static VoiceClient _voice;
        private static string _voiceDevice;
        private static bool _usingPocket;
        private static string _wantedDevice;
        private static ConfigEntry<string> _lastVoiceDevice;
        private static bool _voiceSetupRestored;
        private static float _nextVoiceSync;
        private static bool _lastLivingVoiceLeader;
        private sealed class PlayingLine
        {
            internal Actor Speaker;
            internal AudioSource Source;
            internal bool Spatial;
            internal bool Platoon;
            internal bool Radio;
            internal double ReleaseDsp;
        }

        private static readonly Dictionary<int, VoiceLine> VoicePending = new Dictionary<int, VoiceLine>();
        private static readonly List<VoiceLine> VoiceReady = new List<VoiceLine>();
        private static readonly Dictionary<int, int> VoiceOf = new Dictionary<int, int>();
        private static readonly List<PlayingLine> VoicePlaying = new List<PlayingLine>();
        private static readonly System.Random Hiss = new System.Random();

        internal static string VoiceExe
        {
            get
            {
                string dir = Path.GetDirectoryName(typeof(Lltb).Assembly.Location);
                return Path.Combine(Path.Combine(dir, "voice"), "MissionGunner.Voice.exe");
            }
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
            string selection = _lastVoiceDevice.Value;
            string[] devices = selection.Split('|');
            int index;
            if (VoiceEnabled.Value && devices.Length == 2 &&
                (devices[0] == "cpu" || int.TryParse(devices[0], NumberStyles.None, CultureInfo.InvariantCulture, out index)) &&
                (devices[1] == "cpu" || (devices[1].StartsWith("cuda:", StringComparison.Ordinal) &&
                    int.TryParse(devices[1].Substring(5), NumberStyles.None, CultureInfo.InvariantCulture, out index))))
            {
                StartVoice(selection);
            }
        }

        internal static void OnVoiceSetupRestored()
        {
            _voiceSetupRestored = true;
            _wantedDevice = CurrentVoiceDevice();
            _nextVoiceSync = Time.realtimeSinceStartup + 1f;
            MatchVoiceDevice(_wantedDevice);
        }

        private static string CurrentVoiceDevice()
        {
            return VoiceOn ? Mutators.VoiceDevice() + "|" + Mutators.VoiceDevice(true) : null;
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
            if (wanted == _voiceDevice)
            {
                if (_usingPocket && _voice != null && _voice.Ended)
                {
                    MissionGunnerPlugin.Log.LogWarning("voice: Pocket TTS stopped; switching to Kokoro");
                    StopVoice();
                    VoicePending.Clear();
                    VoiceOf.Clear();
                    StartVoice(wanted, false);
                }

                return;
            }

            StopVoice();
            ClearVoice();
            VoiceOf.Clear();
            if (wanted != null)
            {
                StartVoice(wanted);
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

        private static void StartVoice(string selection, bool preferPocket = true)
        {
            _voiceDevice = selection;
            string[] devices = selection.Split('|');
            string pocket = Path.Combine(Path.GetDirectoryName(VoiceExe), "pocket");
            string script = Path.Combine(pocket, "server.py");
            string python = Path.Combine(Path.Combine(Path.Combine(pocket, "runtime"), "Scripts"), "python.exe");
            if (preferPocket && File.Exists(Path.Combine(pocket, "ready")) && File.Exists(script) && File.Exists(python))
            {
                try
                {
                    string pocketDevice = devices[1];
                    MissionGunnerPlugin.Log.LogInfo("voice: preparing Pocket TTS on " + pocketDevice);
                    _voice = VoiceClient.Start(python, script, pocketDevice, LogVoice);
                    _usingPocket = true;
                    return;
                }
                catch (Exception e)
                {
                    MissionGunnerPlugin.Log.LogWarning("voice: could not start Pocket TTS: " + e.Message);
                }
            }

            string exe = VoiceExe;
            if (!File.Exists(exe))
            {
                MissionGunnerPlugin.Log.LogWarning("voice: " + exe + " is missing; squadmates stay silent");
                return;
            }

            try
            {
                string device = devices[0];
                MissionGunnerPlugin.Log.LogInfo("voice: starting Kokoro on device " + device);
                _voice = VoiceClient.Start(exe, null, device, LogVoice);
            }
            catch (Exception e)
            {
                MissionGunnerPlugin.Log.LogWarning("voice: could not start the server: " + e.Message);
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
            _usingPocket = false;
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
        private static void Speak(Actor speaker, string message, bool stressed, bool platoon = false)
        {
            if (_voice == null || !_voice.Connected || !VoiceOn || speaker == null ||
                (!speaker.aiControlled && speaker != LocalPlayer.actor) ||
                !CanHearVoice(speaker, platoon, PlayerHearsPlatoon()))
            {
                return;
            }

            // The chat box shows the line as it is written; the mouth says what a soldier would say
            // - "six niner" rather than "sixty nine", "anti air" rather than a noise. See Speech.
            string spoken = Speech.Say(message);

            int id = _voice.Say(VoiceFor(speaker), stressed && VoiceStressed.Value ? 1f : 0f, spoken);
            if (id >= 0)
            {
                VoicePending[id] = new VoiceLine
                {
                    Id = id,
                    Speaker = speaker,
                    Requested = Time.realtimeSinceStartup,
                    Platoon = platoon
                };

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

            VoicePending.Clear();
            VoiceReady.Clear();
            for (int i = 0; i < VoicePlaying.Count; i++)
            {
                StopVoiceSource(VoicePlaying[i].Source);
            }

            VoicePlaying.Clear();
        }

        private static void ResetVoice()
        {
            ClearVoice();
            VoiceOf.Clear();
            _lastLivingVoiceLeader = false;
        }

        /// <summary>Plays completed lines as audio clips, independent of synthesis timing.</summary>
        internal static void UpdateVoice()
        {
            bool hearsPlatoon = PlayerHearsPlatoon();
            float now = Time.realtimeSinceStartup;
            double dspNow = AudioSettings.dspTime;
            VoiceClient.Result result;
            while (_voice != null && _voice.TryTake(out result))
            {
                VoiceLine line;
                if (!VoicePending.TryGetValue(result.Id, out line))
                {
                    continue;
                }

                if (now - line.Requested > StaleSeconds || !CanHearVoice(line.Speaker, line.Platoon, hearsPlatoon))
                {
                    VoicePending.Remove(line.Id);
                    continue;
                }

                if (result.Samples != null && result.Samples.Length > 0)
                {
                    if (line.Pcm == null)
                    {
                        line.Pcm = new VoicePcmBuffer(result.SampleRate);
                    }

                    if (line.Pcm.Rate != result.SampleRate)
                    {
                        VoicePending.Remove(line.Id);
                        continue;
                    }
                    line.Pcm.Append(result.Samples);
                }

                if (result.Complete)
                {
                    VoicePending.Remove(line.Id);
                    if (result.Error == null && line.Pcm != null && line.Pcm.Count > 0)
                    {
                        VoiceReady.Add(line);
                    }

                    if (Diagnostic.Value && result.Error != null && result.Error != "cleared")
                    {
                        MissionGunnerPlugin.Log.LogInfo("voice: line " + result.Id + " not completed: " + result.Error);
                    }
                }
            }

            for (int i = VoicePlaying.Count - 1; i >= 0; i--)
            {
                var playing = VoicePlaying[i];
                if (!CanHearVoice(playing.Speaker, playing.Platoon, hearsPlatoon) ||
                    dspNow >= playing.ReleaseDsp)
                {
                    StopVoiceSource(playing.Source);
                    VoicePlaying.RemoveAt(i);
                    continue;
                }

                playing.Source.volume = VoiceVolume.Value;
                playing.Source.bypassListenerEffects = playing.Radio && EarPro.RadioBypasses;
                if (playing.Spatial)
                {
                    playing.Source.transform.position = playing.Speaker.CenterPosition();
                }
            }

            int overlap = Mathf.Max(1, VoiceOverlap.Value);
            for (int i = 0; i < VoiceReady.Count; i++)
            {
                var line = VoiceReady[i];
                if (now - line.Requested > StaleSeconds || !CanHearVoice(line.Speaker, line.Platoon, hearsPlatoon))
                {
                    VoicePending.Remove(line.Id);
                    VoiceReady.RemoveAt(i--);
                    continue;
                }

                if (VoicePlaying.Count >= overlap || IsTalking(line.Speaker))
                {
                    continue;
                }

                VoiceReady.RemoveAt(i--);
                VoicePlaying.Add(Play(line, hearsPlatoon));
            }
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
            for (int i = 0; i < VoicePlaying.Count; i++)
            {
                if (VoicePlaying[i].Speaker == speaker)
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

        private static PlayingLine Play(VoiceLine line, bool leadsSquad)
        {
            bool radio = line.Speaker != LocalPlayer.actor;
            bool spatial = radio && !leadsSquad;
            float[] samples = line.Pcm.Samples(radio);
            var clip = AudioClip.Create("MissionGunner voice", samples.Length, 1, line.Pcm.Rate, false);
            clip.SetData(samples, 0);
            var source = new GameObject("MissionGunner voice").AddComponent<AudioSource>();
            source.playOnAwake = false;
            source.clip = clip;
            source.volume = VoiceVolume.Value;
            source.dopplerLevel = 0f;
            source.bypassListenerEffects = radio && EarPro.RadioBypasses;
            source.spatialBlend = spatial ? 1f : 0f;
            if (spatial)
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
                source.panStereo = line.Platoon ? 1f : -1f;
            }

            double start = AudioSettings.dspTime + 0.05;
            source.PlayScheduled(start);
            return new PlayingLine
            {
                Speaker = line.Speaker,
                Source = source,
                Spatial = spatial,
                Platoon = line.Platoon,
                Radio = radio,
                ReleaseDsp = start + samples.Length / (double)line.Pcm.Rate + TransmissionGap
            };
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
