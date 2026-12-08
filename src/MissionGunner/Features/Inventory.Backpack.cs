using System;
using System.Collections.Generic;
using UnityEngine;

namespace MissionGunner
{
    internal static partial class Inventory
    {
        internal const string BackpackKeyId = "backpackKey";
        internal const int DefaultBackpackKey = 9; // T in the existing key dropdown.
        internal const string FootprintsId = "backpackFootprints";
        private static readonly InventoryGrid Backpack = new InventoryGrid();
        private static FpsActorController _backpackController;
        private static bool _savedBackpackCursor;
        private static int _cancelBackpackFrame = -1;
        private static bool _usingBackpackItem;
        private static bool? _useFootprints;

        internal static bool BackpackOpen { get { return _backpackController != null; } }
        internal static bool BackpackClosedThisFrame { get { return _cancelBackpackFrame == Time.frameCount; } }
        internal static bool UseFootprints
        {
            get
            {
                // Every item in a match uses the same layout, including supplies created by add-ons.
                if (!_useFootprints.HasValue && Enabled != null && On && GameManager.instance != null)
                {
                    _useFootprints = Mutators.Bool(Mutators.Feature.Inventory, FootprintsId, true);
                }
                return _useFootprints ?? true;
            }
        }

        private static readonly InventoryItemDefinition FieldDressing = new InventoryItemDefinition(
            "local.missiongunner.field-dressing", "Field dressing", "Medical", 1, 1, 3, onUse: player =>
            {
                bool treated = Injuries.Treat(player);
                if (player.health >= player.maxHealth) { return treated; }
                player.SetHealth(Mathf.Min(player.health + 25f, player.maxHealth));
                return true;
            });

        internal static bool SpendDressing() { return InventoryApi.IsActive && TakeCustom(FieldDressing, 1); }

        internal static void RegisterBuiltInItems()
        {
            InventoryApi.Register(FieldDressing);
        }

        private static int BackpackKeyIndex
        {
            get
            {
                return Mathf.Clamp(Mutators.Dropdown(Mutators.Feature.Inventory, BackpackKeyId, DefaultBackpackKey),
                    0, KeyValues.Length - 1);
            }
        }

        private static void TickBackpack()
        {
            var player = LocalPlayer.actor;
            var controller = LocalPlayer.controller;
            HudScreen screen = HudLayers.Foreground;
            if (!CanAct(player) || (_backpackController != null && (controller != _backpackController ||
                _backpackView == null || _backpackView.Overlay.Root == null)) ||
                (screen != HudScreen.Gameplay && screen != HudScreen.Inventory && screen != HudScreen.CommandPalette))
            {
                CloseBackpack();
                return;
            }

            bool pressed = Application.isFocused && Input.GetKeyDown(KeyValues[BackpackKeyIndex]);
            if (_backpackController != null)
            {
                if (KeyValues[BackpackKeyIndex] == KeyCode.R && _backpackView.Dragging) { pressed = false; }
                if (Input.GetKeyDown(KeyCode.Escape) || pressed)
                {
                    _cancelBackpackFrame = Time.frameCount;
                    CloseBackpack();
                }
                else { RefreshBackpackView(player); }
                return;
            }

            if (!pressed) { return; }
            if (screen == HudScreen.CommandPalette) { Lltb.CloseCommandMenu(); }
            if (controller.IsCursorFree()) { return; }
            OpenBackpackView();
            _backpackController = controller;
            _savedBackpackCursor = controller.unlockCursorRavenscriptOverride;
            controller.unlockCursorRavenscriptOverride = true;
            _nextVicinityScan = 0f;
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
            RefreshBackpackView(player);
        }

        internal static bool CancelBackpackFromPause()
        {
            if (_cancelBackpackFrame == Time.frameCount) { return true; }
            if (_backpackController == null) { return false; }
            _cancelBackpackFrame = Time.frameCount;
            CloseBackpack();
            return true;
        }

        internal static void CloseBackpack()
        {
            ReleaseBackpackCursor();
            HideBackpackView();
        }

        private static void ReleaseBackpackCursor()
        {
            if (_backpackController != null)
            {
                _backpackController.unlockCursorRavenscriptOverride = _savedBackpackCursor;
            }
            _backpackController = null;
        }

        internal static bool StoreCustom(InventoryItemDefinition item, int quantity)
        {
            return Backpack.TryAdd(new InventoryStack { Item = item, Quantity = quantity });
        }

        internal static int CountCustom(InventoryItemDefinition item)
        {
            int total = 0;
            if (item != null)
            {
                foreach (var stack in Backpack.Stacks)
                {
                    if (stack.Item == item) { total += stack.Quantity; }
                }
            }
            return total;
        }

        internal static bool TakeCustom(InventoryItemDefinition item, int quantity)
        {
            if (_usingBackpackItem || CountCustom(item) < quantity) { return false; }
            for (int i = Backpack.Stacks.Count - 1; i >= 0 && quantity > 0; i--)
            {
                var stack = Backpack.Stacks[i];
                if (stack.Item != item) { continue; }
                int taken = Mathf.Min(stack.Quantity, quantity);
                stack.Quantity -= taken;
                quantity -= taken;
                if (stack.Quantity == 0) { Backpack.Stacks.RemoveAt(i); }
            }
            return true;
        }

        internal static bool DropCustom(InventoryItemDefinition item, int quantity, Vector3 position)
        {
            RaycastHit support;
            return Ground(position, position.y, null, out support) &&
                PublishDrop(CreateDrop(new InventoryStack { Item = item, Quantity = quantity }, support));
        }

        private static bool StoreGroundItem(InventoryItem item)
        {
            if (item == null || !item.Pickable()) { return false; }
            var stack = GroundStack(item);
            if (!Backpack.TryAdd(stack))
            {
                return false;
            }
            item.Consume();
            return true;
        }

        private static bool StowEquipped(Actor player, int slot)
        {
            var weapon = WeaponAt(player, slot);
            if (weapon == null || weapon.weaponEntry == null || !Backpack.TryAdd(new InventoryStack
                { Weapon = weapon.weaponEntry, Ammo = Ammo.Read(weapon) })) { return false; }
            RemoveEquipped(player, slot, weapon);
            return true;
        }

        private static void RemoveEquipped(Actor player, int slot, Weapon weapon)
        {
            RemoveFromSlot(player, slot, weapon);
            FinishEquipmentChange(player);
        }

        private static void RemoveFromSlot(Actor player, int slot, Weapon weapon)
        {
            if (player.activeWeapon == weapon)
            {
                try { player.HolsterActiveWeapon(); }
                catch (Exception e)
                {
                    player.activeWeapon = null;
                    MissionGunnerPlugin.Log.LogWarning("inventory: could not holster " + NameOf(weapon.weaponEntry) + ": " + e.Message);
                }
            }
            try { player.DropWeapon(slot); }
            catch (Exception e)
            {
                // Some custom weapons throw in Drop after the game has detached the instance.
                if (player.weaponImposterRenderers != null) { player.weaponImposterRenderers.Remove(weapon); }
                UnityEngine.Object.Destroy(weapon.gameObject);
                MissionGunnerPlugin.Log.LogWarning("inventory: could not detach " + NameOf(weapon.weaponEntry) + ": " + e.Message);
            }
            player.weapons[slot] = null;
        }

        private static void FinishEquipmentChange(Actor player, int drawSlot = -1)
        {
            try
            {
                SyncKitFlags(player);
                if (drawSlot >= 0) { player.SwitchWeapon(drawSlot); }
                else if (player.activeWeapon == null) { DrawNext(player); }
                if (IngameUI.instance != null) { IngameUI.OnScriptedWeaponChange(); }
            }
            catch (Exception e)
            {
                MissionGunnerPlugin.Log.LogWarning("inventory: could not refresh equipment: " + e.Message);
            }
        }

        private static Weapon WeaponAt(Actor player, int slot)
        {
            return player != null && player.weapons != null && slot >= 0 && slot < player.weapons.Length
                ? player.weapons[slot] : null;
        }

        internal static WeaponManager.WeaponEntry EquippedEntry(int slot)
        {
            var weapon = WeaponAt(LocalPlayer.actor, slot);
            return weapon != null ? weapon.weaponEntry : null;
        }

        private static InventoryStack GroundStack(InventoryItem item)
        {
            return new InventoryStack
            {
                Item = item.Definition, Quantity = item.Quantity, Weapon = item.Entry, Ammo = item.Ammo
            };
        }

        private static bool FitsEquipmentSlot(Actor player, WeaponManager.WeaponEntry entry, int slot)
        {
            if (entry == null || player.weapons == null || slot < 0 || slot >= player.weapons.Length) { return false; }
            switch (entry.slot)
            {
                case WeaponManager.WeaponSlot.Primary: return slot == 0;
                case WeaponManager.WeaponSlot.Secondary: return slot == 1;
                case WeaponManager.WeaponSlot.LargeGear: return slot == 3;
                default: return slot >= 2 && slot <= 4 && (slot != 4 || !IsLarge(WeaponAt(player, 3)));
            }
        }

        private static bool CanMoveEquipped(Actor player, Weapon weapon, int fromSlot, int toSlot)
        {
            if (weapon == null || fromSlot == toSlot || WeaponAt(player, fromSlot) != weapon ||
                !FitsEquipmentSlot(player, weapon.weaponEntry, toSlot)) { return false; }
            var other = WeaponAt(player, toSlot);
            return other == null || FitsEquipmentSlot(player, other.weaponEntry, fromSlot);
        }

        private static bool MoveEquipped(Actor player, Weapon weapon, int fromSlot, int toSlot)
        {
            if (!CanMoveEquipped(player, weapon, fromSlot, toSlot)) { return false; }
            var other = WeaponAt(player, toSlot);
            player.weapons[toSlot] = weapon;
            player.weapons[fromSlot] = other;
            weapon.slot = toSlot;
            if (other != null) { other.slot = fromSlot; }
            if (player.activeWeapon == weapon) { player.activeWeaponSlot = toSlot; }
            else if (other != null && player.activeWeapon == other) { player.activeWeaponSlot = fromSlot; }
            FinishEquipmentChange(player);
            return true;
        }

        private static bool DropFromInventory(Actor player, InventoryStack stack)
        {
            var item = PreparePlayerDrop(player, player.transform.forward.ToGround(), stack);
            if (item == null) { return false; }
            PublishPlayerDrops(item);
            return true;
        }

        private static bool UseBackpackItem(Actor player, InventoryStack stack)
        {
            if (_usingBackpackItem || !Backpack.Stacks.Contains(stack)) { return false; }
            if (stack.Weapon != null)
            {
                return EquipLoot(player, stack);
            }
            if (stack.Item.OnUse == null) { return false; }
            _usingBackpackItem = true;
            try
            {
                if (!stack.Item.OnUse(player)) { return false; }
                if (--stack.Quantity == 0) { Backpack.Stacks.Remove(stack); }
                return true;
            }
            catch (Exception e)
            {
                MissionGunnerPlugin.Log.LogWarning("inventory item " + stack.Item.Id + ": " + e);
                return false;
            }
            finally
            {
                _usingBackpackItem = false;
            }
        }

        internal static void DropBackpackOnDeath(Actor actor, bool silent)
        {
            if (actor == null || actor != LocalPlayer.actor || !actor.dead) { return; }
            CloseBackpack();
            if (!silent && InventoryApi.IsActive)
            {
                Vector3 origin = actor.Position();
                for (int i = 0; i < Backpack.Stacks.Count; i++)
                {
                    var stack = Backpack.Stacks[i];
                    float angle = i * 2.4f;
                    Vector3 offset = new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle)) * 0.8f;
                    RaycastHit support;
                    if (Ground(ShortOfWalls(origin, origin + offset), origin.y, actor, out support) ||
                        Ground(origin, origin.y, actor, out support))
                    {
                        PublishPlayerDrops(CreateDrop(stack, support));
                    }
                }
            }
            Backpack.Stacks.Clear();
        }

        private static bool InVicinity(Actor player, InventoryItem item)
        {
            return item != null && item.Pickable() && Reachable(player, item.transform.position);
        }

        private static bool Reachable(Actor player, Vector3 point)
        {
            Vector3 from = player.CenterPosition();
            Vector3 delta = point - from;
            if (delta.sqrMagnitude > PickupRange * PickupRange) { return false; }
            return !PickupBlocked(player, new Ray(from, delta.normalized), delta.magnitude);
        }

        private static readonly List<InventoryItem> Vicinity = new List<InventoryItem>();
        private static float _nextVicinityScan;

        private static void ScanVicinity(Actor player)
        {
            Vicinity.Clear();
            foreach (var item in Items)
            {
                if (InVicinity(player, item)) { Vicinity.Add(item); }
            }
        }
    }
}
