using System.Collections.Generic;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// What a bot carries besides its weapons.
    ///
    /// A bot's kit used to be exactly its five slots. A body was worth one rifle and nothing else,
    /// and the AI had nothing to fall back on between resupply crates. Each bot now leaves with a
    /// dressing or two and one spare magazine in its primary, both of which travel with the body.
    /// The magazine is already part of the weapon's reserve and drops with the weapon. The dressings
    /// are laid out beside it.
    ///
    /// The kit is keyed by the actor and handed to <see cref="Inventory.CaptureDeath"/> when the bot
    /// dies, which reads it before the game destroys the actor. An actor that is removed from play
    /// without dying, a silent kill, keeps nothing either.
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
            if (!Inventory.On || !actor.aiControlled || actor.weapons == null) { return; }

            int dressings = Random.value < 0.55f ? 1 : 2;
            var items = new List<InventoryEntry>(dressings);
            for (int i = 0; i < dressings; i++)
            {
                items.Add(new InventoryEntry { Item = Inventory.FieldDressing });
            }
            Kits.Add(actor, items);

            // One whole spare magazine in the primary, drawn by the magazine HUD and dropped with
            // the rifle. The primary is slot zero, which is where the game puts it.
            if (actor.weapons.Length == 0) { return; }
            var primary = actor.weapons[0];
            if (primary == null || primary.weaponEntry == null) { return; }
            if (!Magazines.Supports(primary.weaponEntry)) { return; }
            Ammunition.AddMagazine(primary, Magazines.Capacity(primary.weaponEntry));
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
