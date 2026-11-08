using System.Globalization;
using System.Text;

namespace MissionGunner
{
    /// <summary>
    /// Capture point names the way a person says them.
    ///
    /// Ravenfield writes every point's <c>shortName</c> in capitals ("HILLTOP", "RADAR STATION"),
    /// and the voice pipeline spells an all-caps word letter by letter as an abbreviation. Every name
    /// a squadmate says or writes goes through <see cref="Of(string)"/> first, which title-cases it
    /// ("Hilltop", "Radar Station") so it is read as a word.
    ///
    /// <c>TextInfo.ToTitleCase</c> alone is not enough: it leaves an all-caps word as it is, on the
    /// assumption that it is an acronym. The name is lowered first so every word is cased. A word with
    /// no vowel in it ("HQ", "LZ") cannot be read as a word, so it is kept in capitals and spelled.
    /// </summary>
    internal static class PlaceNames
    {
        private static readonly TextInfo Casing = CultureInfo.InvariantCulture.TextInfo;

        internal static string Of(SpawnPoint point)
        {
            return point != null ? Of(point.shortName) : null;
        }

        internal static string Of(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return name;
            }

            string cased = Casing.ToTitleCase(name.Trim().ToLowerInvariant());
            var result = new StringBuilder(cased.Length);
            int start = 0;
            for (int i = 0; i <= cased.Length; i++)
            {
                if (i < cased.Length && char.IsLetter(cased[i]))
                {
                    continue;
                }

                string word = cased.Substring(start, i - start);
                result.Append(word.Length > 1 && !HasVowel(word) ? word.ToUpperInvariant() : word);
                if (i < cased.Length)
                {
                    result.Append(cased[i]);
                }

                start = i + 1;
            }

            return result.ToString();
        }

        private static bool HasVowel(string word)
        {
            for (int i = 0; i < word.Length; i++)
            {
                if ("aeiouyAEIOUY".IndexOf(word[i]) >= 0)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
