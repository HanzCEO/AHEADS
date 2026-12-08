using System.Collections.Generic;

namespace MissionGunner
{
    internal static partial class Inventory
    {
        private static readonly InventoryEntry[] EquippedSupplies = new InventoryEntry[EquipmentSlots.Count];
        private static Actor _supplyOwner;

        private static InventoryEntry EquippedSupply(Actor player, int slot)
        {
            return player == _supplyOwner && slot >= 0 && slot < EquippedSupplies.Length
                ? EquippedSupplies[slot] : null;
        }

        private static void SetEquippedSupply(Actor player, int slot, InventoryEntry item)
        {
            if (_supplyOwner != player)
            {
                ClearEquippedSupplies();
                _supplyOwner = player;
            }
            EquippedSupplies[slot] = item;
        }

        private static void ClearEquippedSupplies()
        {
            System.Array.Clear(EquippedSupplies, 0, EquippedSupplies.Length);
            _supplyOwner = null;
        }

        private static InventoryItemDefinition EquipmentDefinition(Actor player, int slot)
        {
            var weapon = WeaponAt(player, slot);
            if (weapon != null) { return InventoryApi.DescribeWeapon(weapon.weaponEntry); }
            var supply = EquippedSupply(player, slot);
            return supply != null ? supply.Item : null;
        }

        internal static InventoryItemDefinition DescribeEquipment(int slot)
        {
            return EquipmentDefinition(LocalPlayer.actor, slot);
        }

        private static InventoryEntry ReadEquipment(Actor player, int slot)
        {
            var weapon = WeaponAt(player, slot);
            return weapon != null ? new InventoryEntry { Weapon = weapon.weaponEntry, Ammo = Ammo.Read(weapon) }
                : EquippedSupply(player, slot);
        }

        private static int EquipmentMask(Actor player, InventoryItemDefinition definition, int slot)
        {
            return player != null && player.weapons != null ? EquipmentSlots.Mask(definition, slot, player.weapons.Length) : 0;
        }

        private static int AutomaticSlot(Actor player, InventoryEntry item)
        {
            int occupied = 0;
            int count = System.Math.Min(player.weapons.Length, EquipmentSlots.Count);
            for (int i = 0; i < count; i++)
            {
                occupied |= EquipmentMask(player, EquipmentDefinition(player, i), i);
            }

            var definition = item.Definition;
            int preferred = item.Weapon == null ? EquipmentSlots.FirstGear :
                item.Weapon.slot == WeaponManager.WeaponSlot.Primary ? 0 :
                item.Weapon.slot == WeaponManager.WeaponSlot.Secondary ? 1 :
                item.Weapon.slot == WeaponManager.WeaponSlot.LargeGear ? 3 : EquipmentSlots.FirstGear;
            if (preferred >= count) { preferred = 0; }
            if ((EquipmentMask(player, definition, preferred) & occupied) == 0) { return preferred; }

            // Try the rest of the gear row first for gear, then any other vacant compatible space.
            int first = preferred >= EquipmentSlots.FirstGear ? EquipmentSlots.FirstGear : 0;
            for (int i = 0; i < count; i++)
            {
                int slot = (first + i) % count;
                if ((EquipmentMask(player, definition, slot) & occupied) == 0) { return slot; }
            }
            return preferred;
        }

        private struct EquippedItem
        {
            internal int Slot;
            internal Weapon Weapon;
            internal InventoryEntry Supply;

            internal void Detach(Actor player, bool preserve)
            {
                if (Weapon == null) { SetEquippedSupply(player, Slot, null); }
                else if (preserve) { player.weapons[Slot] = null; }
                else { RemoveFromSlot(player, Slot, Weapon); }
            }

            internal void Attach(Actor player, int slot)
            {
                if (Weapon == null) { SetEquippedSupply(player, slot, Supply); }
                else
                {
                    player.weapons[slot] = Weapon;
                    Weapon.slot = slot;
                    if (player.activeWeapon == Weapon) { player.activeWeaponSlot = slot; }
                }
            }
        }

        private static EquippedItem EquipmentAt(Actor player, int slot)
        {
            return new EquippedItem { Slot = slot, Weapon = WeaponAt(player, slot), Supply = EquippedSupply(player, slot) };
        }

        private static bool EquipLoot(Actor player, InventoryEntry payload, InventoryItem source = null,
            int targetSlot = -1, int fromSlot = -1, bool draw = false)
        {
            if (payload == null || payload.Definition == null || player.weapons == null || player.weapons.Length == 0)
            {
                return false;
            }

            bool fromBackpack = fromSlot < 0 && source == null;
            int backpackIndex = fromBackpack ? Backpack.Entries.IndexOf(payload) : -1;
            if ((fromBackpack && backpackIndex < 0) || (source != null && !InVicinity(player, source))) { return false; }
            int slot = targetSlot >= 0 ? targetSlot : AutomaticSlot(player, payload);
            int incoming = EquipmentMask(player, payload.Definition, slot);
            if (incoming == 0 || slot == fromSlot) { return false; }

            var original = EquipmentAt(player, fromSlot);
            if (fromSlot >= 0 && original.Weapon == null && original.Supply != payload) { return false; }

            var displaced = new List<EquippedItem>(3);
            int remaining = incoming;
            for (int i = 0; i < System.Math.Min(player.weapons.Length, EquipmentSlots.Count); i++)
            {
                if (i == fromSlot) { continue; }
                int mask = EquipmentMask(player, EquipmentDefinition(player, i), i);
                if ((mask & incoming) != 0) { displaced.Add(EquipmentAt(player, i)); }
                else { remaining |= mask; }
            }
            // When moving equipped items, exchange the first displaced item that fits the old slot.
            int exchanged = -1;
            if (fromSlot >= 0)
            {
                foreach (var item in displaced)
                {
                    int mask = EquipmentMask(player, EquipmentDefinition(player, item.Slot), fromSlot);
                    if ((mask & remaining) != 0) { continue; }
                    exchanged = item.Slot;
                    break;
                }
            }

            var stowed = new List<InventoryEntry>(3);
            var dropped = new List<InventoryItem>(3);
            bool committed = false;
            if (fromBackpack) { Backpack.Entries.RemoveAt(backpackIndex); }
            try
            {
                foreach (var item in displaced)
                {
                    if (item.Slot == exchanged) { continue; }
                    var entry = ReadEquipment(player, item.Slot);
                    if (entry == null || entry.Definition == null) { return false; }
                    if ((fromBackpack && Backpack.TryAddAt(entry, payload.X, payload.Y, payload.Rotated)) ||
                        Backpack.TryAdd(entry)) { stowed.Add(entry); }
                    else
                    {
                        var drop = PrepareSwapDrop(player, source, entry);
                        if (drop == null) { return false; }
                        dropped.Add(drop);
                    }
                }

                var weapon = original.Weapon;
                if (fromSlot < 0 && payload.Weapon != null)
                {
                    weapon = PrepareEquipped(player, slot, payload.Weapon, WeaponAt(player, slot), payload.Ammo);
                    if (weapon == null) { return false; }
                }

                bool drawIncoming = weapon != null && !weapon.IsToggleable() &&
                    (draw || player.activeWeapon == null || displaced.Exists(item =>
                        item.Weapon == player.activeWeapon && item.Slot != exchanged));
                if (fromSlot >= 0) { original.Detach(player, true); }
                foreach (var item in displaced) { item.Detach(player, item.Slot == exchanged); }
                var received = new EquippedItem { Weapon = weapon, Supply = payload };
                received.Attach(player, slot);
                foreach (var item in displaced)
                {
                    if (item.Slot == exchanged) { item.Attach(player, fromSlot); }
                }
                if (source != null) { source.Consume(); }
                if (dropped.Count > 0) { PublishPlayerDrops(dropped.ToArray()); }
                committed = true;
                FinishEquipmentChange(player, drawIncoming && player.activeWeapon != weapon ? slot : -1);
                return true;
            }
            finally
            {
                if (!committed)
                {
                    foreach (var entry in stowed) { Backpack.Entries.Remove(entry); }
                    foreach (var drop in dropped) { drop.Consume(); }
                    if (fromBackpack) { Backpack.Entries.Insert(backpackIndex, payload); }
                }
            }
        }
    }
}
