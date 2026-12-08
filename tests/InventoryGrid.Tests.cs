using System;
using MissionGunner;

internal static class InventoryGridTests
{
    private static void Require(bool condition, string message)
    {
        if (!condition) { throw new Exception(message); }
    }

    private static void Main()
    {
        var dressing = new InventoryItemDefinition("test.inventory.dressing", "Dressing", "Medical", 1, 1, 4);
        var backpack = new InventoryGrid();
        var first = new InventoryEntry { Item = dressing };
        var second = new InventoryEntry { Item = dressing };

        Require(dressing.MaxStack == 1, "Legacy definitions must report one item per entry.");
        Require(backpack.TryAdd(first), "The first dressing should fit.");
        Require(!backpack.TryAddAt(second, first.X, first.Y, false), "Dragging onto a duplicate must fail.");
        Require(backpack.TryAdd(second), "Quick pickup should find separate space for the duplicate.");
        Require(backpack.Entries.Count == 2 && first.X != second.X, "Both dressings need distinct cells.");
        Require(!backpack.TryAdd(first), "Adding the same entry twice must fail.");

        Require(backpack.TryAddCopies(dressing, 31), "A batch should create one entry per item.");
        var pouch = new InventoryItemDefinition("test.inventory.pouch", "Pouch", "Gear", 2, 1);
        Require(!backpack.TryAddCopies(pouch, 2), "Both pouches cannot fit in three remaining cells.");
        Require(backpack.Entries.Count == 33 && backpack.Entries[0] == first &&
            backpack.Entries[1] == second, "A failed batch must preserve the backpack.");

        Inventory.UseFootprints = false;
        Require(backpack.TryAddCopies(pouch, 3), "Each pouch should fit into a single cell in slot mode.");
        Require(!backpack.TryAdd(new InventoryEntry { Item = dressing }),
            "A full backpack cannot hold another copy.");
        Require(backpack.Entries.Count == 36, "A rejected pickup must leave all existing items in place.");

        var medkit = new WeaponManager.WeaponEntry { name = "Medkit", slot = WeaponManager.WeaponSlot.Gear };
        var carriedKit = new InventoryEntry { Weapon = medkit, Ammo = new Inventory.Ammo() };
        var foundKit = new InventoryEntry { Weapon = medkit, Ammo = new Inventory.Ammo() };
        var nativeGear = new InventoryGrid();
        Require(nativeGear.TryAdd(carriedKit) && nativeGear.TryAdd(foundKit),
            "Both native medkits should fit when they have separate space.");
        Require(nativeGear.Entries.Count == 2 && carriedKit.Ammo != foundKit.Ammo,
            "Each native medkit should keep its own charges.");
        Console.WriteLine("Inventory grid tests passed.");
    }
}

// Game and match doubles let the tests compile the production inventory types without Unity.
namespace UnityEngine
{
    public class Sprite { }
    public struct Vector3 { }
}

public class Actor { public bool dead; }
public class GameManager { public static object instance = new object(); }
internal static class LocalPlayer { internal static Actor actor = new Actor(); }

public static class WeaponManager
{
    public enum WeaponSlot { Primary, Secondary, Gear, LargeGear }

    public class WeaponEntry
    {
        public string name;
        public WeaponSlot slot;
        public UnityEngine.Sprite uiSprite;
    }
}

namespace MissionGunner
{
    internal static class Inventory
    {
        internal sealed class Ammo { }
        internal static object Enabled = new object();
        internal static bool On = true;
        internal static bool UseFootprints = true;
        internal static WeaponManager.WeaponEntry EquippedEntry(int slot) { throw new NotSupportedException(); }
        internal static bool StoreCustom(InventoryItemDefinition item, int quantity) { throw new NotSupportedException(); }
        internal static bool DropCustom(InventoryItemDefinition item, int quantity, UnityEngine.Vector3 position) { throw new NotSupportedException(); }
        internal static int CountCustom(InventoryItemDefinition item) { throw new NotSupportedException(); }
        internal static bool TakeCustom(InventoryItemDefinition item, int quantity) { throw new NotSupportedException(); }
    }
}
