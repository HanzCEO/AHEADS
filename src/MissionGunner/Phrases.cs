using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Several ways of saying the same thing on the radio. A set is asked for a line each time it is
    /// needed and never gives the same wording twice in a row, so a squad that calls out contacts all
    /// match long does not repeat itself word for word. A single-variant set is just a fixed line.
    ///
    /// Variants carry <see cref="string.Format"/> placeholders; <see cref="Format"/> fills them in.
    /// </summary>
    internal sealed class PhraseSet
    {
        private readonly string[] _variants;
        private int _last = -1;

        internal PhraseSet(params string[] variants)
        {
            _variants = variants;
        }

        /// <summary>A variant, not the one this set gave last.</summary>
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

            int index;
            if (_last < 0)
            {
                index = Random.Range(0, count);
            }
            else
            {
                // Draw from the other variants and step over the one used last.
                index = Random.Range(0, count - 1);
                if (index >= _last)
                {
                    index++;
                }
            }

            _last = index;
            return _variants[index];
        }

        /// <summary>A variant with its placeholders filled in.</summary>
        internal string Format(params object[] args)
        {
            return string.Format(Pick(), args);
        }
    }
}
