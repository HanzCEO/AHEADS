using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace MissionGunner.Voice
{
    /// <summary>
    /// English number words as num2words writes them (cardinal, ordinal, year and decimal), which
    /// is what misaki reads numbers with. Only the words matter: misaki splits the result on
    /// anything that is not a letter.
    /// </summary>
    internal static class NumberWords
    {
        private static readonly string[] Low =
        {
            "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten",
            "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen",
            "nineteen"
        };

        private static readonly string[] Tens =
        {
            "", "", "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety"
        };

        private static readonly string[] Scales =
        {
            "", "thousand", "million", "billion", "trillion", "quadrillion", "quintillion"
        };

        private static readonly Dictionary<string, string> Ords = new Dictionary<string, string>
        {
            { "one", "first" }, { "two", "second" }, { "three", "third" }, { "four", "fourth" },
            { "five", "fifth" }, { "six", "sixth" }, { "seven", "seventh" }, { "eight", "eighth" },
            { "nine", "ninth" }, { "ten", "tenth" }, { "eleven", "eleventh" }, { "twelve", "twelfth" }
        };

        internal static string Cardinal(long value)
        {
            if (value < 0)
            {
                return "minus " + Cardinal(-value);
            }

            if (value == 0)
            {
                return "zero";
            }

            var groups = new List<string>();
            int scale = 0;
            long rest = value;
            bool andBeforeLast = false;
            while (rest > 0)
            {
                int group = (int)(rest % 1000);
                rest /= 1000;
                if (group != 0)
                {
                    string words = BelowThousand(group);
                    if (scale > 0)
                    {
                        words += " " + Scales[scale];
                    }

                    groups.Insert(0, words);
                    if (scale == 0 && group < 100 && rest > 0)
                    {
                        andBeforeLast = true;
                    }
                }

                scale++;
            }

            var text = new StringBuilder();
            for (int i = 0; i < groups.Count; i++)
            {
                if (i > 0)
                {
                    text.Append(i == groups.Count - 1 && andBeforeLast ? " and " : ", ");
                }

                text.Append(groups[i]);
            }

            return text.ToString();
        }

        private static string BelowThousand(int n)
        {
            string text = "";
            if (n >= 100)
            {
                text = Low[n / 100] + " hundred";
                n %= 100;
                if (n == 0)
                {
                    return text;
                }

                text += " and ";
            }

            if (n < 20)
            {
                return text + Low[n];
            }

            return text + Tens[n / 10] + (n % 10 != 0 ? "-" + Low[n % 10] : "");
        }

        internal static string Ordinal(long value)
        {
            string cardinal = Cardinal(value);
            int space = cardinal.LastIndexOf(' ');
            string head = space >= 0 ? cardinal.Substring(0, space + 1) : "";
            string last = space >= 0 ? cardinal.Substring(space + 1) : cardinal;

            int dash = last.LastIndexOf('-');
            string lastHead = dash >= 0 ? last.Substring(0, dash + 1) : "";
            string word = dash >= 0 ? last.Substring(dash + 1) : last;

            string ordinal;
            if (!Ords.TryGetValue(word, out ordinal))
            {
                ordinal = (word.EndsWith("y", StringComparison.Ordinal) ? word.Substring(0, word.Length - 1) + "ie" : word) + "th";
            }

            return head + lastHead + ordinal;
        }

        internal static string Year(long value)
        {
            long val = Math.Abs(value);
            long high = val / 100, low = val % 100;
            string text;
            if (high == 0 || (high % 10 == 0 && low < 10) || high >= 100)
            {
                text = Cardinal(val);
            }
            else
            {
                string lowText = low == 0 ? "hundred" : low < 10 ? "oh-" + Cardinal(low) : Cardinal(low);
                text = Cardinal(high) + " " + lowText;
            }

            return value < 0 ? text + " BC" : text;
        }

        /// <summary>num2words(float(text)): the whole part, then "point" and each decimal digit.</summary>
        internal static string Decimal(string text)
        {
            double value = double.Parse(text, CultureInfo.InvariantCulture);
            string shortest = value.ToString("R", CultureInfo.InvariantCulture);
            if (shortest.IndexOf('E') >= 0)
            {
                shortest = value.ToString("0.###############", CultureInfo.InvariantCulture);
            }

            int dot = shortest.IndexOf('.');
            string whole = dot >= 0 ? shortest.Substring(0, dot) : shortest;
            string fraction = dot >= 0 ? shortest.Substring(dot + 1) : "0";

            bool negative = whole.StartsWith("-", StringComparison.Ordinal);
            var result = new StringBuilder();
            if (negative)
            {
                result.Append("minus ");
                whole = whole.Substring(1);
            }

            result.Append(Cardinal(long.Parse(whole, CultureInfo.InvariantCulture)));
            result.Append(" point");
            foreach (char c in fraction)
            {
                result.Append(' ').Append(Low[c - '0']);
            }

            return result.ToString();
        }
    }
}
