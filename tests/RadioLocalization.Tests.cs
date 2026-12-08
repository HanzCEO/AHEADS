using System;
using System.Collections.Generic;

namespace MissionGunner
{
    internal static class Mutators
    {
        internal enum Feature { Voices }
        internal static readonly Dictionary<string, int> Values = new Dictionary<string, int>();

        internal static int Dropdown(Feature feature, string id, int fallback)
        {
            int value;
            return Values.TryGetValue(id, out value) ? value : fallback;
        }
    }

    internal static class RadioLocalizationTests
    {
        private static void Check(bool condition, string test)
        {
            if (!condition) { throw new Exception(test); }
        }

        private static void Main()
        {
            Mutators.Values[RadioLocalization.Team0Id] = 1;
            Mutators.Values[RadioLocalization.Team1Id] = 2;
            Check(RadioLocalization.TeamLanguage(0) == 1 && RadioLocalization.TeamLanguage(1) == 2,
                "Each team selects its own language.");
            Check(RadioLocalization.TeamLanguage(-1) == 0, "Unassigned actors default to English.");
            Check(RadioLocalization.Pan(false) == -1f && RadioLocalization.Pan(true) == 1f,
                "Existing default channel routing is preserved.");
            Mutators.Values[RadioLocalization.SquadEarId] = 1;
            Mutators.Values[RadioLocalization.PlatoonEarId] = 0;
            Check(RadioLocalization.Pan(false) == 0f && RadioLocalization.Pan(true) == -1f,
                "Squad and platoon ears can be reassigned independently.");

            var contact = new RadioLocalization.Contact
                { Target = "Enemy infantry", Direction = "bearing 040", Range = "120 meters" };
            Check(RadioLocalization.Translate(1, "", contact) == "Contact, infanterie ennemie, cap zéro quatre zéro, 120 mètres!",
                "French contact preserves target, leading bearing zero, and range.");
            contact.Direction = "to our rear right";
            Check(RadioLocalization.Translate(2, "", contact).Contains("hinten rechts"),
                "German callouts preserve relative directions.");
            contact.Observing = true;
            Check(RadioLocalization.Translate(1, "", contact).Contains("ne tirez pas"),
                "An observation report preserves the hold-fire instruction.");
            contact.AirAttack = true;
            Check(RadioLocalization.Translate(2, "", contact).StartsWith("Luftangriff", StringComparison.Ordinal),
                "A hostile air attack has its own report.");
            contact.UnseenFire = true;
            Check(RadioLocalization.Translate(1, "", contact).StartsWith("On nous tire dessus", StringComparison.Ordinal),
                "Incoming fire without a located target stays an unlocated report.");
            Check(RadioLocalization.Translate(1, "Break contact!", null) == "Rompez le contact!",
                "A break-contact order stays an order.");
            Check(RadioLocalization.Translate(2, "We got contact near Alpha-1", null).Contains("Alpha-1"),
                "Localized reports retain the named callsign.");
            Check(RadioLocalization.Translate(2, "Follow me!", null) == "Mir folgen!",
                "The follow command is localized.");
            Check(RadioLocalization.Translate(1, "Hold here!", null) == "Tenez la position!",
                "The hold command is localized.");
            Check(RadioLocalization.Translate(1, "An unrecognized line", null) == null,
                "Unrecognized lines fall back to the English audio path.");
            Console.WriteLine("Radio localization tests passed.");
        }
    }
}
