// Standalone tests for the short NATO callsign form (Callsigns.Short), compiled with the
// production Callsigns.cs against the same minimal game doubles as the other suites.
using System;
using System.Collections.Generic;

namespace UnityEngine
{
    public struct Vector3
    {
        public float x, y, z;
        public Vector3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
    }
}

// The only Squad members Callsigns touches: number (the session-unique key), team, disbanded.
public class Squad
{
    public int number;
    public int team;
    public bool disbanded;
}

namespace MissionGunner.Tests
{
    internal static class CallsignTests
    {
        private static int passed;

        private static void Check(bool result, string name)
        {
            if (!result) { throw new Exception("FAIL: " + name); }
            passed++;
            Console.WriteLine("PASS: " + name);
        }

        private static void Code(Squad squad, string expected)
        {
            string actual = MissionGunner.Callsigns.Short(squad);
            Check(actual == expected,
                "squad " + squad.number + " on team " + squad.team + " is '" + expected + "'" +
                (actual == expected ? "" : " (got '" + actual + "')"));
        }

        private static void Main()
        {
            MissionGunner.Callsigns.Reset();

            // First four squads on a team: A1 through D1, one platoon.
            var a1 = new Squad { number = 1, team = 0 };
            var b1 = new Squad { number = 2, team = 0 };
            var c1 = new Squad { number = 3, team = 0 };
            var d1 = new Squad { number = 4, team = 0 };
            Code(a1, "A1");
            Code(b1, "B1");
            Code(c1, "C1");
            Code(d1, "D1");

            // The fifth squad starts the second platoon.
            var a2 = new Squad { number = 5, team = 0 };
            Code(a2, "A2");

            // The other team has its own A1: callsigns are per team.
            var otherTeam = new Squad { number = 100, team = 1 };
            Code(otherTeam, "A1");

            // A dead squad frees its slot: the next squad takes the lowest free name.
            var replacement = new Squad { number = 101, team = 1 };
            b1.disbanded = true;
            Code(replacement, "B1");

            // Full callsigns agree with the short form: Alpha-One -> A1.
            Check(MissionGunner.Callsigns.Of(a2) == "Alpha-Two", "slot 4 spells Alpha-Two");
            Check(MissionGunner.Callsigns.Of(a1) == "Alpha-One", "slot 0 spells Alpha-One");
            Check(MissionGunner.Callsigns.Short(null) == "--", "no squad is '--'");

            Console.WriteLine(passed + " tests passed.");
        }
    }
}
