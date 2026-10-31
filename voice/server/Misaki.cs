using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace MissionGunner.Voice
{
    /// <summary>One word or mark on its way through the G2P, as misaki's MToken.</summary>
    internal sealed class MToken
    {
        public string Text;
        public string Tag;
        public string Whitespace = "";
        public string Phonemes;
        public bool IsHead = true;
        public string Alias;
        public double? Stress;
        public string Currency;
        public string NumFlags = "";
        public bool Prespace;
        public int? Rating;

        public MToken Copy()
        {
            return (MToken)MemberwiseClone();
        }
    }

    internal sealed class TokenContext
    {
        public bool? FutureVowel;
        public bool FutureTo;
    }

    internal struct Reading
    {
        public readonly string Phonemes;
        public readonly int? Rating;

        public Reading(string phonemes, int? rating)
        {
            Phonemes = phonemes;
            Rating = rating;
        }

        public static readonly Reading None = new Reading(null, null);
    }

    /// <summary>
    /// misaki's English lexicon (misaki/en.py, Lexicon): gold and silver dictionaries, stress
    /// rules, -s/-ed/-ing stemming, special cases and numbers.
    /// </summary>
    internal sealed class Lexicon
    {
        internal const char Primary = 'ˈ';
        internal const char Secondary = 'ˌ';
        internal const string Stresses = "ˌˈ";

        internal static readonly HashSet<char> Vowels = new HashSet<char>("AIOQWYaiuæɑɒɔəɛɜɪʊʌᵻ");
        internal static readonly HashSet<char> Consonants = new HashSet<char>("bdfhjklmnpstvwzðŋɡɹɾʃʒʤʧθ");
        private static readonly HashSet<char> Diphthongs = new HashSet<char>("AIOQWYʤʧ");
        private static readonly HashSet<char> UsTaus = new HashSet<char>("AIOWYiuæɑəɛɪɹʊʌ");

        private static readonly Dictionary<string, string[]> Currencies = new Dictionary<string, string[]>
        {
            { "$", new[] { "dollar", "cent" } },
            { "£", new[] { "pound", "pence" } },
            { "€", new[] { "euro", "cent" } }
        };

        private static readonly HashSet<string> Ordinals = new HashSet<string> { "st", "nd", "rd", "th" };
        private static readonly Dictionary<string, string> AddSymbols = new Dictionary<string, string> { { ".", "dot" }, { "/", "slash" } };
        private static readonly Dictionary<string, string> Symbols = new Dictionary<string, string>
        {
            { "%", "percent" }, { "&", "and" }, { "+", "plus" }, { "@", "at" }
        };

        private static readonly Regex StemIngDouble = new Regex("([bcdgklmnprstvxz])\\1ing$|cking$", RegexOptions.CultureInvariant);
        private static readonly Regex NumberSuffix = new Regex("[a-z']+$", RegexOptions.CultureInvariant);
        private static readonly Regex NonLetters = new Regex("[^a-z]+", RegexOptions.CultureInvariant);
        private static readonly Regex Digits = new Regex("^[0-9]+$", RegexOptions.CultureInvariant);
        private static readonly Regex Versus = new Regex("^(?i)vs\\.?$", RegexOptions.CultureInvariant);

        private readonly bool _british;
        private readonly Dictionary<string, object> _golds;
        private readonly Dictionary<string, object> _silvers;

        internal Lexicon(string models, bool british)
        {
            _british = british;
            string accent = british ? "gb" : "us";
            _golds = Load(Path.Combine(models, "lexicon_" + accent + "_gold.tsv"));
            _silvers = Load(Path.Combine(models, "lexicon_" + accent + "_silver.tsv"));
        }

        internal bool British
        {
            get { return _british; }
        }

        /// <summary>Lines of "word&lt;TAB&gt;phonemes" or "word&lt;TAB&gt;{TAG=phonemes|...}".</summary>
        private static Dictionary<string, object> Load(string path)
        {
            var entries = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (string line in File.ReadLines(path, Encoding.UTF8))
            {
                int tab = line.IndexOf('\t');
                if (tab <= 0)
                {
                    continue;
                }

                string word = line.Substring(0, tab);
                string value = line.Substring(tab + 1);
                if (value.StartsWith("{", StringComparison.Ordinal) && value.EndsWith("}", StringComparison.Ordinal))
                {
                    var byTag = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (string pair in value.Substring(1, value.Length - 2).Split('|'))
                    {
                        int eq = pair.IndexOf('=');
                        string ps = pair.Substring(eq + 1);
                        byTag[pair.Substring(0, eq)] = ps.Length == 0 ? null : ps;
                    }

                    entries[word] = byTag;
                }
                else
                {
                    entries[word] = value;
                }
            }

            return entries;
        }

        // Python string helpers, with Python's meaning.

        internal static bool IsAlpha(string s)
        {
            if (string.IsNullOrEmpty(s))
            {
                return false;
            }

            foreach (char c in s)
            {
                if (!char.IsLetter(c))
                {
                    return false;
                }
            }

            return true;
        }

        internal static string Lower(string s)
        {
            return s.ToLowerInvariant();
        }

        internal static string Upper(string s)
        {
            return s.ToUpperInvariant();
        }

        private static bool LexiconOrds(string s)
        {
            foreach (char c in s)
            {
                if (!(c == '\'' || c == '-' || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')))
                {
                    return false;
                }
            }

            return true;
        }

        internal static bool IsDigit(string s)
        {
            return s != null && Digits.IsMatch(s);
        }

        internal static int StressWeight(string ps)
        {
            if (string.IsNullOrEmpty(ps))
            {
                return 0;
            }

            int weight = 0;
            foreach (char c in ps)
            {
                weight += Diphthongs.Contains(c) ? 2 : 1;
            }

            return weight;
        }

        private static bool HasVowel(string ps)
        {
            foreach (char c in ps)
            {
                if (Vowels.Contains(c))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool HasStress(string ps)
        {
            return ps.IndexOf(Primary) >= 0 || ps.IndexOf(Secondary) >= 0;
        }

        /// <summary>Moves each stress mark to just before the next vowel.</summary>
        private static string Restress(string ps)
        {
            var items = new List<KeyValuePair<double, char>>();
            for (int i = 0; i < ps.Length; i++)
            {
                double position = i;
                if (Stresses.IndexOf(ps[i]) >= 0)
                {
                    for (int j = i; j < ps.Length; j++)
                    {
                        if (Vowels.Contains(ps[j]))
                        {
                            position = j - 0.5;
                            break;
                        }
                    }
                }

                items.Add(new KeyValuePair<double, char>(position, ps[i]));
            }

            return new string(items.OrderBy(p => p.Key).ThenBy(p => p.Value).Select(p => p.Value).ToArray());
        }

        internal static string ApplyStress(string ps, double? stress)
        {
            if (stress == null || ps == null)
            {
                return ps;
            }

            double s = stress.Value;
            if (s < -1)
            {
                return ps.Replace(Primary.ToString(), "").Replace(Secondary.ToString(), "");
            }

            if (s == -1 || ((s == 0 || s == -0.5) && ps.IndexOf(Primary) >= 0))
            {
                return ps.Replace(Secondary.ToString(), "").Replace(Primary, Secondary);
            }

            if ((s == 0 || s == 0.5 || s == 1) && !HasStress(ps))
            {
                return HasVowel(ps) ? Restress(Secondary + ps) : ps;
            }

            if (s >= 1 && ps.IndexOf(Primary) < 0 && ps.IndexOf(Secondary) >= 0)
            {
                return ps.Replace(Secondary, Primary);
            }

            if (s > 1 && !HasStress(ps))
            {
                return HasVowel(ps) ? Restress(Primary + ps) : ps;
            }

            return ps;
        }

        /// <summary>Whether the gold lexicon has this word as written.</summary>
        internal bool IsGoldWord(string word)
        {
            return _golds.ContainsKey(word);
        }

        private string GoldString(string word)
        {
            object value;
            if (!_golds.TryGetValue(word, out value))
            {
                return null;
            }

            var byTag = value as Dictionary<string, string>;
            return byTag != null ? byTag["DEFAULT"] : (string)value;
        }

        private Reading GetNnp(string word)
        {
            var ps = new StringBuilder();
            foreach (char c in word)
            {
                if (!char.IsLetter(c))
                {
                    continue;
                }

                string letter = GoldString(Upper(c.ToString()));
                if (letter == null)
                {
                    return Reading.None;
                }

                ps.Append(letter);
            }

            string stressed = ApplyStress(ps.ToString(), 0);
            int last = stressed.LastIndexOf(Secondary);
            if (last >= 0)
            {
                stressed = stressed.Substring(0, last) + Primary + stressed.Substring(last + 1);
            }

            return new Reading(stressed, 3);
        }

        private static string ParentTag(string tag)
        {
            if (tag == null)
            {
                return null;
            }

            if (tag.StartsWith("VB", StringComparison.Ordinal))
            {
                return "VERB";
            }

            if (tag.StartsWith("NN", StringComparison.Ordinal))
            {
                return "NOUN";
            }

            if (tag.StartsWith("ADV", StringComparison.Ordinal) || tag.StartsWith("RB", StringComparison.Ordinal))
            {
                return "ADV";
            }

            if (tag.StartsWith("ADJ", StringComparison.Ordinal) || tag.StartsWith("JJ", StringComparison.Ordinal))
            {
                return "ADJ";
            }

            return tag;
        }

        private Reading GetSpecialCase(string word, string tag, double? stress, TokenContext ctx)
        {
            tag = tag ?? "";
            if (tag == "ADD" && AddSymbols.ContainsKey(word))
            {
                return Lookup(AddSymbols[word], null, -0.5, ctx);
            }

            if (Symbols.ContainsKey(word))
            {
                return Lookup(Symbols[word], null, null, ctx);
            }

            string trimmed = word.Trim('.');
            if (trimmed.IndexOf('.') >= 0 && IsAlpha(word.Replace(".", "")) &&
                word.Split('.').Max(p => p.Length) < 3)
            {
                return GetNnp(word);
            }

            switch (word)
            {
                case "a":
                case "A":
                    return new Reading(tag == "DT" ? "ɐ" : "ˈA", 4);
                case "am":
                case "Am":
                case "AM":
                    if (tag.StartsWith("NN", StringComparison.Ordinal))
                    {
                        return GetNnp(word);
                    }

                    if (ctx.FutureVowel == null || word != "am" || (stress != null && stress.Value != 0 && stress.Value > 0))
                    {
                        return new Reading(GoldString("am"), 4);
                    }

                    return new Reading("ɐm", 4);
                case "an":
                case "An":
                case "AN":
                    if (word == "AN" && tag.StartsWith("NN", StringComparison.Ordinal))
                    {
                        return GetNnp(word);
                    }

                    return new Reading("ɐn", 4);
            }

            if (word == "I" && tag == "PRP")
            {
                return new Reading(Secondary + "I", 4);
            }

            if ((word == "by" || word == "By" || word == "BY") && ParentTag(tag) == "ADV")
            {
                return new Reading("bˈI", 4);
            }

            if (word == "to" || word == "To" || (word == "TO" && (tag == "TO" || tag == "IN")))
            {
                if (ctx.FutureVowel == null)
                {
                    return new Reading(GoldString("to"), 4);
                }

                return new Reading(ctx.FutureVowel.Value ? "tʊ" : "tə", 4);
            }

            if (word == "in" || word == "In" || (word == "IN" && tag != "NNP"))
            {
                string mark = ctx.FutureVowel == null || tag != "IN" ? Primary.ToString() : "";
                return new Reading(mark + "ɪn", 4);
            }

            if (word == "the" || word == "The" || (word == "THE" && tag == "DT"))
            {
                return new Reading(ctx.FutureVowel == true ? "ði" : "ðə", 4);
            }

            if (tag == "IN" && Versus.IsMatch(word))
            {
                return Lookup("versus", null, null, ctx);
            }

            if (word == "used" || word == "Used" || word == "USED")
            {
                var used = (Dictionary<string, string>)_golds["used"];
                if ((tag == "VBD" || tag == "JJ") && ctx.FutureTo)
                {
                    return new Reading(used["VBD"], 4);
                }

                return new Reading(used["DEFAULT"], 4);
            }

            return Reading.None;
        }

        private bool IsKnown(string word, string tag)
        {
            if (_golds.ContainsKey(word) || Symbols.ContainsKey(word) || _silvers.ContainsKey(word))
            {
                return true;
            }

            if (!IsAlpha(word) || !LexiconOrds(word))
            {
                return false;
            }

            if (word.Length == 1)
            {
                return true;
            }

            if (word == Upper(word) && _golds.ContainsKey(Lower(word)))
            {
                return true;
            }

            string tail = word.Substring(1);
            return tail == Upper(tail);
        }

        private Reading Lookup(string word, string tag, double? stress, TokenContext ctx)
        {
            bool isNnp = false;
            if (word == Upper(word) && !_golds.ContainsKey(word))
            {
                word = Lower(word);
                isNnp = tag == "NNP";
            }

            object value;
            int rating = 4;
            if (!_golds.TryGetValue(word, out value))
            {
                value = null;
            }

            if (value == null && !isNnp)
            {
                rating = 3;
                if (!_silvers.TryGetValue(word, out value))
                {
                    value = null;
                }
            }

            string ps;
            var byTag = value as Dictionary<string, string>;
            if (byTag != null)
            {
                if (ctx != null && ctx.FutureVowel == null && byTag.ContainsKey("None"))
                {
                    tag = "None";
                }
                else if (tag == null || !byTag.ContainsKey(tag))
                {
                    tag = ParentTag(tag);
                }

                if (tag == null || !byTag.TryGetValue(tag, out ps))
                {
                    ps = byTag["DEFAULT"];
                }
            }
            else
            {
                ps = (string)value;
            }

            if (ps == null || (isNnp && ps.IndexOf(Primary) < 0))
            {
                var nnp = GetNnp(word);
                if (nnp.Phonemes != null)
                {
                    return nnp;
                }
            }

            return new Reading(ApplyStress(ps, stress), rating);
        }

        internal string S(string stem)
        {
            if (string.IsNullOrEmpty(stem))
            {
                return null;
            }

            char last = stem[stem.Length - 1];
            if ("ptkfθ".IndexOf(last) >= 0)
            {
                return stem + "s";
            }

            if ("szʃʒʧʤ".IndexOf(last) >= 0)
            {
                return stem + (_british ? "ɪ" : "ᵻ") + "z";
            }

            return stem + "z";
        }

        private Reading StemS(string word, string tag, double? stress, TokenContext ctx)
        {
            if (word.Length < 3 || !word.EndsWith("s", StringComparison.Ordinal))
            {
                return Reading.None;
            }

            string stem;
            if (!word.EndsWith("ss", StringComparison.Ordinal) && IsKnown(word.Substring(0, word.Length - 1), tag))
            {
                stem = word.Substring(0, word.Length - 1);
            }
            else if ((word.EndsWith("'s", StringComparison.Ordinal) ||
                      (word.Length > 4 && word.EndsWith("es", StringComparison.Ordinal) && !word.EndsWith("ies", StringComparison.Ordinal))) &&
                     IsKnown(word.Substring(0, word.Length - 2), tag))
            {
                stem = word.Substring(0, word.Length - 2);
            }
            else if (word.Length > 4 && word.EndsWith("ies", StringComparison.Ordinal) &&
                     IsKnown(word.Substring(0, word.Length - 3) + "y", tag))
            {
                stem = word.Substring(0, word.Length - 3) + "y";
            }
            else
            {
                return Reading.None;
            }

            var reading = Lookup(stem, tag, stress, ctx);
            return new Reading(S(reading.Phonemes), reading.Rating);
        }

        internal string Ed(string stem)
        {
            if (string.IsNullOrEmpty(stem))
            {
                return null;
            }

            char last = stem[stem.Length - 1];
            if ("pkfθʃsʧ".IndexOf(last) >= 0)
            {
                return stem + "t";
            }

            if (last == 'd')
            {
                return stem + (_british ? "ɪ" : "ᵻ") + "d";
            }

            if (last != 't')
            {
                return stem + "d";
            }

            if (_british || stem.Length < 2)
            {
                return stem + "ɪd";
            }

            if (UsTaus.Contains(stem[stem.Length - 2]))
            {
                return stem.Substring(0, stem.Length - 1) + "ɾᵻd";
            }

            return stem + "ᵻd";
        }

        private Reading StemEd(string word, string tag, double? stress, TokenContext ctx)
        {
            if (word.Length < 4 || !word.EndsWith("d", StringComparison.Ordinal))
            {
                return Reading.None;
            }

            string stem;
            if (!word.EndsWith("dd", StringComparison.Ordinal) && IsKnown(word.Substring(0, word.Length - 1), tag))
            {
                stem = word.Substring(0, word.Length - 1);
            }
            else if (word.Length > 4 && word.EndsWith("ed", StringComparison.Ordinal) && !word.EndsWith("eed", StringComparison.Ordinal) &&
                     IsKnown(word.Substring(0, word.Length - 2), tag))
            {
                stem = word.Substring(0, word.Length - 2);
            }
            else
            {
                return Reading.None;
            }

            var reading = Lookup(stem, tag, stress, ctx);
            return new Reading(Ed(reading.Phonemes), reading.Rating);
        }

        internal string Ing(string stem)
        {
            if (string.IsNullOrEmpty(stem))
            {
                return null;
            }

            char last = stem[stem.Length - 1];
            if (_british)
            {
                if (last == 'ə' || last == 'ː')
                {
                    return null;
                }
            }
            else if (stem.Length > 1 && last == 't' && UsTaus.Contains(stem[stem.Length - 2]))
            {
                return stem.Substring(0, stem.Length - 1) + "ɾɪŋ";
            }

            return stem + "ɪŋ";
        }

        private Reading StemIng(string word, string tag, double? stress, TokenContext ctx)
        {
            if (word.Length < 5 || !word.EndsWith("ing", StringComparison.Ordinal))
            {
                return Reading.None;
            }

            string stem;
            string bare = word.Substring(0, word.Length - 3);
            if (word.Length > 5 && IsKnown(bare, tag))
            {
                stem = bare;
            }
            else if (IsKnown(bare + "e", tag))
            {
                stem = bare + "e";
            }
            else if (word.Length > 5 && StemIngDouble.IsMatch(word) && IsKnown(word.Substring(0, word.Length - 4), tag))
            {
                stem = word.Substring(0, word.Length - 4);
            }
            else
            {
                return Reading.None;
            }

            var reading = Lookup(stem, tag, stress, ctx);
            return new Reading(Ing(reading.Phonemes), reading.Rating);
        }

        private Reading GetWord(string word, string tag, double? stress, TokenContext ctx)
        {
            var special = GetSpecialCase(word, tag, stress, ctx);
            if (special.Phonemes != null)
            {
                return special;
            }

            string wl = Lower(word);
            if (word.Length > 1 && IsAlpha(word.Replace("'", "")) && word != wl &&
                (tag != "NNP" || word.Length > 7) &&
                !_golds.ContainsKey(word) && !_silvers.ContainsKey(word) &&
                (word == Upper(word) || word.Substring(1) == Lower(word.Substring(1))) &&
                (_golds.ContainsKey(wl) || _silvers.ContainsKey(wl) ||
                 !string.IsNullOrEmpty(StemS(wl, tag, stress, ctx).Phonemes) ||
                 !string.IsNullOrEmpty(StemEd(wl, tag, stress, ctx).Phonemes) ||
                 !string.IsNullOrEmpty(StemIng(wl, tag, stress, ctx).Phonemes)))
            {
                word = wl;
            }

            if (IsKnown(word, tag))
            {
                return Lookup(word, tag, stress, ctx);
            }

            if (word.EndsWith("s'", StringComparison.Ordinal) && IsKnown(word.Substring(0, word.Length - 2) + "'s", tag))
            {
                return Lookup(word.Substring(0, word.Length - 2) + "'s", tag, stress, ctx);
            }

            if (word.EndsWith("'", StringComparison.Ordinal) && IsKnown(word.Substring(0, word.Length - 1), tag))
            {
                return Lookup(word.Substring(0, word.Length - 1), tag, stress, ctx);
            }

            var s = StemS(word, tag, stress, ctx);
            if (s.Phonemes != null)
            {
                return s;
            }

            var ed = StemEd(word, tag, stress, ctx);
            if (ed.Phonemes != null)
            {
                return ed;
            }

            var ing = StemIng(word, tag, stress ?? 0.5, ctx);
            if (ing.Phonemes != null)
            {
                return ing;
            }

            return Reading.None;
        }

        private static bool IsCurrency(string word)
        {
            if (word.IndexOf('.') < 0)
            {
                return true;
            }

            if (word.Count(c => c == '.') > 1)
            {
                return false;
            }

            return word.Split('.')[1].Length < 3;
        }

        private Reading GetNumber(string word, string currency, bool isHead, string numFlags)
        {
            var suffixMatch = NumberSuffix.Match(word);
            string suffix = suffixMatch.Success ? suffixMatch.Value : null;
            if (suffix != null)
            {
                word = word.Substring(0, word.Length - suffix.Length);
            }

            var result = new List<Reading>();
            if (word.StartsWith("-", StringComparison.Ordinal))
            {
                result.Add(Lookup("minus", null, null, null));
                word = word.Substring(1);
            }

            Action<string, bool, bool> extendNum = (num, first, escape) =>
            {
                string text = escape ? num : NumberWords.Cardinal(long.Parse(num, CultureInfo.InvariantCulture));
                string[] splits = NonLetters.Split(text).Where(w => w.Length > 0).ToArray();
                for (int i = 0; i < splits.Length; i++)
                {
                    string w = splits[i];
                    if (w != "and" || numFlags.IndexOf('&') >= 0)
                    {
                        if (first && i == 0 && splits.Length > 1 && w == "one" && numFlags.IndexOf('a') >= 0)
                        {
                            result.Add(new Reading("ə", 4));
                        }
                        else
                        {
                            result.Add(Lookup(w, null, w == "point" ? -2 : (double?)null, null));
                        }
                    }
                    else if (w == "and" && numFlags.IndexOf('n') >= 0 && result.Count > 0)
                    {
                        var last = result[result.Count - 1];
                        result[result.Count - 1] = new Reading(last.Phonemes + "ən", last.Rating);
                    }
                }
            };

            if (IsDigit(word) && suffix != null && Ordinals.Contains(suffix))
            {
                extendNum(NumberWords.Ordinal(long.Parse(word, CultureInfo.InvariantCulture)), true, true);
            }
            else if (result.Count == 0 && word.Length == 4 && (currency == null || !Currencies.ContainsKey(currency)) && IsDigit(word))
            {
                extendNum(NumberWords.Year(long.Parse(word, CultureInfo.InvariantCulture)), true, true);
            }
            else if (!isHead && word.IndexOf('.') < 0)
            {
                string num = word.Replace(",", "");
                if (num[0] == '0' || num.Length > 3)
                {
                    foreach (char n in num)
                    {
                        extendNum(n.ToString(), false, false);
                    }
                }
                else if (num.Length == 3 && !num.EndsWith("00", StringComparison.Ordinal))
                {
                    extendNum(num[0].ToString(), true, false);
                    if (num[1] == '0')
                    {
                        result.Add(Lookup("O", null, -2, null));
                        extendNum(num[2].ToString(), false, false);
                    }
                    else
                    {
                        extendNum(num.Substring(1), false, false);
                    }
                }
                else
                {
                    extendNum(num, true, false);
                }
            }
            else if (word.Count(c => c == '.') > 1 || !isHead)
            {
                bool first = true;
                foreach (string num in word.Replace(",", "").Split('.'))
                {
                    if (num.Length == 0)
                    {
                    }
                    else if (num[0] == '0' || (num.Length != 2 && num.Substring(1).Any(n => n != '0')))
                    {
                        foreach (char n in num)
                        {
                            extendNum(n.ToString(), false, false);
                        }
                    }
                    else
                    {
                        extendNum(num, first, false);
                    }

                    first = false;
                }
            }
            else if (currency != null && Currencies.ContainsKey(currency) && IsCurrency(word))
            {
                string[] parts = word.Replace(",", "").Split('.');
                string[] units = Currencies[currency];
                var pairs = new List<KeyValuePair<long, string>>();
                for (int i = 0; i < Math.Min(parts.Length, units.Length); i++)
                {
                    pairs.Add(new KeyValuePair<long, string>(parts[i].Length > 0 ? long.Parse(parts[i], CultureInfo.InvariantCulture) : 0, units[i]));
                }

                if (pairs.Count > 1)
                {
                    if (pairs[1].Key == 0)
                    {
                        pairs.RemoveAt(1);
                    }
                    else if (pairs[0].Key == 0)
                    {
                        pairs.RemoveAt(0);
                    }
                }

                for (int i = 0; i < pairs.Count; i++)
                {
                    if (i > 0)
                    {
                        result.Add(Lookup("and", null, null, null));
                    }

                    extendNum(pairs[i].Key.ToString(CultureInfo.InvariantCulture), i == 0, false);
                    string unit = pairs[i].Value;
                    result.Add(Math.Abs(pairs[i].Key) != 1 && unit != "pence"
                        ? StemS(unit + "s", null, null, null)
                        : Lookup(unit, null, null, null));
                }
            }
            else
            {
                string text;
                if (IsDigit(word))
                {
                    text = NumberWords.Cardinal(long.Parse(word, CultureInfo.InvariantCulture));
                }
                else if (word.IndexOf('.') < 0)
                {
                    long n = long.Parse(word.Replace(",", ""), CultureInfo.InvariantCulture);
                    text = suffix != null && Ordinals.Contains(suffix) ? NumberWords.Ordinal(n) : NumberWords.Cardinal(n);
                }
                else
                {
                    word = word.Replace(",", "");
                    text = word[0] == '.'
                        ? "point " + string.Join(" ", word.Substring(1).Select(n => NumberWords.Cardinal(n - '0')))
                        : NumberWords.Decimal(word);
                }

                extendNum(text, true, true);
            }

            if (result.Count == 0 || result.Any(r => r.Phonemes == null))
            {
                return Reading.None;
            }

            string ps = string.Join(" ", result.Select(r => r.Phonemes));
            int rating = result.Min(r => r.Rating ?? 0);
            if (suffix == "s" || suffix == "'s")
            {
                return new Reading(S(ps), rating);
            }

            if (suffix == "ed" || suffix == "'d")
            {
                return new Reading(Ed(ps), rating);
            }

            if (suffix == "ing")
            {
                return new Reading(Ing(ps), rating);
            }

            return new Reading(ps, rating);
        }

        private string AppendCurrency(string ps, string currency)
        {
            if (string.IsNullOrEmpty(currency))
            {
                return ps;
            }

            string[] units;
            if (!Currencies.TryGetValue(currency, out units))
            {
                return ps;
            }

            string unit = StemS(units[0] + "s", null, null, null).Phonemes;
            return unit != null ? ps + " " + unit : ps;
        }

        private static string NumericIfNeeded(string word)
        {
            var result = new StringBuilder(word.Length);
            foreach (char c in word)
            {
                if (char.IsDigit(c) && (c < '0' || c > '9'))
                {
                    double n = char.GetNumericValue(c);
                    result.Append(n == Math.Floor(n) && n >= 0 ? ((int)n).ToString(CultureInfo.InvariantCulture) : c.ToString());
                }
                else
                {
                    result.Append(c);
                }
            }

            return result.ToString();
        }

        private static bool IsNumber(string word, bool isHead)
        {
            if (!word.Any(c => c >= '0' && c <= '9'))
            {
                return false;
            }

            foreach (string s in new[] { "ing", "'d", "ed", "'s", "st", "nd", "rd", "th", "s" })
            {
                if (word.EndsWith(s, StringComparison.Ordinal))
                {
                    word = word.Substring(0, word.Length - s.Length);
                    break;
                }
            }

            for (int i = 0; i < word.Length; i++)
            {
                char c = word[i];
                if (!((c >= '0' && c <= '9') || c == ',' || c == '.' || (isHead && i == 0 && c == '-')))
                {
                    return false;
                }
            }

            return true;
        }

        internal Reading Read(MToken tk, TokenContext ctx)
        {
            string word = (tk.Alias ?? tk.Text).Replace('‘', '\'').Replace('’', '\'');
            word = NumericIfNeeded(word.Normalize(NormalizationForm.FormKC));
            double? stress = word == Lower(word) ? (double?)null : (word == Upper(word) ? 2 : 0.5);

            var reading = GetWord(word, tk.Tag, stress, ctx);
            if (reading.Phonemes != null)
            {
                return new Reading(ApplyStress(AppendCurrency(reading.Phonemes, tk.Currency), tk.Stress), reading.Rating);
            }

            if (IsNumber(word, tk.IsHead))
            {
                var number = GetNumber(word, tk.Currency, tk.IsHead, tk.NumFlags);
                return new Reading(ApplyStress(number.Phonemes, tk.Stress), number.Rating);
            }

            return Reading.None;
        }
    }

    /// <summary>
    /// misaki's English G2P (misaki/en.py, G2P) as Kokoro's pipeline uses it. spaCy's tokenizer and
    /// part-of-speech tagger are replaced by <see cref="Tokenize"/>, which splits off punctuation
    /// and tags the handful of words misaki reads differently by part of speech.
    /// </summary>
    internal sealed class EnglishG2P
    {
        private const string SubtokenJunks = "',-._‘’/";
        private const string Puncts = ";:,.!?—…\"“”";
        private const string NonQuotePuncts = ";:,.!?—…";

        private static readonly HashSet<string> PunctTags = new HashSet<string> { ".", ",", "-LRB-", "-RRB-", "``", "\"\"", "''", ":", "$", "#", "NFP" };
        private static readonly Dictionary<string, string> PunctTagPhonemes = new Dictionary<string, string>
        {
            { "-LRB-", "(" }, { "-RRB-", ")" }, { "``", "“" }, { "\"\"", "”" }, { "''", "”" }
        };

        private static readonly Regex Subtoken = new Regex(
            "^['‘’]+|\\p{Lu}(?=\\p{Lu}\\p{Ll})|(?:^-)?(?:\\d?[,.]?\\d)+|[-_]+|['‘’]{2,}|\\p{L}*?(?:['‘’]\\p{L})*?\\p{Ll}(?=\\p{Lu})|\\p{L}+(?:['‘’]\\p{L})*|[^-_\\p{L}'‘’\\d]|['‘’]+$",
            RegexOptions.CultureInvariant);

        private static readonly Regex Chunk = new Regex("(\\S+)(\\s*)", RegexOptions.CultureInvariant);

        private readonly Lexicon _lexicon;
        private readonly Func<MToken, Reading> _fallback;
        private readonly string _unk;

        internal EnglishG2P(Lexicon lexicon, Func<MToken, Reading> fallback, string unk)
        {
            _lexicon = lexicon;
            _fallback = fallback;
            _unk = unk;
        }

        /// <summary>The phoneme string Kokoro reads, as its KPipeline builds it for English.</summary>
        internal string Phonemize(string text)
        {
            var tokens = Call(text);
            var result = new StringBuilder();
            foreach (var tk in tokens)
            {
                result.Append(tk.Phonemes ?? _unk).Append(tk.Whitespace.Length > 0 ? " " : "");
            }

            return result.ToString().Trim();
        }

        // ---- spaCy stand-in ----

        private static string PunctTag(string text)
        {
            switch (text[0])
            {
                case '.':
                case '!':
                case '?':
                    return ".";
                case ',':
                    return ",";
                case '-':
                    // spaCy tags a lone hyphen HYPH, which misaki leaves unread.
                    return text == "-" ? "HYPH" : ":";
                case ':':
                case ';':
                case '–':
                case '—':
                case '…':
                    return ":";
                case '(':
                case '[':
                case '{':
                    return "-LRB-";
                case ')':
                case ']':
                case '}':
                    return "-RRB-";
                case '"':
                case '“':
                    return "``";
                case '”':
                    return "''";
                case '$':
                case '£':
                case '€':
                    return "$";
            }

            return "NFP";
        }

        private static bool IsPrefix(char c)
        {
            return "\"“([{$£€".IndexOf(c) >= 0;
        }

        private static bool IsSuffix(char c)
        {
            return ".,!?;:…\"”)]}".IndexOf(c) >= 0;
        }

        private static readonly HashSet<string> Prepositions = new HashSet<string>
        {
            "on", "for", "at", "to", "in", "with", "until", "till", "while", "near", "over", "here", "there"
        };

        private static bool IsSingleCapital(MToken tk)
        {
            return tk.Text.Length == 1 && char.IsUpper(tk.Text[0]);
        }

        private static bool IsSpelledLetter(List<MToken> tokens, int i)
        {
            return IsSingleCapital(tokens[i]) &&
                   ((i > 0 && IsSingleCapital(tokens[i - 1])) || (i + 1 < tokens.Count && IsSingleCapital(tokens[i + 1])));
        }

        private static bool IsWordToken(MToken tk)
        {
            return tk.Tag != null && !PunctTags.Contains(tk.Tag) && tk.Tag != "NFP";
        }

        internal List<MToken> Tokenize(string text)
        {
            var tokens = new List<MToken>();
            foreach (Match m in Chunk.Matches(text.TrimStart()))
            {
                string chunk = m.Groups[1].Value;
                string space = m.Groups[2].Value.Length > 0 ? " " : "";
                var head = new List<MToken>();
                var tail = new List<MToken>();

                int start = 0, end = chunk.Length;
                while (start < end - 1 && IsPrefix(chunk[start]))
                {
                    head.Add(new MToken { Text = chunk[start].ToString(), Tag = PunctTag(chunk[start].ToString()) });
                    start++;
                }

                while (end - 1 > start && IsSuffix(chunk[end - 1]))
                {
                    // A run of dots is one token ("...").
                    int from = end - 1;
                    while (chunk[end - 1] == '.' && from - 1 > start && chunk[from - 1] == '.')
                    {
                        from--;
                    }

                    string mark = chunk.Substring(from, end - from);
                    tail.Insert(0, new MToken { Text = mark, Tag = PunctTag(mark) });
                    end = from;
                }

                string middle = chunk.Substring(start, end - start);
                bool allPunct = middle.All(c => !char.IsLetterOrDigit(c));
                tokens.AddRange(head);
                tokens.Add(new MToken { Text = middle, Tag = allPunct ? PunctTag(middle) : null });
                tokens.AddRange(tail);
                tokens[tokens.Count - 1].Whitespace = space;
            }

            TagWords(tokens, _lexicon.IsGoldWord);
            return tokens;
        }

        /// <summary>
        /// The tags misaki looks at: DT for articles, PRP for "I", TO, IN versus RP for "in", CD for
        /// numbers, NNP for capitalised names. Everything else is untagged and reads the
        /// dictionary default.
        /// </summary>
        private static void TagWords(List<MToken> tokens, Func<string, bool> isWord)
        {
            bool sentenceStart = true;
            for (int i = 0; i < tokens.Count; i++)
            {
                var tk = tokens[i];
                if (tk.Tag != null)
                {
                    if (tk.Tag == ".")
                    {
                        sentenceStart = true;
                    }

                    continue;
                }

                string w = tk.Text;
                string lead = new string(w.TakeWhile(char.IsLetter).ToArray());
                bool nextIsWord = i + 1 < tokens.Count && (tokens[i + 1].Tag == null || IsWordToken(tokens[i + 1]));

                if (w.Any(char.IsDigit) && w.All(c => char.IsDigit(c) || c == ',' || c == '.'))
                {
                    tk.Tag = "CD";
                }
                else if (IsSpelledLetter(tokens, i))
                {
                    // One letter of a spelled-out sequence ("E T A", "A I S"), read as a letter.
                    tk.Tag = "NNP";
                }
                else if (w == "a" || w == "an" || w == "the" || w == "The" || w == "THE" || w == "An" ||
                         (w == "A" && nextIsWord))
                {
                    tk.Tag = "DT";
                }
                else if (w == "I")
                {
                    tk.Tag = "PRP";
                }
                else if (w == "to" || w == "To" || w == "TO")
                {
                    tk.Tag = "TO";
                }
                else if (Lexicon.Lower(w) == "in")
                {
                    tk.Tag = nextIsWord ? "IN" : "RP";
                }
                else if (Lexicon.Lower(w) == "by")
                {
                    // "Standing by on 16" is an adverb; "by the bridge" a preposition.
                    tk.Tag = nextIsWord && !Prepositions.Contains(Lexicon.Lower(tokens[i + 1].Text)) ? "IN" : "RB";
                }
                else if (Lexicon.Lower(w) == "live" && i > 0 && Lexicon.Lower(tokens[i - 1].Text) == "long")
                {
                    // "Long live ...", the squad's motto, is the one verb reading the mod's own lines need.
                    tk.Tag = "VB";
                }
                else if (lead.Length > 1 && lead == Lexicon.Upper(lead))
                {
                    // Shouted words ("OF", "MAYDAY") read as words; unknown ones are acronyms,
                    // which spaCy tags NNP and misaki then spells out ("APC", "RHIB"). spaCy splits
                    // "AH-64" at the hyphen, so only the leading letters count.
                    tk.Tag = isWord(Lexicon.Lower(lead)) ? "XX" : "NNP";
                }
                else if (w == "A" || (!sentenceStart && char.IsUpper(w[0])))
                {
                    tk.Tag = "NNP";
                }
                else
                {
                    // No part of speech: misaki reads its dictionary default, as it does for a tag
                    // it has no special reading for.
                    tk.Tag = "XX";
                }

                sentenceStart = false;
            }
        }

        // ---- misaki G2P ----

        private static MToken Merge(IList<MToken> tokens, string unk)
        {
            var stresses = tokens.Where(t => t.Stress != null).Select(t => t.Stress.Value).Distinct().ToList();
            var currencies = tokens.Where(t => t.Currency != null).Select(t => t.Currency).ToList();
            string phonemes = null;
            if (unk != null)
            {
                var ps = new StringBuilder();
                foreach (var tk in tokens)
                {
                    if (tk.Prespace && ps.Length > 0 && !char.IsWhiteSpace(ps[ps.Length - 1]) && !string.IsNullOrEmpty(tk.Phonemes))
                    {
                        ps.Append(' ');
                    }

                    ps.Append(tk.Phonemes ?? unk);
                }

                phonemes = ps.ToString();
            }

            var text = new StringBuilder();
            for (int i = 0; i < tokens.Count - 1; i++)
            {
                text.Append(tokens[i].Text).Append(tokens[i].Whitespace);
            }

            text.Append(tokens[tokens.Count - 1].Text);

            MToken tagged = tokens[0];
            int best = -1;
            foreach (var tk in tokens)
            {
                int weight = tk.Text.Sum(c => c.ToString() == Lexicon.Lower(c.ToString()) ? 1 : 2);
                if (weight > best)
                {
                    best = weight;
                    tagged = tk;
                }
            }

            return new MToken
            {
                Text = text.ToString(),
                Tag = tagged.Tag,
                Whitespace = tokens[tokens.Count - 1].Whitespace,
                Phonemes = phonemes,
                IsHead = tokens[0].IsHead,
                Stress = stresses.Count == 1 ? stresses[0] : (double?)null,
                Currency = currencies.Count > 0 ? currencies.OrderBy(c => c, StringComparer.Ordinal).Last() : null,
                NumFlags = new string(tokens.SelectMany(t => t.NumFlags).Distinct().OrderBy(c => c).ToArray()),
                Prespace = tokens[0].Prespace,
                Rating = tokens.Any(t => t.Rating == null) ? (int?)null : tokens.Min(t => t.Rating.Value)
            };
        }

        /// <summary>A word on its own, or several subtokens written together (a list in misaki).</summary>
        private sealed class Word
        {
            public MToken Single;
            public List<MToken> Group;
        }

        private static List<Word> Retokenize(List<MToken> tokens)
        {
            var words = new List<Word>();
            string currency = null;
            for (int i = 0; i < tokens.Count; i++)
            {
                var token = tokens[i];
                List<MToken> tks;
                if (token.Alias == null && token.Phonemes == null)
                {
                    tks = new List<MToken>();
                    foreach (Match m in Subtoken.Matches(token.Text))
                    {
                        var sub = token.Copy();
                        sub.Text = m.Value;
                        sub.Whitespace = "";
                        sub.IsHead = true;
                        sub.Alias = null;
                        sub.Currency = null;
                        sub.Prespace = false;
                        sub.Rating = null;
                        tks.Add(sub);
                    }

                    if (tks.Count == 0)
                    {
                        tks.Add(token);
                    }
                }
                else
                {
                    tks = new List<MToken> { token };
                }

                tks[tks.Count - 1].Whitespace = token.Whitespace;
                for (int j = 0; j < tks.Count; j++)
                {
                    var tk = tks[j];
                    if (tk.Alias != null || tk.Phonemes != null)
                    {
                    }
                    else if (tk.Tag == "$" && (tk.Text == "$" || tk.Text == "£" || tk.Text == "€"))
                    {
                        currency = tk.Text;
                        tk.Phonemes = "";
                        tk.Rating = 4;
                    }
                    else if (tk.Tag == ":" && (tk.Text == "-" || tk.Text == "–"))
                    {
                        tk.Phonemes = "—";
                        tk.Rating = 3;
                    }
                    else if (PunctTags.Contains(tk.Tag) && !tk.Text.All(c => char.ToLowerInvariant(c) >= 'a' && char.ToLowerInvariant(c) <= 'z'))
                    {
                        string mapped;
                        tk.Phonemes = PunctTagPhonemes.TryGetValue(tk.Tag, out mapped)
                            ? mapped
                            : new string(tk.Text.Where(c => Puncts.IndexOf(c) >= 0).ToArray());
                        tk.Rating = 4;
                    }
                    else if (currency != null)
                    {
                        if (tk.Tag != "CD")
                        {
                            currency = null;
                        }
                        else if (j + 1 == tks.Count && (i + 1 == tokens.Count || tokens[i + 1].Tag != "CD"))
                        {
                            tk.Currency = currency;
                        }
                    }
                    else if (0 < j && j < tks.Count - 1 && tk.Text == "2" &&
                             Lexicon.IsAlpha(tks[j - 1].Text.Substring(tks[j - 1].Text.Length - 1) + tks[j + 1].Text.Substring(0, 1)))
                    {
                        tk.Alias = "to";
                    }

                    if (tk.Alias != null || tk.Phonemes != null)
                    {
                        words.Add(new Word { Single = tk });
                    }
                    else if (words.Count > 0 && words[words.Count - 1].Group != null &&
                             words[words.Count - 1].Group[words[words.Count - 1].Group.Count - 1].Whitespace.Length == 0)
                    {
                        tk.IsHead = false;
                        words[words.Count - 1].Group.Add(tk);
                    }
                    else
                    {
                        words.Add(tk.Whitespace.Length > 0 ? new Word { Single = tk } : new Word { Group = new List<MToken> { tk } });
                    }
                }
            }

            foreach (var w in words)
            {
                if (w.Group != null && w.Group.Count == 1)
                {
                    w.Single = w.Group[0];
                    w.Group = null;
                }
            }

            return words;
        }

        private static TokenContext Context(TokenContext ctx, string ps, MToken token)
        {
            bool? vowel = ctx.FutureVowel;
            if (!string.IsNullOrEmpty(ps))
            {
                foreach (char c in ps)
                {
                    if (Lexicon.Vowels.Contains(c) || Lexicon.Consonants.Contains(c) || NonQuotePuncts.IndexOf(c) >= 0)
                    {
                        vowel = NonQuotePuncts.IndexOf(c) >= 0 ? (bool?)null : Lexicon.Vowels.Contains(c);
                        break;
                    }
                }
            }

            bool futureTo = token.Text == "to" || token.Text == "To" || (token.Text == "TO" && (token.Tag == "TO" || token.Tag == "IN"));
            return new TokenContext { FutureVowel = vowel, FutureTo = futureTo };
        }

        private static bool AllJunk(string text)
        {
            return text.All(c => SubtokenJunks.IndexOf(c) >= 0);
        }

        private static void ResolveTokens(List<MToken> tokens)
        {
            var text = new StringBuilder();
            for (int i = 0; i < tokens.Count - 1; i++)
            {
                text.Append(tokens[i].Text).Append(tokens[i].Whitespace);
            }

            text.Append(tokens[tokens.Count - 1].Text);
            string joined = text.ToString();
            var kinds = new HashSet<int>();
            foreach (char c in joined)
            {
                if (SubtokenJunks.IndexOf(c) < 0)
                {
                    kinds.Add(char.IsLetter(c) ? 0 : (c >= '0' && c <= '9' ? 1 : 2));
                }
            }

            bool prespace = joined.IndexOf(' ') >= 0 || joined.IndexOf('/') >= 0 || kinds.Count > 1;

            for (int i = 0; i < tokens.Count; i++)
            {
                var tk = tokens[i];
                if (tk.Phonemes == null)
                {
                    if (i == tokens.Count - 1 && tk.Text.Length == 1 && NonQuotePuncts.IndexOf(tk.Text[0]) >= 0)
                    {
                        tk.Phonemes = tk.Text;
                        tk.Rating = 3;
                    }
                    else if (AllJunk(tk.Text))
                    {
                        tk.Phonemes = "";
                        tk.Rating = 3;
                    }
                }
                else if (i > 0)
                {
                    tk.Prespace = prespace;
                }
            }

            if (prespace)
            {
                return;
            }

            var indices = new List<Tuple<bool, int, int>>();
            for (int i = 0; i < tokens.Count; i++)
            {
                if (!string.IsNullOrEmpty(tokens[i].Phonemes))
                {
                    indices.Add(Tuple.Create(tokens[i].Phonemes.IndexOf(Lexicon.Primary) >= 0, Lexicon.StressWeight(tokens[i].Phonemes), i));
                }
            }

            if (indices.Count == 2 && tokens[indices[0].Item3].Text.Length == 1)
            {
                int i = indices[1].Item3;
                tokens[i].Phonemes = Lexicon.ApplyStress(tokens[i].Phonemes, -0.5);
                return;
            }

            if (indices.Count < 2 || indices.Count(t => t.Item1) <= (indices.Count + 1) / 2)
            {
                return;
            }

            foreach (var t in indices.OrderBy(t => t.Item1).ThenBy(t => t.Item2).ThenBy(t => t.Item3).Take(indices.Count / 2))
            {
                tokens[t.Item3].Phonemes = Lexicon.ApplyStress(tokens[t.Item3].Phonemes, -0.5);
            }
        }

        internal List<MToken> Call(string text)
        {
            var words = Retokenize(Tokenize(text));
            var ctx = new TokenContext();
            for (int index = words.Count - 1; index >= 0; index--)
            {
                var single = words[index].Single;
                if (single != null)
                {
                    if (single.Phonemes == null)
                    {
                        var reading = _lexicon.Read(single.Copy(), ctx);
                        single.Phonemes = reading.Phonemes;
                        single.Rating = reading.Rating;
                    }

                    if (single.Phonemes == null && _fallback != null)
                    {
                        var reading = _fallback(single.Copy());
                        single.Phonemes = reading.Phonemes;
                        single.Rating = reading.Rating;
                    }

                    ctx = Context(ctx, single.Phonemes, single);
                    continue;
                }

                var w = words[index].Group;
                int left = 0, right = w.Count;
                bool shouldFallback = false;
                while (left < right)
                {
                    MToken tk = null;
                    bool blocked = false;
                    for (int k = left; k < right; k++)
                    {
                        if (w[k].Alias != null || w[k].Phonemes != null)
                        {
                            blocked = true;
                            break;
                        }
                    }

                    if (!blocked)
                    {
                        tk = Merge(w.GetRange(left, right - left), null);
                    }

                    var reading = tk == null ? Reading.None : _lexicon.Read(tk, ctx);
                    if (reading.Phonemes != null)
                    {
                        w[left].Phonemes = reading.Phonemes;
                        w[left].Rating = reading.Rating;
                        for (int k = left + 1; k < right; k++)
                        {
                            w[k].Phonemes = "";
                        }

                        ctx = Context(ctx, reading.Phonemes, tk);
                        right = left;
                        left = 0;
                    }
                    else if (left + 1 < right)
                    {
                        left++;
                    }
                    else
                    {
                        right--;
                        var last = w[right];
                        if (last.Phonemes == null)
                        {
                            if (AllJunk(last.Text))
                            {
                                last.Phonemes = "";
                                last.Rating = 3;
                            }
                            else if (_fallback != null)
                            {
                                shouldFallback = true;
                                break;
                            }
                        }

                        left = 0;
                    }
                }

                if (shouldFallback)
                {
                    var reading = _fallback(Merge(w, null));
                    w[0].Phonemes = reading.Phonemes;
                    w[0].Rating = reading.Rating;
                    for (int k = 1; k < w.Count; k++)
                    {
                        w[k].Phonemes = "";
                        w[k].Rating = reading.Rating;
                    }
                }
                else
                {
                    ResolveTokens(w);
                }
            }

            var result = new List<MToken>();
            foreach (var word in words)
            {
                var tk = word.Single ?? Merge(word.Group, _unk);
                if (!string.IsNullOrEmpty(tk.Phonemes))
                {
                    tk.Phonemes = tk.Phonemes.Replace('ɾ', 'T').Replace('ʔ', 't');
                }

                result.Add(tk);
            }

            return result;
        }
    }
}
