using System;
using MissionGunner;

internal static class AmmunitionTests
{
    private static void Main()
    {
        var oldWeapon = new MagazinePack(30, 4, 65);
        var donor = new MagazinePack(30, 3, 38);
        int donorLoaded = donor.Exchange(11, true, false, false);
        Equal(30, donorLoaded, "donor's loaded rounds");
        Equal(19, donor.Reserve, "donor's reserve after reload");
        Equal(11, donor.RoundsAt(0), "old magazine keeps its rounds");
        Equal(8, donor.RoundsAt(2), "partial magazine from spawn");

        var ground = donor.Copy();
        var pickedUp = ground.Copy();
        Equal(1, pickedUp.Selected, "pickup carries the magazine position");
        Equal(8, pickedUp.Exchange(donorLoaded - 3, true, false, false), "pickup uses the donor's next magazine");
        Equal(65, oldWeapon.Reserve, "a different weapon's reserve stays independent");
        Equal(19, ground.Reserve, "equipping cannot mutate its snapshot");
        Equal(11, ground.RoundsAt(0), "snapshot keeps each partial amount");

        Equal(13, oldWeapon.Supply(13), "duplicate pickup fills available reserve");
        ground.Drain(13);
        Equal(84, oldWeapon.Reserve + ground.Reserve, "scavenging conserves rounds");
        Equal(6, ground.Reserve, "scavenging updates the donor snapshot");
        Equal(78, oldWeapon.Reserve, "receiver has the transferred rounds");

        var partial = new MagazinePack(30, 3, 35);
        int loaded = partial.Exchange(12, true, false, true);
        Equal(31, loaded, "tactical reload retains a chambered round");
        Equal(47, loaded + partial.Reserve, "chambered reload conserves rounds");
        Equal(11, partial.RoundsAt(0), "chambered round leaves outgoing magazine");
        Equal(44, partial.Supply(100), "resupply cannot exceed reserve room");
        Equal(0, partial.Room, "full reserve has no room");

        var memory = new MagazinePack(10, 4, 10);
        int current = memory.Exchange(1, false, false, false);
        Equal(0, memory.Exchange(current, false, false, false), "blind rotation can select an empty magazine");
        Equal(1, memory.Exchange(0, true, false, false), "remembering skips empty magazines");

        var bot = new MagazinePack(10, 3, 12);
        Equal(10, bot.Exchange(6, true, true, false), "bot selects the fullest magazine");
        Equal(9, bot.Exchange(9, true, true, false), "bot keeps a fuller loaded magazine");
        var empty = new MagazinePack(1, 1, 0);
        Equal(0, empty.Exchange(0, true, false, false), "no spares");
        Equal(0, empty.Supply(10), "no spare magazine capacity");

        var issued = new MagazinePack(30, 1, 0);
        Equal(30, issued.Add(30), "an issued magazine is full");
        Equal(2, issued.Count, "an issued magazine takes its own slot");
        Equal(30, issued.Reserve, "an issued magazine adds its rounds to reserve");
        Equal(30, issued.RoundsAt(1), "the new magazine keeps its own round count");
        Equal(0, issued.Room, "a full issued magazine leaves no loose room");
        Equal(30, issued.Add(120), "a magazine cannot hold more than its capacity");
        Equal(3, issued.Count, "two magazines were issued");
        Equal(60, issued.Reserve, "reserve counts every issued magazine");
        Equal(0, new MagazinePack(30, MagazinePack.MaxCount, 0).Add(30), "the pack stops at its slot limit");

        Equal(13, MagazinePack.DisplayCount(31, 360, 360), "AK107 displays the selected magazine and twelve spares");
        Equal(31, MagazinePack.DisplayRounds(31, 360, 10), "AK107's eleventh spare is full");
        Equal(19, MagazinePack.DisplayRounds(31, 360, 11), "AK107's twelfth spare is partial");
        Equal(13, MagazinePack.DisplayCount(31, 360, 0), "depleted reserve retains its empty icons");
        Equal(0, MagazinePack.DisplayRounds(31, 0, 0), "depleted reserve displays an empty spare");
        Equal(14, MagazinePack.DisplayCount(31, 360, 373), "extra reserve adds an icon");
        Console.WriteLine("Ammunition tests passed.");
    }

    private static void Equal(int expected, int actual, string name)
    {
        if (actual != expected)
        {
            throw new Exception(name + ": expected " + expected + ", got " + actual);
        }
    }
}
