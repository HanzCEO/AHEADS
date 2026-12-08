using System;

namespace MissionGunner
{
    internal static partial class Lltb
    {
        /// <summary>One sample timeline for both the world voice and the filtered radio copy.</summary>
        private sealed class VoicePcmBuffer
        {
            private readonly object _gate = new object();
            private readonly Biquad _highPass;
            private readonly Biquad _lowPass;
            private readonly Biquad _secondLowPass;
            private readonly int _tail;
            private float[] _dry;
            private float[] _radio;
            private int _written;
            private int _readThrough;
            private bool _complete;

            internal VoicePcmBuffer(int rate)
            {
                Rate = rate;
                Lead = rate * 8 / 100;
                _tail = rate * 14 / 100;
                _dry = new float[rate / 2];
                _radio = new float[_dry.Length];
                _highPass = Biquad.HighPass(rate, 300f);
                _lowPass = Biquad.LowPass(rate, 3000f);
                _secondLowPass = Biquad.LowPass(rate, 3000f);
                for (; _written < Lead; _written++)
                {
                    _radio[_written] = Filter(0f, false);
                }
            }

            internal int Rate { get; private set; }
            internal int Lead { get; private set; }
            internal int Capacity { get { return Rate * 30; } }

            internal bool Ready
            {
                get { lock (_gate) { return _complete || _written - Lead >= Rate / 4; } }
            }

            internal double Duration(bool withRadio)
            {
                lock (_gate)
                {
                    int samples = _complete ? _written : Capacity;
                    return (samples - (withRadio ? 0 : Lead + _tail)) / (double)Rate;
                }
            }

            internal void Append(float[] samples)
            {
                lock (_gate)
                {
                    if (_complete) { return; }

                    // Once either reader has passed an underrun, both copies leave that gap silent.
                    // Resume with the next sample so neither copy loses syllables or drifts.
                    _written = Math.Max(_written, Math.Min(_readThrough, Capacity - _tail));
                    int count = Math.Min(samples.Length, Capacity - _tail - _written);
                    EnsureCapacity(_written + count);
                    for (int i = 0; i < count; i++, _written++)
                    {
                        _dry[_written] = samples[i];
                        _radio[_written] = Filter(samples[i], true);
                    }
                }
            }

            internal void Finish()
            {
                lock (_gate)
                {
                    if (_complete) { return; }

                    _written = Math.Max(_written, Math.Min(_readThrough, Capacity - _tail));
                    int end = _written + _tail;
                    EnsureCapacity(end);
                    for (; _written < end; _written++)
                    {
                        _radio[_written] = Filter(0f, false);
                    }

                    _complete = true;
                }
            }

            // Unity calls this from its audio thread. It reads in place without allocating.
            internal void Read(bool radio, float[] destination, ref int position)
            {
                lock (_gate)
                {
                    int available = Math.Max(0, Math.Min(destination.Length, _written - position));
                    if (available > 0)
                    {
                        Array.Copy(radio ? _radio : _dry, position, destination, 0, available);
                    }

                    Array.Clear(destination, available, destination.Length - available);
                    position += destination.Length;
                    _readThrough = Math.Max(_readThrough, position);
                }
            }

            private void EnsureCapacity(int samples)
            {
                if (samples > _dry.Length)
                {
                    int size = Math.Min(Capacity, Math.Max(samples, _dry.Length * 2));
                    Array.Resize(ref _dry, size);
                    Array.Resize(ref _radio, size);
                }
            }

            private float Filter(float voice, bool keyed)
            {
                float noise = (float)(Hiss.NextDouble() * 2.0 - 1.0);
                float x = keyed ? voice * 3f + noise * 0.02f : noise * 0.25f;
                return (float)Math.Tanh(_secondLowPass.Next(_lowPass.Next(_highPass.Next(x)))) * 0.8f;
            }
        }
    }
}
