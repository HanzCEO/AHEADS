using System;
using System.Collections.Generic;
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
    /// A squadmate's line is heard twice: his own voice from where he is, full volume close by and
    /// gone by <see cref="CarryMetres"/>, through the ear pro with everything else - and the same
    /// words on the squad radio, band-limited with squelch, in the squad net's ear (left by
    /// default). Other squads' leaders are not standing next to the player, so platoon comms are
    /// radio only, in the platoon net's ear (right by default). Both ears are picked on the Squad
    /// Voices mutator. Squadmates talk over each other the way they would in a firefight: up
    /// to <see cref="VoiceOverlap"/> lines play at once. Nobody talks over themselves - a squadmate's
    /// next line waits until their last one is finished - and a line that waited too long to be
    /// spoken is dropped as stale. The server makes several lines at once too, so a burst of
    /// reports is not spoken one slow line after another.
    ///
    /// Each actor has two voices, from a calm and a stressed recording. Contact and incoming-fire
    /// reports use the stressed one, orders the calm one; nothing in between. The stressed voice is
    /// the stressed clip's timbre at the pace and pitch measured from it; Kokoro generates it that
    /// way, nothing is shifted afterwards. <see cref="VoiceStressed"/> off keeps every line calm.
    ///
    /// The server runs while the "Squad Voices" box on the "AHEADS: The Brotherhood" mutator is
    /// ticked, on the device picked in its settings (<see cref="SyncVoice"/>); ticking it in the menu
    /// starts loading the models before the match does.
    /// </summary>
    internal static partial class Lltb
    {
        internal static ConfigEntry<bool> VoiceEnabled;
        internal static Mutators.Setting<float> VoiceVolume;
        internal static Mutators.Setting<bool> VoiceStressed;
        internal static Mutators.Setting<int> VoiceOverlap;

        // How far a spoken line carries, on the Squad Voices settings: full volume within NearMetres
        // and silent at this distance. It is the sound of a man shouting, not a radio.
        internal const string CarryId = "voiceCarry";
        internal const float DefaultCarry = 120f;
        private const float NearMetres = 3f;

        private const bool StressedVoice = true;
        private const bool CalmVoice = false;
        private const float StaleSeconds = 8f;
        private const float TransmissionGap = 0.25f;

        private sealed class PendingLine
        {
            internal Actor Speaker;
            internal float Requested;
        }

        private sealed class ReadyLine
        {
            internal Actor Speaker;
            internal float Requested;
            internal int SampleRate;
            internal float[] Samples;
        }

        private static VoiceClient _voice;
        private static string _voiceDevice;
        private static string _wantedDevice;
        private static float _nextVoiceSync;
        private sealed class PlayingLine
        {
            internal Actor Speaker;
            internal AudioSource Source;
            internal AudioSource Radio;
            internal bool Spatial;
            internal float Until;
        }

        private static readonly Dictionary<int, PendingLine> VoicePending = new Dictionary<int, PendingLine>();
        private static readonly List<ReadyLine> VoiceReady = new List<ReadyLine>();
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
        /// How far a spoken line carries, metres: full volume within <see cref="NearMetres"/> and
        /// nothing at this distance. A voice is not a radio - it falls away with the ground between.
        /// </summary>
        private static float CarryMetres
        {
            get
            {
                return Mathf.Max(NearMetres + 1f,
                                 Mutators.Range(Mutators.Feature.Voices, CarryId, DefaultCarry));
            }
        }

        /// <summary>
        /// Every second, from <see cref="HudRunner.Update"/>: starts, stops or moves the voice server
        /// to match the Squad Voices mutator and its device. A change has to hold for two checks in a
        /// row, so flicking through the dropdown does not restart the server each time.
        /// </summary>
        internal static void SyncVoice()
        {
            if (Time.realtimeSinceStartup < _nextVoiceSync)
            {
                return;
            }

            _nextVoiceSync = Time.realtimeSinceStartup + 1f;
            string wanted = VoiceOn ? Mutators.VoiceDevice() : null;
            if (wanted != _wantedDevice)
            {
                _wantedDevice = wanted;
                return;
            }

            if (wanted == _voiceDevice && (wanted == null) == (_voice == null))
            {
                return;
            }

            StopVoice();
            ClearVoice();
            if (wanted != null)
            {
                StartVoice(wanted);
            }
        }

        private static void StartVoice(string device)
        {
            _voiceDevice = device;
            string exe = VoiceExe;
            if (!File.Exists(exe))
            {
                MissionGunnerPlugin.Log.LogWarning("voice: " + exe + " is missing; squadmates stay silent");
                return;
            }

            try
            {
                MissionGunnerPlugin.Log.LogInfo("voice: starting the server on device " + device);
                _voice = VoiceClient.Start(exe, device, LogVoice);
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
        private static void Speak(Actor speaker, string message, bool stressed)
        {
            if (_voice == null || !_voice.Connected || !VoiceOn || speaker == null ||
                (!speaker.aiControlled && speaker != LocalPlayer.actor))
            {
                return;
            }

            // The chat box shows the line as it is written; the mouth says what a soldier would say
            // - "six niner" rather than "sixty nine", "anti air" rather than a noise. See Speech.
            string spoken = Speech.Say(message);

            int id = _voice.Say(VoiceFor(speaker), stressed && VoiceStressed.Value ? 1f : 0f, spoken);
            if (id >= 0)
            {
                VoicePending[id] = new PendingLine { Speaker = speaker, Requested = Time.realtimeSinceStartup };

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

        /// <summary>Drops every line not yet heard: the radio belongs to one life.</summary>
        /// <summary>
        /// How loud a squadmate's own voice in the world is, 0 to 1, on top of the configured volume.
        /// NerveSystem fades this down with the rest of the world after the player dies. The radio -
        /// squad and platoon nets alike - is not faded: it is heard for as long as the player is dead.
        /// </summary>
        internal static float RadioGain = 1f;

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
                if (VoicePlaying[i].Source != null)
                {
                    UnityEngine.Object.Destroy(VoicePlaying[i].Source.gameObject);
                }

                if (VoicePlaying[i].Radio != null)
                {
                    UnityEngine.Object.Destroy(VoicePlaying[i].Radio.gameObject);
                }
            }

            VoicePlaying.Clear();
        }

        private static void ResetVoice()
        {
            ClearVoice();
            VoiceOf.Clear();
        }

        /// <summary>Every frame, from <see cref="HudRunner.Update"/>: collects and plays finished lines.</summary>
        internal static void UpdateVoice()
        {
            if (_voice == null)
            {
                return;
            }

            VoiceClient.Result result;
            while (_voice.TryTake(out result))
            {
                PendingLine pending;
                if (!VoicePending.TryGetValue(result.Id, out pending))
                {
                    continue; // cleared while it was being spoken
                }

                VoicePending.Remove(result.Id);
                if (result.Samples == null)
                {
                    if (Diagnostic.Value && result.Error != "cleared")
                    {
                        MissionGunnerPlugin.Log.LogInfo("voice: line " + result.Id + " not spoken: " + result.Error);
                    }

                    continue;
                }

                VoiceReady.Add(new ReadyLine
                {
                    Speaker = pending.Speaker,
                    Requested = pending.Requested,
                    SampleRate = result.SampleRate,
                    Samples = result.Samples
                });
            }

            float now = Time.realtimeSinceStartup;
            for (int i = VoicePlaying.Count - 1; i >= 0; i--)
            {
                if (now >= VoicePlaying[i].Until)
                {
                    VoicePlaying.RemoveAt(i);
                }
            }

            // The gain is read live rather than baked in at play time, so a fade that starts halfway
            // through a line still applies to it. A line that comes from where the man is follows him
            // as he talks, because nobody stops walking to say it.
            for (int i = 0; i < VoicePlaying.Count; i++)
            {
                var playing = VoicePlaying[i];
                // The radio is in the player's ear, not in the world: the death deafen does not reach
                // it, so the net is heard for as long as the player is dead.
                if (playing.Radio != null)
                {
                    playing.Radio.volume = VoiceVolume.Value;
                }

                var source = playing.Source;
                if (source == null)
                {
                    continue;
                }

                source.volume = VoiceVolume.Value * (playing.Spatial ? RadioGain : 1f);

                if (playing.Spatial && playing.Speaker != null)
                {
                    source.transform.position = playing.Speaker.CenterPosition();
                }
            }

            // Oldest first, each as soon as there is room and its speaker has finished their last line.
            int overlap = Mathf.Max(1, VoiceOverlap.Value);
            for (int i = 0; i < VoiceReady.Count && VoicePlaying.Count < overlap; i++)
            {
                var line = VoiceReady[i];
                if (now - line.Requested > StaleSeconds || line.Samples.Length == 0 ||
                    line.Speaker == null)
                {
                    VoiceReady.RemoveAt(i--);
                    continue;
                }

                if (IsTalking(line.Speaker))
                {
                    continue;
                }

                VoiceReady.RemoveAt(i--);
                AudioSource source;
                AudioSource radio;
                bool spatial;
                float seconds = Play(line, out source, out radio, out spatial);
                VoicePlaying.Add(new PlayingLine
                {
                    Speaker = line.Speaker,
                    Source = source,
                    Radio = radio,
                    Spatial = spatial,
                    Until = now + seconds + TransmissionGap
                });
            }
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

        /// <summary>
        /// Plays one line. A man on the player's own fire team is heard twice, the way a squad
        /// actually talks: his voice from where he stands, falling away with distance, and the same
        /// words on the squad radio in the squad net's ear, which carries however far apart the two
        /// of them are. A squad leader elsewhere on the platoon net is only a transmission. Returns
        /// how long the line lasts.
        /// </summary>
        private static float Play(ReadyLine line, out AudioSource source, out AudioSource radio,
                                  out bool spatial)
        {
            radio = null;
            if (line.Speaker == LocalPlayer.actor)
            {
                spatial = false;
                float secondsSpoken;
                source = MakeSource(line.Samples, line.SampleRate, out secondsSpoken);
                source.volume = VoiceVolume.Value;
                source.spatialBlend = 0f;
                source.Play();
                return secondsSpoken;
            }
            float[] keyed = RadioFilter(line.Samples, line.SampleRate);
            spatial = line.Speaker != null && IsSquadNet(line.Speaker);

            float seconds;
            if (spatial)
            {
                // His own voice, in the world: no radio band-limiting, because it is not a radio.
                // The ear pro's microphones hear it with everything else.
                source = MakeSource(line.Samples, line.SampleRate, out seconds);
                source.volume = VoiceVolume.Value * RadioGain;
                source.spatialBlend = 1f;
                source.rolloffMode = AudioRolloffMode.Linear;
                source.minDistance = NearMetres;
                source.maxDistance = CarryMetres;
                source.transform.position = line.Speaker.CenterPosition();
                source.bypassListenerEffects = false;

                // The squad radio. The key opens a moment before the voice, so it is started with
                // the voice offset into its squelch: the two stay in step.
                float radioSeconds;
                radio = MakeSource(keyed, line.SampleRate, out radioSeconds);
                radio.spatialBlend = 0f;
                radio.panStereo = Mutators.CommsEar(Mutators.SquadCommsField, 0);
                radio.bypassListenerEffects = EarPro.RadioBypasses;
                radio.Play();
                source.PlayDelayed(RadioLead);
                seconds = radioSeconds;
            }
            else
            {
                source = MakeSource(keyed, line.SampleRate, out seconds);
                source.spatialBlend = 0f;
                source.panStereo = Mutators.CommsEar(Mutators.PlatoonCommsField, 1);
                source.bypassListenerEffects = EarPro.RadioBypasses;
                source.Play();
            }

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "voice: " + line.Speaker.name + (spatial ? " aloud and on the squad radio, " : " over the radio, ") +
                    seconds.ToString("0.0") + " s");
            }

            return seconds;
        }

        /// <summary>The squelch before the voice on a keyed line, seconds (see <see cref="RadioFilter"/>).</summary>
        private const float RadioLead = 0.08f;

        /// <summary>A one-shot source for these samples that cleans itself up when it is done.</summary>
        private static AudioSource MakeSource(float[] samples, int rate, out float seconds)
        {
            var clip = AudioClip.Create("MissionGunner voice", samples.Length, 1, rate, false);
            clip.SetData(samples, 0);

            var go = new GameObject("MissionGunner voice");
            var source = go.AddComponent<AudioSource>();
            source.clip = clip;
            source.volume = VoiceVolume.Value;
            source.playOnAwake = false;
            source.dopplerLevel = 0f;

            seconds = samples.Length / (float)rate;
            UnityEngine.Object.Destroy(go, seconds + RadioLead + 0.5f);
            UnityEngine.Object.Destroy(clip, seconds + RadioLead + 1f);
            return source;
        }

        /// <summary>
        /// A handheld radio: 300 Hz - 3 kHz, driven into soft clipping, a little hiss under the
        /// voice, and a burst of squelch as the key opens and closes.
        /// </summary>
        private static float[] RadioFilter(float[] voice, int rate)
        {
            int open = rate * 8 / 100;
            int close = rate * 14 / 100;
            var output = new float[open + voice.Length + close];

            var highPass = Biquad.HighPass(rate, 300f);
            var lowPass1 = Biquad.LowPass(rate, 3000f);
            var lowPass2 = Biquad.LowPass(rate, 3000f);

            for (int i = 0; i < output.Length; i++)
            {
                int v = i - open;
                bool keyed = v >= 0 && v < voice.Length;
                float noise = (float)(Hiss.NextDouble() * 2.0 - 1.0);
                float x = keyed ? voice[v] * 3f + noise * 0.02f : noise * 0.25f;

                x = lowPass2.Next(lowPass1.Next(highPass.Next(x)));
                output[i] = (float)Math.Tanh(x) * 0.8f;
            }

            return output;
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
