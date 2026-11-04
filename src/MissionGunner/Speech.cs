using System.Collections.Generic;
using System.Text;

namespace MissionGunner
{
    /// <summary>
    /// What a line sounds like when it is spoken, as opposed to what it says on screen.
    ///
    /// The chat box is read, so it shows a bearing as "69" and an anti-air gun as "AA". The voice
    /// exists to be understood in one pass, with no chance to look again, so it says "six niner" and
    /// "anti air" - the way the same call would be made on a net, not the way it would be typed. The
    /// two are therefore separate strings: the chat line is pushed to the box as written, and this
    /// turns it into the text the synthesiser is given.
    ///
    /// Three things are translated:
    ///
    ///   * **Figures.** A bearing, a range or any number of three digits or more is read digit by
    ///     digit, because a slip of the ear on "sixty nine" against "seventy nine" is a call pointing
    ///     at the wrong place, and there is no second chance to check it. Nine is "niner", which
    ///     cannot be confused with "five" over a bad channel. A count - "squad of 12" - is left to the
    ///     synthesiser, which says "twelve": nobody counts a fire team thirty at a time.
    ///   * **Abbreviations.** "AA" is a shape on the screen and a noise in a mouth. Anything in the
    ///     table below is replaced with how it is said; anything else in capitals is spelled out -
    ///     "APC" becomes "ay pee see" - because an abbreviation nobody defined is not worth guessing
    ///     at.
    ///   * **Nothing else.** A phrase set already carries the wording that sounds right, and this is
    ///     not the place to rewrite a sentence.
    /// </summary>
    internal static class Speech
    {
        /// <summary>
        /// How a digit is said on a net. Only nine is a special case in English: "niner" is used
        /// precisely because "five" and "nine" are the pair that a noisy channel turns into each
        /// other.
        /// </summary>
        private static readonly string[] Digits =
        {
            "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "niner"
        };

        /// <summary>
        /// The name of each letter, spelled as a word the synthesiser already knows. Writing "A P C"
        /// and hoping each capital is read as its name does not work: a lone "A" is the article and
        /// comes out as a schwa.
        /// </summary>
        private static readonly string[] LetterNames =
        {
            "ay", "bee", "see", "dee", "ee", "eff", "gee", "aitch", "eye", "jay", "kay", "ell", "em",
            "en", "oh", "pee", "cue", "arr", "ess", "tee", "you", "vee", "double you", "ex", "why", "zee"
        };

        /// <summary>
        /// Abbreviations that are said as words rather than spelled out. Anything not here is spelled
        /// out letter by letter, which is how most of them are actually said.
        /// </summary>
        private static readonly Dictionary<string, string> Words = new Dictionary<string, string>
        {
            { "AA", "anti air" },
            { "AAA", "triple ay" },
            { "AT", "anti tank" },
            { "ATGM", "anti tank guided missile" },
            { "CAS", "cass" },
            { "FOB", "fob" },
            { "SAM", "sam" },
            { "MANPADS", "man pads" },
            { "SITREP", "sit rep" },
            { "MEDEVAC", "medevac" },
            { "CASEVAC", "cas evac" },
            { "WP", "willie pete" }
        };

        /// <summary>
        /// A number after one of these is a figure to be read out digit by digit: "bearing 280",
        /// "range 150". A bearing is the call this matters most for.
        /// </summary>
        private static readonly HashSet<string> BeforeFigures = new HashSet<string>
        {
            "bearing", "bearings", "grid", "range", "callsign", "about"
        };

        /// <summary>A number before one of these is a figure too: "100 meters".</summary>
        private static readonly HashSet<string> AfterFigures = new HashSet<string>
        {
            "meters", "metres", "clicks", "klicks", "km", "degrees", "metre", "meter"
        };

        /// <summary>The spoken form of a chat line.</summary>
        internal static string Say(string chat)
        {
            if (string.IsNullOrEmpty(chat))
            {
                return chat;
            }

            var spoken = new StringBuilder(chat.Length + 24);
            string before = "";
            int i = 0;

            while (i < chat.Length)
            {
                if (!IsWordChar(chat[i]))
                {
                    spoken.Append(chat[i]);
                    i++;
                    continue;
                }

                int start = i;
                while (i < chat.Length && IsWordChar(chat[i]))
                {
                    i++;
                }

                string token = chat.Substring(start, i - start);

                // The next word, skipping punctuation and spaces, so "bearing 280," and
                // "100 meters!" are recognised the same as their bare forms.
                string after = "";
                int j = i;
                while (j < chat.Length && !IsWordChar(chat[j]))
                {
                    j++;
                }

                int end = j;
                while (end < chat.Length && IsWordChar(chat[end]))
                {
                    end++;
                }

                if (j < chat.Length)
                {
                    after = chat.Substring(j, end - j);
                }

                spoken.Append(Translate(token, before, after));
                before = token;
            }

            return spoken.ToString();
        }

        private static string Translate(string token, string before, string after)
        {
            if (IsDigits(token))
            {
                return Figures(token, before, after);
            }

            // Mixed letters and digits ("2IC", "M1A2") are left alone: the digits are read as words
            // already, and the letters are not an abbreviation to expand.
            for (int i = 0; i < token.Length; i++)
            {
                if (!IsLetter(token[i]))
                {
                    return token;
                }
            }

            if (token.Length < 2 || !IsUpper(token))
            {
                return token;
            }

            string said;
            if (Words.TryGetValue(token, out said))
            {
                return said;
            }

            // An all-capitals token of two to five letters that nothing here defines is an
            // abbreviation being spelled out - "APC" is "ay pee see". A longer run of capitals is a
            // word somebody shouted, and is left to the synthesiser.
            if (token.Length > 5)
            {
                return token;
            }

            var letters = new StringBuilder(token.Length * 5);
            for (int i = 0; i < token.Length; i++)
            {
                int index = token[i] - 'A';
                if (i > 0)
                {
                    letters.Append(' ');
                }

                letters.Append(index >= 0 && index < LetterNames.Length ? LetterNames[index] : token[i].ToString());
            }

            return letters.ToString();
        }

        /// <summary>
        /// A number: digit by digit when it is a figure, left as it is when it is a count. A number
        /// with three or more digits is always a figure - a count that large is not a call anybody
        /// makes on a fire team net, and a range of "100" is.
        /// </summary>
        private static string Figures(string token, string before, string after)
        {
            bool figure = token.Length >= 3 ||
                          BeforeFigures.Contains(Lower(before)) ||
                          AfterFigures.Contains(Lower(after));

            if (!figure)
            {
                return token;
            }

            var said = new StringBuilder(token.Length * 6);
            for (int i = 0; i < token.Length; i++)
            {
                if (i > 0)
                {
                    said.Append(' ');
                }

                said.Append(Digits[token[i] - '0']);
            }

            return said.ToString();
        }

        private static bool IsWordChar(char c)
        {
            return IsLetter(c) || (c >= '0' && c <= '9');
        }

        private static bool IsLetter(char c)
        {
            return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
        }

        private static bool IsDigits(string token)
        {
            for (int i = 0; i < token.Length; i++)
            {
                if (token[i] < '0' || token[i] > '9')
                {
                    return false;
                }
            }

            return token.Length > 0;
        }

        private static bool IsUpper(string token)
        {
            for (int i = 0; i < token.Length; i++)
            {
                if (token[i] < 'A' || token[i] > 'Z')
                {
                    return false;
                }
            }

            return true;
        }

        private static string Lower(string word)
        {
            if (string.IsNullOrEmpty(word))
            {
                return "";
            }

            var lower = new StringBuilder(word.Length);
            for (int i = 0; i < word.Length; i++)
            {
                char c = word[i];
                lower.Append(c >= 'A' && c <= 'Z' ? (char)(c + 32) : c);
            }

            return lower.ToString();
        }
    }
}
