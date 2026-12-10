using System.Collections.Generic;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// What a bot carries besides its weapons.
    ///
    /// A bot's kit used to be exactly its five slots. A body was worth one rifle and nothing else,
    /// and the AI had nothing to fall back on between resupply crates. Each bot now leaves with a
    /// dressing or two and one spare magazine for its primary, all of it carried as loot. A magazine
    /// is an item here as much as a dressing is, so a body is worth searching.
    ///
    /// The kit is keyed by the actor and handed to <see cref="Inventory.CaptureDeath"/> when the bot
    /// dies, which reads it before the game destroys the actor. An actor that is removed from play
    /// without dying, a silent kill, keeps nothing either.
    ///
    /// The kit is rolled whether or not the inventory feature is on, because a dressing in a bot's
    /// pocket is also what it puts on a casualty it went back for. With the inventory off nobody
    /// reads the rest of it.
    /// </summary>
    internal static class BotKit
    {
        private static readonly Dictionary<Actor, List<InventoryEntry>> Kits =
            new Dictionary<Actor, List<InventoryEntry>>();

        /// <summary>Rolls a bot's kit. Called from the actor spawn postfix, once per spawn.</summary>
        internal static void OnSpawn(Actor actor)
        {
            if (actor == null) { return; }
            Kits.Remove(actor);
            if (!actor.aiControlled || actor.weapons == null) { return; }

            int dressings = Random.value < 0.55f ? 1 : 2;
            var items = new List<InventoryEntry>(dressings + 1);
            for (int i = 0; i < dressings; i++)
            {
                items.Add(new InventoryEntry { Item = Inventory.FieldDressing });
            }

            // One whole spare magazine for the primary, carried rather than folded into the weapon's
            // reserve. It drops with the body and is worth picking up. The primary is slot zero,
            // which is where the game puts it.
            if (actor.weapons.Length > 0)
            {
                var primary = actor.weapons[0];
                if (primary != null && primary.weaponEntry != null && Magazines.Supports(primary.weaponEntry))
                {
                    var magazine = Magazines.Definition(primary.weaponEntry);
                    if (magazine != null) { items.Add(new InventoryEntry { Item = magazine }); }
                }
            }

            Kits.Add(actor, items);
        }

        /// <summary>Takes a bot's kit, leaving nothing behind for the next spawn of the same actor.</summary>
        internal static List<InventoryEntry> Take(Actor actor)
        {
            if (actor == null) { return null; }
            List<InventoryEntry> items;
            if (!Kits.TryGetValue(actor, out items)) { return null; }
            Kits.Remove(actor);
            return items.Count > 0 ? items : null;
        }

        /// <summary>Whether this bot still carries a field dressing it could put on a casualty.</summary>
        internal static bool HasDressing(Actor actor)
        {
            List<InventoryEntry> items;
            return Dressing(actor, out items) >= 0;
        }

        /// <summary>
        /// Spends one of the bot's own dressings on someone else. The kit is what the body would
        /// drop, so a bot that saves a squadmate carries that much less afterwards.
        /// </summary>
        internal static bool TakeDressing(Actor actor)
        {
            List<InventoryEntry> items;
            int index = Dressing(actor, out items);
            if (index < 0) { return false; }
            items.RemoveAt(index);
            return true;
        }

        private static int Dressing(Actor actor, out List<InventoryEntry> items)
        {
            items = null;
            if (actor == null || !Kits.TryGetValue(actor, out items)) { return -1; }
            for (int i = 0; i < items.Count; i++)
            {
                var entry = items[i];
                if (entry != null && entry.Item == Inventory.FieldDressing) { return i; }
            }
            return -1;
        }

        internal static void Forget(Actor actor)
        {
            if (actor != null) { Kits.Remove(actor); }
        }

        internal static void Reset()
        {
            Kits.Clear();
        }
    }
}
