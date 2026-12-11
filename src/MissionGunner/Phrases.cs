using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Several ways of saying the same thing on the radio. A set is asked for a line each time it is
    /// needed and keeps its last few wordings out of the draw, so a squad that calls out contacts all
    /// match long does not repeat itself. A single-variant set is just a fixed line.
    ///
    /// Variants carry <see cref="string.Format"/> placeholders; <see cref="Format"/> fills them in.
    /// </summary>
    internal sealed class PhraseSet
    {
        /// <summary>
        /// How many of the last wordings are held back. Avoiding only the line just said is not
        /// enough: a set that alternates A, B, A, B is still one sentence to the ear. Three is long
        /// enough that a wording cannot come round again inside a single firefight, and short enough
        /// that a four-line set still has a choice every time.
        /// </summary>
        private const int Memory = 3;

        private readonly string[] _variants;
        private readonly int[] _recent = new int[Memory];
        private int _next;

        internal PhraseSet(params string[] variants)
        {
            _variants = variants;
            for (int i = 0; i < _recent.Length; i++)
            {
                _recent[i] = -1;
            }
        }

        /// <summary>A variant none of the last few draws gave.</summary>
        internal string Pick()
        {
            int count = _variants.Length;
            if (count == 0)
            {
                return "";
            }

            if (count == 1)
            {
                return _variants[0];
            }

            // A set never holds back all of itself, so there is always something to say.
            int hold = Mathf.Min(Memory, count - 1);

            int allowed = 0;
            for (int i = 0; i < count; i++)
            {
                if (!Held(i, hold))
                {
                    allowed++;
                }
            }

            int pick = Random.Range(0, allowed);
            for (int i = 0; i < count; i++)
            {
                if (Held(i, hold))
                {
                    continue;
                }

                if (pick-- == 0)
                {
                    _recent[_next] = i;
                    _next = (_next + 1) % Memory;
                    return _variants[i];
                }
            }

            // Nothing was free - only reachable if the memory was filled outside this method.
            int fallback = Random.Range(0, count);
            _recent[_next] = fallback;
            _next = (_next + 1) % Memory;
            return _variants[fallback];
        }

        /// <summary>A variant with its placeholders filled in.</summary>
        internal string Format(params object[] args)
        {
            return string.Format(Pick(), args);
        }

        private bool Held(int variant, int hold)
        {
            for (int k = 0; k < hold; k++)
            {
                if (_recent[(_next - 1 - k + Memory * 2) % Memory] == variant)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
