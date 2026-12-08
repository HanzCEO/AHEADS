using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace MissionGunner
{
    internal static class RadioLocalization
    {
        internal const string Team0Id = "team0RadioLanguage";
        internal const string Team1Id = "team1RadioLanguage";
        internal const string SquadEarId = "squadRadioEar";
        internal const string PlatoonEarId = "platoonRadioEar";
        internal const string SpatialId = "squadMemberSpatialRadio";
        internal static readonly string[] Languages = { "English", "French", "German" };
        internal static readonly string[] Ears = { "Left", "Center", "Right" };
        private const Mutators.Feature Feature = Mutators.Feature.Voices;

        private static readonly string[] Codes = { "english", "french", "german" };
        private static readonly string[] Directions =
        {
            "to our front right", "to our front left", "to our rear right", "to our rear left",
            "to our front", "to our right", "on our six", "to our left",
            "southwest", "northwest", "southeast", "northeast", "south", "west", "east", "north"
        };
        private static readonly string[][] LocalDirections =
        {
            new[] { "devant à droite", "devant à gauche", "derrière à droite", "derrière à gauche",
                "droit devant", "sur notre droite", "dans notre dos", "sur notre gauche",
                "au sud-ouest", "au nord-ouest", "au sud-est", "au nord-est", "au sud", "à l'ouest", "à l'est", "au nord" },
            new[] { "vorne rechts", "vorne links", "hinten rechts", "hinten links",
                "vor uns", "rechts von uns", "hinter uns", "links von uns",
                "im Südwesten", "im Nordwesten", "im Südosten", "im Nordosten", "im Süden", "im Westen", "im Osten", "im Norden" }
        };
        private static readonly string[][] Digits =
        {
            new[] { "zéro", "un", "deux", "trois", "quatre", "cinq", "six", "sept", "huit", "neuf" },
            new[] { "null", "eins", "zwei", "drei", "vier", "fünf", "sechs", "sieben", "acht", "neun" }
        };
        private static readonly Regex Bearing = new Regex(@"\bbearing\s+(\d{1,3})\b", RegexOptions.IgnoreCase);
        private static readonly Regex Distance = new Regex(@"\b(\d+)\s*(?:meters?|metres?)\b", RegexOptions.IgnoreCase);
        private static readonly Regex Count = new Regex(@"\d+");
        private static readonly Regex Callsign = new Regex(@"\b(?:Alpha|Bravo|Charlie|Delta|Echo|Foxtrot|Golf|Hotel|India|Juliett|Kilo|Lima|Mike|November|Oscar|Papa|Quebec|Romeo|Sierra|Tango|Uniform|Victor|Whiskey|Xray|Yankee|Zulu)[- ]\s*[1-9]\d?\b", RegexOptions.IgnoreCase);

        internal sealed class Contact
        {
            internal string Target;
            internal string Direction;
            internal string Range;
            internal bool UnseenFire;
            internal bool AirAttack;
            internal bool Observing;
        }

        internal static int TeamLanguage(int team)
        {
            int setting = team == 0 ? Mutators.Dropdown(Feature, Team0Id, 0) :
                team == 1 ? Mutators.Dropdown(Feature, Team1Id, 0) : 0;
            return setting >= 0 && setting < Languages.Length ? setting : 0;
        }

        internal static string Code(int language) { return Codes[language]; }

        internal static float Pan(bool platoon)
        {
            int ear = Mutators.Dropdown(Feature, platoon ? PlatoonEarId : SquadEarId, platoon ? 2 : 0);
            return ear >= 0 && ear < Ears.Length ? ear - 1f : platoon ? 1f : -1f;
        }

        private static string BearingText(string text, int locale)
        {
            var match = Bearing.Match(text);
            if (!match.Success) { return null; }
            int value = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) % 360;
            string digits = value.ToString("000", CultureInfo.InvariantCulture);
            return (locale == 0 ? "cap " : "Peilung ") + Digits[locale][digits[0] - '0'] + " " +
                Digits[locale][digits[1] - '0'] + " " + Digits[locale][digits[2] - '0'];
        }

        private static string Direction(string text, int locale)
        {
            string bearing = BearingText(text, locale);
            if (bearing != null) { return bearing; }
            for (int i = 0; i < Directions.Length; i++)
            {
                int at = text.IndexOf(Directions[i], StringComparison.OrdinalIgnoreCase);
                if (at >= 0 && (at == 0 || !char.IsLetter(text[at - 1])) &&
                    (at + Directions[i].Length == text.Length || !char.IsLetter(text[at + Directions[i].Length])))
                {
                    return LocalDirections[locale][i];
                }
            }
            return null;
        }

        private static string Range(string text, int locale)
        {
            var distance = Distance.Match(text);
            return distance.Success ? distance.Groups[1].Value + (locale == 0 ? " mètres" : " Meter") : null;
        }

        private static string ContactText(Contact contact, int locale)
        {
            bool french = locale == 0;
            string direction = Direction(contact.Direction, locale);
            if (contact.UnseenFire)
            {
                return Join(french ? "On nous tire dessus" : "Wir stehen unter Beschuss", direction) + "!";
            }

            string target = contact.Target;
            if (target.StartsWith("Enemy squad of ", StringComparison.Ordinal))
            {
                target = (french ? "groupe ennemi de " : "feindlicher Trupp mit ") + Count.Match(target).Value;
            }
            else if (target == "Enemy infantry" || target == "Enemy")
            {
                target = french ? "infanterie ennemie" : "feindliche Infanterie";
            }
            else if (target.StartsWith("Enemy ", StringComparison.Ordinal))
            {
                target = (french ? "véhicule ennemi " : "feindliches Fahrzeug ") + target.Substring(6);
            }
            string lead = contact.AirAttack ? (french ? "Menace aérienne" : "Luftangriff") : (french ? "Contact" : "Feindkontakt");
            string report = Join(Join(Join(lead, target), direction), Range(contact.Range, locale)) + "!";
            if (contact.Observing) { report += french ? " Restez cachés, ne tirez pas." : "In Deckung bleiben, Feuer halten."; }
            return report;
        }

        private static string Join(string message, string detail)
        {
            return string.IsNullOrEmpty(detail) ? message : message + ", " + detail;
        }

        private static bool Contains(string text, string fragment)
        {
            return text.IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static string Translate(int language, string message, Contact contact)
        {
            if (language <= 0 || language >= Codes.Length) { return null; }
            int locale = language - 1;
            bool french = locale == 0;
            if (contact != null) { return ContactText(contact, locale); }

            // Keep the spoken order short while retaining the heading and distance the caller gave.
            string text;
            if (Contains(message, "hold fire")) { text = french ? "Ne tirez pas" : "Feuer halten"; }
            else if (Contains(message, "contact broken")) { text = french ? "Contact rompu" : "Feindkontakt abgebrochen"; }
            else if (Contains(message, "break contact") || Contains(message, "fall back")) { text = french ? "Rompez le contact" : "Kontakt abbrechen"; }
            else if (Contains(message, "taking fire") || Contains(message, "incoming fire")) { text = french ? "On nous tire dessus" : "Wir stehen unter Beschuss"; }
            else if (Contains(message, "enemy") || Contains(message, "contact"))
            {
                var callsign = Callsign.Match(message);
                text = french ? "Contact ennemi" : "Feindkontakt";
                if (callsign.Success) { text = Join(text, (french ? "secteur " : "bei ") + callsign.Value); }
            }
            else if (Contains(message, "regroup") || Contains(message, "consolidate")) { text = french ? "Regroupez-vous sur moi" : "Bei mir sammeln"; }
            else if (Contains(message, "follow") || Contains(message, "on me")) { text = french ? "Suivez-moi" : "Mir folgen"; }
            else if (Contains(message, "cover")) { text = french ? "Couvrez-moi" : "Gebt mir Deckung"; }
            else if (Contains(message, "defend")) { text = french ? "Défendez la position" : "Stellung verteidigen"; }
            else if (Contains(message, "attack")) { text = french ? "Attaquez l'objectif" : "Ziel angreifen"; }
            else if (Contains(message, "move to") || Contains(message, "advance")) { text = french ? "Avancez vers le point marqué" : "Zum markierten Punkt vorrücken"; }
            else if (Contains(message, "hold") || Contains(message, "stay")) { text = french ? "Tenez la position" : "Position halten"; }
            else if (Contains(message, "copy") || Contains(message, "roger") || Contains(message, "wilco")) { text = french ? "Reçu" : "Verstanden"; }
            else { return null; }
            return Join(Join(text, Direction(message, locale)), Range(message, locale)) + "!";
        }
    }
}
