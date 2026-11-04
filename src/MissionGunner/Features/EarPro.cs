using System;
using BepInEx.Configuration;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Feature 9: ear pro. The player wears electronic hearing protection modelled on the US Army's
    /// TCAPS (Tactical Communication and Protective System): sealed earpieces whose outside
    /// microphones play the world back through a level-dependent amplifier.
    ///
    ///   * Hear-through. With the ears sealed, everything outside is heard through the microphones,
    ///     band-limited the way earpiece microphones and speakers are (<see cref="LowCut"/> to
    ///     <see cref="HighCut"/>). Both ears are processed with one linked gain, so direction is kept.
    ///   * Situational awareness. Quiet sounds - footsteps, movement, distant voices - are raised by
    ///     up to <see cref="AmbientGain"/>. Near silence is not raised, so there is no hiss pumping up
    ///     between sounds.
    ///   * Noise cancelling. Whatever has been sitting at the same level for about a second is
    ///     background - a river, wind, an engine, a crowd - and is pushed down by up to
    ///     <see cref="CancelDepth"/>. A quiet background is left alone; a loud one is taken right
    ///     down. Anything that rises above the background is a sound and comes through, so a footstep
    ///     by the water is louder than the water, not lost in it.
    ///   * Impulse protection. Anything louder than <see cref="OutputLimit"/> is held to it: the gain
    ///     clamps within a fraction of a millisecond of a shot or blast and recovers over
    ///     <see cref="Recovery"/>. Gunfire becomes a flat crack instead of a wall, and the quiet
    ///     sounds come back a moment after each shot, the way real level-dependent ear pro "pumps".
    ///   * Radio straight to the ear. Squad radio (feature 7) plays in the earpiece, not through the
    ///     microphones, so it stays clear over gunfire.
    ///
    /// The six settings are on the "AHEADS: Ear Pro" mutator's settings button, saved with the
    /// match setup; only the Enabled master switch is in the BepInEx config.
    ///   * No ringing ears. A blast still knocks the player about, but the game's deafened mix after
    ///     it lasts <see cref="DeafSeconds"/> instead of 5 s and fades back in 2 s instead of 8.
    ///
    /// The processing is an <see cref="MonoBehaviour.OnAudioFilterRead"/> filter on whichever
    /// <see cref="AudioListener"/> is live, so it works on the game's whole mix after its own mixer.
    /// It runs while the player is alive; the deploy screen and spectating are heard unprocessed.
    /// </summary>
    internal static class EarPro
    {
        internal static ConfigEntry<bool> Enabled;

        /// <summary>Enabled, and the "AHEADS: Ear Pro" mutator is ticked for this match.</summary>
        internal static bool On
        {
            get { return Enabled.Value && Mutators.Active(Mutators.Feature.EarPro); }
        }

        // The settings live on the mutator (its settings button); these are their ids and defaults.
        internal const string GainId = "gain";
        internal const string LimitId = "limit";
        internal const string RecoveryId = "recovery";
        internal const string RadioId = "radioInEar";
        internal const string DeafId = "deafness";
        internal const string CancelId = "cancel";

        internal const float DefaultGain = 9f;
        internal const float DefaultLimit = -18f;
        internal const float DefaultRecovery = 150f;
        internal const bool DefaultRadioInEar = true;
        internal const float DefaultDeafSeconds = 1f;
        internal const float DefaultCancel = 18f;

        /// <summary>How much quiet sounds are raised, dB: the earpieces' volume knob.</summary>
        internal static float AmbientGain
        {
            get { return Mutators.Range(Mutators.Feature.EarPro, GainId, DefaultGain); }
        }

        /// <summary>The loudest the earpieces play, dB below full scale.</summary>
        internal static float OutputLimit
        {
            get { return Mutators.Range(Mutators.Feature.EarPro, LimitId, DefaultLimit); }
        }

        /// <summary>How long quiet sounds take to come back after a shot, ms.</summary>
        internal static float Recovery
        {
            get { return Mutators.Range(Mutators.Feature.EarPro, RecoveryId, DefaultRecovery); }
        }

        /// <summary>Squad radio plays in the earpiece, past the hear-through.</summary>
        internal static bool RadioInEar
        {
            get { return Mutators.Bool(Mutators.Feature.EarPro, RadioId, DefaultRadioInEar); }
        }

        /// <summary>How long the deafened mix holds after a blast, seconds.</summary>
        internal static float DeafSeconds
        {
            get { return Mutators.Range(Mutators.Feature.EarPro, DeafId, DefaultDeafSeconds); }
        }

        /// <summary>
        /// How much of the steady background - a river, wind, an engine, a crowd - the earpieces take
        /// out, dB. This is the noise cancelling: what has been sitting at the same level for a
        /// second is background and gets pushed down, and what rises above it is a sound and comes
        /// through.
        /// </summary>
        internal static float CancelDepth
        {
            get { return Mutators.Range(Mutators.Feature.EarPro, CancelId, DefaultCancel); }
        }

        // Earpiece microphone and speaker bandwidth.
        internal const float LowCut = 150f;
        internal const float HighCut = 7000f;

        private static AudioListener _listener;
        private static float _nextFind;

        /// <summary>Whether the earpieces are in: the feature is on and the player is alive.</summary>
        internal static bool Worn
        {
            get { return On && LocalPlayer.actor != null && !LocalPlayer.actor.dead; }
        }

        /// <summary>Every frame, from <see cref="HudRunner.Update"/>: keeps the filter on the live listener.</summary>
        internal static void Tick()
        {
            bool worn = Worn;
            if (_listener == null || !_listener.isActiveAndEnabled)
            {
                if (!worn || Time.realtimeSinceStartup < _nextFind)
                {
                    return;
                }

                // The player's camera, a vehicle camera and the spectator camera each carry their own.
                _nextFind = Time.realtimeSinceStartup + 0.5f;
                _listener = null;
                var listeners = UnityEngine.Object.FindObjectsOfType<AudioListener>();
                for (int i = 0; i < listeners.Length; i++)
                {
                    if (listeners[i].isActiveAndEnabled)
                    {
                        _listener = listeners[i];
                        break;
                    }
                }

                if (_listener == null)
                {
                    return;
                }
            }

            var filter = _listener.GetComponent<EarProFilter>();
            if (filter == null)
            {
                if (!worn)
                {
                    return;
                }

                filter = _listener.gameObject.AddComponent<EarProFilter>();
            }

            filter.Configure(worn, AudioSettings.outputSampleRate, AmbientGain, OutputLimit, Recovery, CancelDepth);
        }

        /// <summary>Squad radio goes to the earpiece speaker, past the hear-through processing.</summary>
        internal static bool RadioBypasses
        {
            get { return Worn && RadioInEar; }
        }

        /// <summary>FpsActorController.Deafen postfix: the deafened mix lifts sooner.</summary>
        internal static void ShortenDeafness(FpsActorController fps)
        {
            if (!Worn || fps == null || NerveSystem.Deafened)
            {
                return;
            }

            fps.CancelInvoke("Undeafen");
            fps.Invoke("Undeafen", DeafSeconds);
        }

        /// <summary>FpsActorController.Undeafen prefix: fades back in 2 s instead of 8; false skips vanilla.</summary>
        internal static bool Undeafen()
        {
            // A death holds the mix down until the player is back in the world. The game's own
            // undeaden four seconds later would open it again over a dead player, so it is skipped
            // outright - and this is checked before the earpieces are, because they are out while the
            // player is dead, which is exactly when this matters.
            if (NerveSystem.Deafened)
            {
                return false;
            }

            if (!Worn || GameManager.gameOver)
            {
                return true;
            }

            AudioManager.TransitionToDefaultPlayerMix(2f);
            return false;
        }

        internal static void Reset()
        {
            _listener = null;
            _nextFind = 0f;
        }
    }

    /// <summary>
    /// The hear-through processing on the audio thread. Settings arrive from the main thread through
    /// <see cref="Configure"/>; the filter fades between processed and plain sound over 50 ms when
    /// the earpieces go in or come out, so there is no click.
    /// </summary>
    internal sealed class EarProFilter : MonoBehaviour
    {
        // The level detector: near-instant on a transient, a short hold before it lets go.
        private const float DetectorAttackMs = 0.05f;
        private const float DetectorReleaseMs = 30f;

        // Below Floor nothing is raised; full ambient gain from Floor + Knee up.
        private const float FloorDb = -66f;
        private const float KneeDb = 12f;

        // The background: a slow envelope that settles on whatever has been steady for about a
        // second. A river, wind or an engine sits still long enough to be measured; gunfire, voices
        // and footsteps do not.
        private const float BedAttackMs = 500f;
        private const float BedReleaseMs = 1500f;

        // How far above the background a sound has to be before it counts as a sound rather than as
        // the background itself; how loud the background has to be before the earplug bothers with
        // it at all; and how slowly the cancelling gain moves, because it is not an impulse and a
        // gate that slams shut on every footstep clicks.
        private const float BedKneeDb = 10f;
        private const float BedQuietDb = -55f;
        private const float BedLoudDb = -30f;
        private const float CancelAttackMs = 40f;
        private const float CancelReleaseMs = 400f;

        private volatile bool _worn;
        private volatile int _rate = 48000;
        private volatile float _ambientDb = 9f;
        private volatile float _limitDb = -24f;
        private volatile float _recoveryMs = 150f;
        private volatile float _cancelDb = 18f;

        private float _mix;
        private float _envelope;
        private float _gain = 1f;
        private float _bed;
        private float _cancel = 1f;
        // Real level-dependent ear pro clamps in under a millisecond; a 1 ms look-ahead lets this
        // clamp before the edge of the shot instead of after it.
        private const int LookaheadMs = 1;

        private float[] _delay = new float[0];
        private int _delayAt;
        private Biquad[] _low = new Biquad[0];
        private Biquad[] _high = new Biquad[0];
        private int _filterRate;
        private int _filterChannels;

        internal void Configure(bool worn, int rate, float ambientDb, float limitDb, float recoveryMs,
                                float cancelDb)
        {
            _worn = worn;
            _rate = rate;
            _ambientDb = ambientDb;
            _limitDb = limitDb;
            _recoveryMs = recoveryMs;
            _cancelDb = cancelDb;
        }

        private void OnAudioFilterRead(float[] data, int channels)
        {
            if (!_worn && _mix <= 0f)
            {
                return;
            }

            int rate = _rate;
            if (rate != _filterRate || channels != _filterChannels)
            {
                _filterRate = rate;
                _filterChannels = channels;
                _low = new Biquad[channels];
                _high = new Biquad[channels];
                _delay = new float[Math.Max(1, rate * LookaheadMs / 1000) * channels];
                _delayAt = 0;
                for (int c = 0; c < channels; c++)
                {
                    _high[c] = Biquad.HighPass(rate, EarPro.LowCut);
                    _low[c] = Biquad.LowPass(rate, EarPro.HighCut);
                }
            }

            float detectorAttack = Coefficient(DetectorAttackMs, rate);
            float detectorRelease = Coefficient(DetectorReleaseMs, rate);
            float gainAttack = Coefficient(0.3f, rate);
            float gainRelease = Coefficient(Mathf.Max(10f, _recoveryMs), rate);
            float bedAttack = Coefficient(BedAttackMs, rate);
            float bedRelease = Coefficient(BedReleaseMs, rate);
            float cancelAttack = Coefficient(CancelAttackMs, rate);
            float cancelRelease = Coefficient(CancelReleaseMs, rate);
            float mixStep = 1f / (0.05f * rate);
            float ambientDb = _ambientDb;
            float limitDb = _limitDb;
            float cancelDb = _cancelDb;
            bool worn = _worn;

            for (int i = 0; i + channels <= data.Length; i += channels)
            {
                // One level for both ears, so a sound keeps its side.
                float peak = 0f;
                for (int c = 0; c < channels; c++)
                {
                    float a = Math.Abs(data[i + c]);
                    if (a > peak)
                    {
                        peak = a;
                    }
                }

                _envelope = peak > _envelope
                    ? peak + (_envelope - peak) * detectorAttack
                    : peak + (_envelope - peak) * detectorRelease;

                float levelDb = 20f * (float)Math.Log10(_envelope + 1e-9f);

                // The background, measured slowly, so it is the river and not the footsteps in it.
                _bed = _envelope > _bed
                    ? _envelope + (_bed - _envelope) * bedAttack
                    : _envelope + (_bed - _envelope) * bedRelease;

                float bedDb = 20f * (float)Math.Log10(_bed + 1e-9f);

                float raise = ambientDb * Mathf.Clamp01((levelDb - FloorDb) / KneeDb);

                // Noise cancelling. How much of this instant is the background rather than something
                // happening in it, and how much the background is worth taking out at all: a quiet
                // forest is left alone, a loud river is pushed right down, and a footstep, a voice or
                // a shot comes back up through it because it is no longer at the background level.
                //
                // The hear-through gain is undone for the background as well, because that gain is
                // for sounds and a river is not one: without this, a river raised 9 dB and cancelled
                // 18 would only come out 9 dB down, and the slider would be lying about its depth.
                float bedness = Mathf.Clamp01(1f - (levelDb - bedDb) / BedKneeDb);
                float depth = cancelDb * Mathf.Clamp01((bedDb - BedQuietDb) / (BedLoudDb - BedQuietDb));
                float cut = (depth + ambientDb) * bedness;
                float cancelTarget = (float)Math.Pow(10.0, -cut / 20.0);

                _cancel = cancelTarget < _cancel
                    ? cancelTarget + (_cancel - cancelTarget) * cancelAttack
                    : cancelTarget + (_cancel - cancelTarget) * cancelRelease;

                float targetDb = Math.Min(raise, limitDb - levelDb);
                float target = (float)Math.Pow(10.0, targetDb / 20.0);

                // Clamps fast, recovers slowly: the pumping after each shot.
                _gain = target < _gain
                    ? target + (_gain - target) * gainAttack
                    : target + (_gain - target) * gainRelease;

                _mix = worn ? Math.Min(1f, _mix + mixStep) : Math.Max(0f, _mix - mixStep);

                // The sound plays LookaheadMs late, so the gain is already down when a shot arrives.
                for (int c = 0; c < channels; c++)
                {
                    float dry = _delay[_delayAt + c];
                    _delay[_delayAt + c] = data[i + c];
                    float wet = _low[c].Process(_high[c].Process(dry)) * _gain * _cancel;
                    data[i + c] = dry + (wet - dry) * _mix;
                }

                _delayAt += channels;
                if (_delayAt >= _delay.Length)
                {
                    _delayAt = 0;
                }
            }
        }

        private static float Coefficient(float ms, int rate)
        {
            return (float)Math.Exp(-1000.0 / (ms * rate));
        }

        /// <summary>A second-order Butterworth section (RBJ cookbook).</summary>
        private struct Biquad
        {
            private float _b0, _b1, _b2, _a1, _a2, _z1, _z2;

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
                double w = 2.0 * Math.PI * Math.Min(frequency, rate * 0.45) / rate;
                double cos = Math.Cos(w);
                double alpha = Math.Sin(w) / (2.0 * 0.7071);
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

            internal float Process(float x)
            {
                float y = _b0 * x + _z1;
                _z1 = _b1 * x - _a1 * y + _z2;
                _z2 = _b2 * x - _a2 * y;
                return y;
            }
        }
    }
}
