using System;

namespace MissionGunner
{
    internal static partial class Lltb
    {
        /// <summary>
        /// One transmission, filtered as its blocks arrive, and read by the audio thread
        /// while the rest of the line is still being synthesised. A whole line is a single
        /// voice and a single waveform, so the engine never cuts it and restarts it.
        ///
        /// A radio line carries a short lead and tail of squelch noise, and the filter
        /// state runs on across blocks. Both ends of the line are faded, so starting and
        /// stopping the voice never steps from or to silence.
        /// </summary>
        private sealed class VoicePcmBuffer
        {
            internal const int MaxSeconds = 30;

            // The main thread appends and filters, the audio thread copies out.
            private readonly object _lock = new object();
            private float[] _speech = new float[0];
            private int _speechCount;
            private float[] _filtered = new float[0];
            private int _count;
            private int _read;
            private int _starved;
            private int _fade;
            private int _fadedIn;
            private Biquad _highPass;
            private Biquad _lowPass;
            private Biquad _secondLowPass;
            private System.Random _hiss;
            private int _lead;
            private int _tail;
            private bool _finished;

            internal VoicePcmBuffer(int rate, bool radio)
            {
                Rate = rate;
                Radio = radio;
                _fade = Math.Max(1, rate / 100);
                if (!radio)
                {
                    return;
                }

                _lead = rate * 8 / 100;
                _tail = rate * 14 / 100;
                _highPass = Biquad.HighPass(rate, 300f);
                _lowPass = Biquad.LowPass(rate, 3000f);
                _secondLowPass = Biquad.LowPass(rate, 3000f);
                _hiss = new System.Random(rate * 31 + 7);
                Extend();
            }

            internal int Rate { get; private set; }

            /// <summary>Whether this is a radio line, filtered and wrapped in squelch noise.</summary>
            internal bool Radio { get; private set; }

            /// <summary>How many samples the line has produced so far.</summary>
            internal int Count
            {
                get { lock (_lock) { return _count; } }
            }

            /// <summary>
            /// How many samples the audio thread had to fill with silence because the line
            /// had not caught up. Playback of those lasts longer than the audio does.
            /// </summary>
            internal int Starved
            {
                get { lock (_lock) { return _starved; } }
            }

            internal void Append(float[] samples)
            {
                lock (_lock)
                {
                    int capacity = Rate * MaxSeconds;
                    if (!Radio)
                    {
                        int plain = Math.Min(samples.Length, capacity - _count);
                        if (plain <= 0)
                        {
                            return;
                        }

                        int plainEnd = _count + plain;
                        if (plainEnd > _filtered.Length)
                        {
                            Array.Resize(ref _filtered,
                                         Math.Min(capacity, Math.Max(plainEnd, _filtered.Length * 2)));
                        }

                        Array.Copy(samples, 0, _filtered, _count, plain);
                        _count = plainEnd;
                        FadeIn();
                        return;
                    }

                    int count = Math.Min(samples.Length, capacity - _speechCount);
                    if (count <= 0)
                    {
                        return;
                    }

                    if (_speechCount == 0 && count == samples.Length)
                    {
                        _speech = samples;
                    }
                    else
                    {
                        int end = _speechCount + count;
                        if (end > _speech.Length)
                        {
                            Array.Resize(ref _speech, Math.Min(capacity, Math.Max(end, _speech.Length * 2)));
                        }

                        Array.Copy(samples, 0, _speech, _speechCount, count);
                    }

                    _speechCount += count;
                    Extend();
                }
            }

            /// <summary>The line is complete, so the squelch tail can be produced.</summary>
            internal void Finish()
            {
                lock (_lock)
                {
                    if (_finished)
                    {
                        return;
                    }

                    _finished = true;
                    if (Radio)
                    {
                        Extend();
                    }

                    // The voice stops at the end of the line, so leave it at silence rather
                    // than at whatever sample the recording happened to end on.
                    int fade = Math.Min(_fade, _count);
                    for (int i = 0; i < fade; i++)
                    {
                        _filtered[_count - fade + i] *= 1f - (i + 1) / (float)(fade + 1);
                    }
                }
            }

            /// <summary>
            /// Fills the engine's request from where the last one stopped, so the waveform
            /// runs on unbroken across the blocks that arrived in between. Silence past the
            /// end of what has been produced so far, never a repeat of earlier audio.
            /// </summary>
            internal void Read(float[] data)
            {
                lock (_lock)
                {
                    int available = Math.Min(data.Length, _count - _read);
                    if (available > 0)
                    {
                        Array.Copy(_filtered, _read, data, 0, available);
                        _read += available;
                    }

                    int missing = data.Length - available;
                    if (missing <= 0)
                    {
                        return;
                    }

                    Array.Clear(data, available, missing);

                    // Silence after the last sample is the end of the line, not a stall.
                    if (!_finished)
                    {
                        _starved += missing;
                    }
                }
            }

            /// <summary>Ramps the start of the line up from silence, once, as it arrives.</summary>
            private void FadeIn()
            {
                int fade = Math.Min(_fade, _count);
                for (int i = _fadedIn; i < fade; i++)
                {
                    _filtered[i] *= (i + 1) / (float)(_fade + 1);
                }

                _fadedIn = fade;
            }

            private void Extend()
            {
                int target = _lead + _speechCount + (_finished ? _tail : 0);
                if (target <= _count)
                {
                    return;
                }

                if (target > _filtered.Length)
                {
                    Array.Resize(ref _filtered, Math.Max(target, _filtered.Length * 2));
                }

                for (int i = _count; i < target; i++)
                {
                    int speech = i - _lead;
                    float noise = (float)(_hiss.NextDouble() * 2.0 - 1.0);
                    float sample = speech >= 0 && speech < _speechCount
                        ? _speech[speech] * 3f + noise * 0.02f : noise * 0.25f;
                    _filtered[i] = (float)Math.Tanh(_secondLowPass.Next(_lowPass.Next(_highPass.Next(sample)))) * 0.8f;
                }

                _count = target;
                FadeIn();
            }
        }
    }
}
