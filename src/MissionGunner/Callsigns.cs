using System.Collections.Generic;
using System.Globalization;

namespace MissionGunner
{
    /// <summary>
    /// Squad callsigns, in the NATO phonetic alphabet followed by the squad's platoon number:
    /// "Alpha-One", "Bravo-One", "Charlie-Two".
    ///
    /// The letter says which squad it is within its platoon; the number says which platoon it belongs
    /// to. Squads on a team are grouped into platoons of <see cref="PlatoonSize"/>, in the order they
    /// are given a callsign, so the first four are Alpha-One to Delta-One and the next four are
    /// Alpha-Two to Delta-Two. A team therefore never runs past Delta before its platoon number goes
    /// up, which is how a real one is organised.
    ///
    /// A callsign is fixed for the life of the squad. It is handed out the first time the squad is
    /// named and kept, so a squad does not change its name mid-firefight because another squad
    /// spawned or died. A slot is only freed when the squad that held it is gone.
    ///
    /// The words are spelled the way a TTS engine reads them correctly (Alpha, Juliet, X-ray), not
    /// the way the NATO table writes them (Alfa, Juliett). The hyphen is a subtoken separator to the
    /// voice pipeline, so "Alpha-One" is spoken "Alpha One".
    /// </summary>
    internal static class Callsigns
    {
        /// <summary>Squads in a platoon: Alpha through Delta.</summary>
        internal const int PlatoonSize = 4;

        private static readonly string[] Phonetic =
        {
            "Alpha", "Bravo", "Charlie", "Delta", "Echo", "Foxtrot", "Golf", "Hotel", "India",
            "Juliet", "Kilo", "Lima", "Mike", "November", "Oscar", "Papa", "Quebec", "Romeo",
            "Sierra", "Tango", "Uniform", "Victor", "Whiskey", "X-ray", "Yankee", "Zulu"
        };

        private static readonly string[] Numbers =
        {
            "One", "Two", "Three", "Four", "Five", "Six",
            "Seven", "Eight", "Nine", "Ten", "Eleven", "Twelve"
        };

        /// <summary>One squad's place on its team. The reference is what tells a live squad from a gone one.</summary>
        private sealed class Assignment
        {
            internal Squad Squad;
            internal int Team;
            internal int Slot;
        }

        /// <summary>Squad instance id -> its assignment. Never keyed by actor index: those are reused.</summary>
        private static readonly Dictionary<int, Assignment> Assigned = new Dictionary<int, Assignment>();

        internal static void Reset()
        {
            Assigned.Clear();
        }

        /// <summary>"Alpha-One" for a squad; "Squad" alone when there is no squad.</summary>
        internal static string Of(Squad squad)
        {
            if (squad == null)
            {
                return "Squad";
            }

            int slot = SlotOf(squad);
            int platoon = slot / PlatoonSize + 1;

            string letter = Phonetic[slot % PlatoonSize];
            return letter + "-" + Number(platoon);
        }

        /// <summary>Which platoon a squad belongs to, counting from one.</summary>
        internal static int PlatoonOf(Squad squad)
        {
            return squad == null ? 0 : SlotOf(squad) / PlatoonSize + 1;
        }

        /// <summary>
        /// The callsign in the short form a map or a HUD uses: "A1" for Alpha-One, "C2" for
        /// Charlie-Two. The letter is the squad's place in its platoon, the digit the platoon -
        /// the same two facts the full callsign spells out, said the way a marker says them.
        /// </summary>
        internal static string Short(Squad squad)
        {
            if (squad == null)
            {
                return "--";
            }

            int slot = SlotOf(squad);
            string letter = Phonetic[slot % PlatoonSize].Substring(0, 1);
            int platoon = slot / PlatoonSize + 1;
            return letter + platoon.ToString(CultureInfo.InvariantCulture);
        }

        private static string Number(int value)
        {
            return value >= 1 && value <= Numbers.Length
                ? Numbers[value - 1]
                : value.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// The squad's slot, handed out once and kept. The first free slot on the squad's own team is
        /// used, so a team's callsigns are always the lowest set still in use: Alpha-One is always
        /// the first squad standing, not whichever squad happened to spawn first in the match.
        /// </summary>
        private static int SlotOf(Squad squad)
        {
            // Squad.number is unique for the whole session and never reused, which is what makes it
            // safe as a key; an actor index would not be.
            int id = squad.number;

            Assignment assignment;
            if (Assigned.TryGetValue(id, out assignment))
            {
                return assignment.Slot;
            }

            int slot = FreeSlot(squad.team);
            Assigned[id] = new Assignment { Squad = squad, Team = squad.team, Slot = slot };
            return slot;
        }

        private static int FreeSlot(int team)
        {
            var used = new HashSet<int>();
            var gone = new List<int>();

            // The squad reference is what decides liveness, not the team's squad list: a squad that
            // is mid-creation is not in that list yet, and treating it as gone would hand its slot
            // to somebody else and give two live squads the same name.
            foreach (var pair in Assigned)
            {
                var assignment = pair.Value;
                if (assignment.Team != team)
                {
                    continue;
                }

                if (assignment.Squad == null || assignment.Squad.disbanded)
                {
                    gone.Add(pair.Key);
                    continue;
                }

                used.Add(assignment.Slot);
            }

            for (int i = 0; i < gone.Count; i++)
            {
                Assigned.Remove(gone[i]);
            }

            int slot = 0;
            while (used.Contains(slot))
            {
                slot++;
            }

            return slot;
        }
    }
}
