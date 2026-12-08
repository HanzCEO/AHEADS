using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>The identity and footprint shared by all copies of an item.</summary>
    public sealed class InventoryItemDefinition
    {
        public string Id { get; private set; }
        public string Name { get; private set; }
        public string Category { get; private set; }
        public int Width { get; private set; }
        public int Height { get; private set; }
        /// <summary>Reports one item per entry. Retained for compatibility with add-ons.</summary>
        public int MaxStack { get { return 1; } }
        public Sprite Icon { get; private set; }
        public WeaponManager.WeaponEntry NativeWeapon { get; private set; }
        internal Func<Actor, bool> OnUse { get; private set; }
        private readonly string[] _footprint;

        internal InventoryItemDefinition(string id, WeaponManager.WeaponEntry weapon)
            : this(id, string.IsNullOrWhiteSpace(weapon.name) ? "Weapon" : weapon.name, weapon.slot.ToString(),
                  InventoryEntry.WeaponWidth(weapon), InventoryEntry.WeaponHeight(weapon), icon: weapon.uiSprite)
        {
            NativeWeapon = weapon;
        }

        /// <param name="maxStack">Legacy argument retained for compatibility. Items occupy separate entries.</param>
        /// <param name="onUse">Runs on the game thread. Return true to consume one unit.</param>
        public InventoryItemDefinition(string id, string name, string category, int width, int height,
            int maxStack = 1, Sprite icon = null, Func<Actor, bool> onUse = null)
        {
            if (string.IsNullOrWhiteSpace(id) || id.IndexOf('.') <= 0 || id.EndsWith(".", StringComparison.Ordinal))
            {
                throw new ArgumentException("Use a namespaced ID such as example.mod.bandage.", "id");
            }
            if (string.IsNullOrWhiteSpace(name)) { throw new ArgumentException("An item name is required.", "name"); }
            if (width < 1 || width > 6) { throw new ArgumentOutOfRangeException("width"); }
            if (height < 1 || height > 6) { throw new ArgumentOutOfRangeException("height"); }
            if (maxStack < 1 || maxStack > 9999) { throw new ArgumentOutOfRangeException("maxStack"); }

            Id = id;
            Name = name;
            Category = string.IsNullOrWhiteSpace(category) ? "Supplies" : category;
            Width = width;
            Height = height;
            Icon = icon;
            OnUse = onUse;
        }

        /// <summary>Defines an irregular footprint with rows of '#' (occupied) and '.' (empty).</summary>
        public InventoryItemDefinition(string id, string name, string category, string[] footprint,
            int maxStack = 1, Sprite icon = null, Func<Actor, bool> onUse = null)
            : this(id, name, category, FootprintWidth(footprint), footprint.Length, maxStack, icon, onUse)
        {
            var rows = (string[])footprint.Clone();
            bool left = false;
            bool right = false;
            foreach (string row in rows)
            {
                if (row == null || row.Length != Width || row.Trim('#', '.').Length != 0 ||
                    row.IndexOf('#') < 0)
                {
                    throw new ArgumentException("Use equal-length footprint rows with at least one occupied cell per row.", "footprint");
                }
                left |= row[0] == '#';
                right |= row[Width - 1] == '#';
            }
            if (!left || !right)
            {
                throw new ArgumentException("Trim empty columns from the sides of the footprint.", "footprint");
            }
            _footprint = rows;
        }

        public bool OccupiesCell(int x, int y)
        {
            return x >= 0 && x < Width && y >= 0 && y < Height &&
                (_footprint == null || _footprint[y][x] == '#');
        }

        internal bool IsIrregular { get { return _footprint != null; } }

        private static int FootprintWidth(string[] footprint)
        {
            if (footprint == null || footprint.Length == 0 || string.IsNullOrEmpty(footprint[0]))
            {
                throw new ArgumentException("Provide at least one footprint row.", "footprint");
            }
            return footprint[0].Length;
        }
    }

    /// <summary>Registration and local-player inventory access for Mission Gunner add-ons.</summary>
    public static class InventoryApi
    {
        private static readonly Dictionary<string, InventoryItemDefinition> Definitions =
            new Dictionary<string, InventoryItemDefinition>(StringComparer.Ordinal);
        private static readonly ConditionalWeakTable<WeaponManager.WeaponEntry, InventoryItemDefinition> Weapons =
            new ConditionalWeakTable<WeaponManager.WeaponEntry, InventoryItemDefinition>();
        private static int _nextWeapon;

        public static bool IsActive { get { return Inventory.Enabled != null && Inventory.On; } }

        /// <summary>Registers a definition for this game session. A duplicate ID keeps its original definition.</summary>
        public static bool Register(InventoryItemDefinition definition)
        {
            if (definition == null) { throw new ArgumentNullException("definition"); }
            if (definition.NativeWeapon != null) { return false; }
            if (Definitions.ContainsKey(definition.Id)) { return false; }
            Definitions.Add(definition.Id, definition);
            return true;
        }

        public static InventoryItemDefinition Find(string id)
        {
            InventoryItemDefinition item;
            return id != null && Definitions.TryGetValue(id, out item) ? item : null;
        }

        /// <summary>Gets the same metadata shape for a native weapon. Native IDs are session-local.</summary>
        public static InventoryItemDefinition DescribeWeapon(WeaponManager.WeaponEntry weapon)
        {
            return weapon != null ? Weapons.GetValue(weapon, CreateWeaponDefinition) : null;
        }

        /// <summary>Describes the weapon occupying a local player's equipment slot.</summary>
        public static InventoryItemDefinition DescribeEquipped(int slot)
        {
            return IsActive ? DescribeWeapon(Inventory.EquippedEntry(slot)) : null;
        }

        private static InventoryItemDefinition CreateWeaponDefinition(WeaponManager.WeaponEntry weapon)
        {
            return new InventoryItemDefinition("ravenfield.weapon." + System.Threading.Interlocked.Increment(ref _nextWeapon), weapon);
        }

        /// <summary>Adds separate items to the living local player's backpack if all of them fit.</summary>
        public static bool TryGive(string id, int quantity = 1)
        {
            var player = LocalPlayer.actor;
            var item = Find(id);
            return IsActive && player != null && !player.dead && item != null && quantity > 0 &&
                Inventory.StoreCustom(item, quantity);
        }

        /// <summary>Drops separate items on the ground below a world position during a match.</summary>
        public static bool TrySpawn(string id, Vector3 position, int quantity = 1)
        {
            var item = Find(id);
            return IsActive && GameManager.instance != null && item != null && quantity > 0 &&
                Inventory.DropCustom(item, quantity, position);
        }

        public static int Count(string id)
        {
            return IsActive ? Inventory.CountCustom(Find(id)) : 0;
        }

        /// <summary>Removes the full quantity, or returns false without changing the backpack.</summary>
        public static bool TryTake(string id, int quantity = 1)
        {
            var player = LocalPlayer.actor;
            var item = Find(id);
            return IsActive && player != null && !player.dead && item != null && quantity > 0 &&
                Inventory.TakeCustom(item, quantity);
        }
    }
}
