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
        TestEquipment(dressing, pouch, medkit);
        Console.WriteLine("Inventory grid and equipment tests passed.");
    }

    private static void TestEquipment(InventoryItemDefinition dressing, InventoryItemDefinition pouch,
        WeaponManager.WeaponEntry medkit)
    {
        Require(EquipmentSlots.Mask(pouch, 0) == 1 && EquipmentSlots.Mask(pouch, 1) == 2,
            "The primary and sidearm positions use one slot.");
        Require(EquipmentSlots.Mask(pouch, 2) == 12 && EquipmentSlots.Mask(pouch, 4) == 24,
            "Two-slot gear can start at either end of the gear row.");
        var rifle = new WeaponManager.WeaponEntry { name = "Rifle", slot = WeaponManager.WeaponSlot.Primary };
        var rifleDefinition = InventoryApi.DescribeWeapon(rifle);
        Require(EquipmentSlots.Mask(rifleDefinition, 3) == 28,
            "A rifle in the gear row uses all three gear slots.");

        Inventory.UseFootprints = true;
        var grid = new InventoryGrid();
        var left = new InventoryEntry { Item = dressing };
        var right = new InventoryEntry { Item = dressing };
        Require(grid.TryAddAt(left, 0, 0, false) && grid.TryAddAt(right, 1, 0, false) &&
            grid.TryReorder(left, 1, 0, false) && left.X == 1 && right.X == 0,
            "Reordering identical items should exchange their positions.");
        var wide = new InventoryEntry { Item = pouch };
        Require(grid.TryAddAt(wide, 2, 0, false) && !grid.TryReorder(wide, 0, 0, false) && wide.X == 2,
            "A drag that overlaps multiple backpack items must leave all three items in place.");

        var player = LocalPlayer.actor;
        var existing = new Weapon { weaponEntry = medkit, slot = 2 };
        var gear = new Weapon { weaponEntry = medkit, slot = 4 };
        player.weapons[2] = existing;
        player.weapons[4] = gear;
        player.activeWeapon = gear;
        player.activeWeaponSlot = 4;
        var pack = Inventory.TestBackpack;
        Require(pack.TryAddCopies(dressing, 35), "Leave exactly one backpack cell free.");
        var loot = new InventoryItem();
        var payload = new InventoryEntry { Weapon = rifle, Ammo = new Inventory.Ammo() };
        Inventory.CanDrop = false;
        Require(!Inventory.TestEquip(player, payload, 4, loot) && !loot.Consumed &&
            pack.Entries.Count == 35 && player.weapons[2] == existing && player.weapons[4] == gear,
            "If one displacement has nowhere to go, roll back earlier reservations and leave the loot.");
        Inventory.CanDrop = true;
        Require(Inventory.TestEquip(player, payload, 4, loot) && loot.Consumed &&
            pack.Entries.Count == 36 && Inventory.Published == 1 && player.weapons[2] == null &&
            player.weapons[4].weaponEntry == rifle,
            "Equipping a rifle in gear should stow one displaced item and drop the other if full.");

        var fromPack = pack.Entries[0];
        var sidearmGear = new Weapon { weaponEntry = medkit, slot = 1 };
        player.weapons[1] = sidearmGear;
        Require(Inventory.TestEquip(player, fromPack, 1) && player.weapons[1] == null &&
            Inventory.DescribeEquipment(1) == dressing && pack.Entries.Count == 36 &&
            pack.Entries.Exists(item => item.Weapon == medkit && item.X == fromPack.X && item.Y == fromPack.Y),
            "An equipped supply should use one sidearm slot and make backpack room for displaced gear.");
        Require(Inventory.TestEquip(player, payload, 1, fromSlot: 4) &&
            player.weapons[1] != null && player.weapons[1].weaponEntry == rifle &&
            Inventory.DescribeEquipment(4) == dressing,
            "Moving a rifle and supply between equipment positions should preserve both items.");
    }
}

// Game and match doubles let the tests compile the production inventory types without Unity.
namespace UnityEngine
{
    public class Sprite { }
    public struct Vector3 { }
}

public class Actor
{
    public bool dead;
    internal Weapon[] weapons = new Weapon[EquipmentSlots.Count];
    internal Weapon activeWeapon;
    internal int activeWeaponSlot;
}
public class GameManager { public static object instance = new object(); }
internal static class LocalPlayer { internal static Actor actor = new Actor(); }
internal class Weapon
{
    internal WeaponManager.WeaponEntry weaponEntry;
    internal int slot;
    internal Inventory.Ammo Ammo;
    internal bool IsToggleable() { return false; }
}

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
    internal sealed class InventoryItem
    {
        internal bool Consumed;
        internal void Consume() { Consumed = true; }
    }

    internal static partial class Inventory
    {
        internal sealed class Ammo
        {
            internal static Ammo Read(Weapon weapon) { return weapon.Ammo; }
        }
        private static readonly InventoryGrid Backpack = new InventoryGrid();
        internal static InventoryGrid TestBackpack { get { return Backpack; } }
        internal static bool CanDrop;
        internal static int Published;
        internal static object Enabled = new object();
        internal static bool On = true;
        internal static bool UseFootprints = true;
        internal static bool TestEquip(Actor player, InventoryEntry item, int slot, InventoryItem ground = null, int fromSlot = -1)
        {
            return EquipLoot(player, item, ground, slot, fromSlot);
        }
        private static Weapon WeaponAt(Actor actor, int slot)
        {
            return slot >= 0 && slot < actor.weapons.Length ? actor.weapons[slot] : null;
        }
        private static void RemoveFromSlot(Actor actor, int slot, Weapon weapon)
        {
            if (actor.activeWeapon == weapon) { actor.activeWeapon = null; }
            actor.weapons[slot] = null;
        }
        private static bool InVicinity(Actor actor, InventoryItem item) { return !item.Consumed; }
        private static InventoryItem PrepareSwapDrop(Actor actor, InventoryItem source, InventoryEntry item)
        {
            return CanDrop ? new InventoryItem() : null;
        }
        private static Weapon PrepareEquipped(Actor actor, int slot, WeaponManager.WeaponEntry weapon, Weapon held, Ammo ammo)
        {
            return new Weapon { weaponEntry = weapon, slot = slot, Ammo = ammo };
        }
        private static void PublishPlayerDrops(params InventoryItem[] items) { Published += items.Length; }
        private static void FinishEquipmentChange(Actor actor, int draw = -1)
        {
            if (draw < 0) { return; }
            actor.activeWeaponSlot = draw;
            actor.activeWeapon = actor.weapons[draw];
        }
        internal static bool StoreCustom(InventoryItemDefinition item, int quantity) { throw new NotSupportedException(); }
        internal static bool DropCustom(InventoryItemDefinition item, int quantity, UnityEngine.Vector3 position) { throw new NotSupportedException(); }
        internal static int CountCustom(InventoryItemDefinition item) { throw new NotSupportedException(); }
        internal static bool TakeCustom(InventoryItemDefinition item, int quantity) { throw new NotSupportedException(); }
    }
}
