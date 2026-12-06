using System;
using System.Collections.Generic;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>A custom item type shared by all stacks of that item.</summary>
    public sealed class InventoryItemDefinition
    {
        public string Id { get; private set; }
        public string Name { get; private set; }
        public string Category { get; private set; }
        public int Width { get; private set; }
        public int Height { get; private set; }
        public int MaxStack { get; private set; }
        public Sprite Icon { get; private set; }
        internal Func<Actor, bool> OnUse { get; private set; }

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
            MaxStack = maxStack;
            Icon = icon;
            OnUse = onUse;
        }
    }

    /// <summary>Registration and local-player inventory access for Mission Gunner add-ons.</summary>
    public static class InventoryApi
    {
        private static readonly Dictionary<string, InventoryItemDefinition> Definitions =
            new Dictionary<string, InventoryItemDefinition>(StringComparer.Ordinal);

        public static bool IsActive { get { return Inventory.Enabled != null && Inventory.On; } }

        /// <summary>Registers a definition for this game session. A duplicate ID keeps its original definition.</summary>
        public static bool Register(InventoryItemDefinition definition)
        {
            if (definition == null) { throw new ArgumentNullException("definition"); }
            if (Definitions.ContainsKey(definition.Id)) { return false; }
            Definitions.Add(definition.Id, definition);
            return true;
        }

        public static InventoryItemDefinition Find(string id)
        {
            InventoryItemDefinition item;
            return id != null && Definitions.TryGetValue(id, out item) ? item : null;
        }

        /// <summary>Adds the full quantity to the living local player's backpack if it fits.</summary>
        public static bool TryGive(string id, int quantity = 1)
        {
            var player = LocalPlayer.actor;
            var item = Find(id);
            return IsActive && player != null && !player.dead && ValidQuantity(item, quantity) &&
                Inventory.StoreCustom(item, quantity);
        }

        /// <summary>Drops one stack on the ground below a world position during a match.</summary>
        public static bool TrySpawn(string id, Vector3 position, int quantity = 1)
        {
            var item = Find(id);
            return IsActive && GameManager.instance != null && ValidQuantity(item, quantity) &&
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

        private static bool ValidQuantity(InventoryItemDefinition item, int quantity)
        {
            return item != null && quantity > 0 && quantity <= item.MaxStack;
        }
    }
}
