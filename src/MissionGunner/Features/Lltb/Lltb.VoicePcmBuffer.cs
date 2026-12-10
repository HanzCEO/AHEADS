using System;

namespace MissionGunner
{
    internal static partial class Lltb
    {
        /// <summary>
        /// One transmission, filtered as its blocks arrive so playback can start on the
        /// first of them instead of the last. A radio line carries a short lead and tail
        /// of squelch noise, and the filter state runs on across blocks.
        /// </summary>
        private sealed class VoicePcmBuffer
        {
            private const int MaxSeconds = 30;

            private float[] _speech = new float[0];
            private int _speechCount;
            private float[] _filtered = new float[0];
            private int _count;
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

            /// <summary>How many samples are ready to play.</summary>
            internal int Count { get { return Radio ? _count : _speechCount; } }

            internal void Append(float[] samples)
            {
                int capacity = Rate * MaxSeconds;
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
                if (Radio)
                {
                    Extend();
                }
            }

            /// <summary>The line is complete, so the squelch tail can be produced.</summary>
            internal void Finish()
            {
                _finished = true;
                if (Radio)
                {
                    Extend();
                }
            }

            /// <summary>A copy of <paramref name="count"/> samples starting at <paramref name="from"/>.</summary>
            internal float[] Slice(int from, int count)
            {
                var slice = new float[count];
                if (Radio)
                {
                    Array.Copy(_filtered, from, slice, 0, count);
                }
                else
                {
                    Array.Copy(_speech, from, slice, 0, count);
                }

                return slice;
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
            }
        }
    }
}
