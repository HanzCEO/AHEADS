namespace MissionGunner
{
    /// <summary>
    /// Squad callsigns, in the NATO phonetic alphabet: squad 1 is "Squad Alpha", squad 2 "Squad
    /// Bravo", and so on, up to 26. A number past that falls back to the digits, since two squads
    /// sharing a callsign would be worse than a plain one.
    ///
    /// The words are spelled the way a TTS engine reads them correctly (Alpha, Juliet, X-ray), not
    /// the way the NATO table writes them (Alfa, Juliett).
    /// </summary>
    internal static class Callsigns
    {
        private static readonly string[] Phonetic =
        {
            "Alpha", "Bravo", "Charlie", "Delta", "Echo", "Foxtrot", "Golf", "Hotel", "India",
            "Juliet", "Kilo", "Lima", "Mike", "November", "Oscar", "Papa", "Quebec", "Romeo",
            "Sierra", "Tango", "Uniform", "Victor", "Whiskey", "X-ray", "Yankee", "Zulu"
        };

        /// <summary>"Squad Alpha" for a squad; "Squad" alone when there is no squad.</summary>
        internal static string Of(Squad squad)
        {
            return squad == null ? "Squad" : Of(squad.number);
        }

        /// <summary>"Squad Alpha" for squad 1, "Squad 27" past Zulu.</summary>
        internal static string Of(int number)
        {
            if (number <= 0)
            {
                return "Squad";
            }

            return number <= Phonetic.Length
                ? "Squad " + Phonetic[number - 1]
                : "Squad " + number;
        }
    }
}
