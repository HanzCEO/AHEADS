using System;

namespace MissionGunner
{
    internal static partial class Lltb
    {
        /// <summary>Collects a single transmission before creating its Unity audio clip.</summary>
        private sealed class VoicePcmBuffer
        {
            private float[] _speech = new float[0];

            internal VoicePcmBuffer(int rate)
            {
                Rate = rate;
            }

            internal int Rate { get; private set; }
            internal int Count { get; private set; }

            internal void Append(float[] samples)
            {
                int capacity = Rate * 30;
                int count = Math.Min(samples.Length, capacity - Count);
                int end = Count + count;
                if (Count == 0 && count == samples.Length)
                {
                    _speech = samples;
                }
                else
                {
                    if (end > _speech.Length)
                    {
                        Array.Resize(ref _speech, Math.Min(capacity, Math.Max(end, _speech.Length * 2)));
                    }
                    Array.Copy(samples, 0, _speech, Count, count);
                }
                Count = end;
            }

            internal float[] Samples(bool radio)
            {
                if (!radio)
                {
                    Array.Resize(ref _speech, Count);
                    return _speech;
                }

                int lead = Rate * 8 / 100;
                int tail = Rate * 14 / 100;
                var highPass = Biquad.HighPass(Rate, 300f);
                var lowPass = Biquad.LowPass(Rate, 3000f);
                var secondLowPass = Biquad.LowPass(Rate, 3000f);
                var filtered = new float[lead + Count + tail];
                for (int i = 0; i < filtered.Length; i++)
                {
                    int speechIndex = i - lead;
                    float noise = (float)(Hiss.NextDouble() * 2.0 - 1.0);
                    float sample = speechIndex >= 0 && speechIndex < Count
                        ? _speech[speechIndex] * 3f + noise * 0.02f : noise * 0.25f;
                    filtered[i] = (float)Math.Tanh(secondLowPass.Next(lowPass.Next(highPass.Next(sample)))) * 0.8f;
                }
                return filtered;
            }
        }
    }
}
