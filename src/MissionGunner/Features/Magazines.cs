using System.Collections.Generic;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// One spare magazine as an item, the way an extraction shooter treats it.
    ///
    /// The identity of a magazine is the weapon entry it was issued for. Two weapons share a
    /// magazine only when they share the entry, which means a magazine only ever fits the weapon it
    /// was picked for. That is what makes it work with modded weapons. Nothing here knows about
    /// factions, eras, calibres or vanilla weapon names. The round count comes from the
    /// <see cref="Weapon.Configuration"/> on the prefab the mod shipped.
    ///
    /// A magazine is also a backpack item. A kit that no longer matches the weapon in the hands is
    /// therefore not lost. It sits in the bag and can be used later, or looted from a body.
    /// </summary>
    internal static class Magazines
    {
        internal const string Category = "Magazines";

        private static readonly Dictionary<WeaponManager.WeaponEntry, InventoryItemDefinition> Definitions =
            new Dictionary<WeaponManager.WeaponEntry, InventoryItemDefinition>();

        /// <summary>The prefab weapon behind an entry, or null when the entry has no usable prefab.</summary>
        internal static Weapon Prefab(WeaponManager.WeaponEntry entry)
        {
            if (entry == null || entry.prefab == null) { return null; }
            return entry.prefab.GetComponent<Weapon>();
        }

        /// <summary>
        /// Whether a magazine makes sense for this entry. The test is the weapon's own configuration,
        /// not its slot. A modded carbine, battle rifle or machine pistol is treated like any other
        /// magazine-fed weapon, while a single-shot launcher, a belt-fed turret, a throwable, a melee
        /// weapon and a toggleable tool are left alone.
        /// </summary>
        internal static bool Supports(WeaponManager.WeaponEntry entry)
        {
            var weapon = Prefab(entry);
            if (weapon == null || weapon.configuration == null) { return false; }
            var config = weapon.configuration;
            // One round or none in the magazine, an infinite reserve, or no reserve at all. There is
            // no magazine to hand over, and the game itself refuses to resupply these.
            if (config.ammo <= 1 || config.ammo < 0 || config.spareAmmo <= 0) { return false; }
            if (weapon is ThrowableWeapon || weapon is MeleeWeapon || weapon is ShellLoadedWeapon) { return false; }
            return !weapon.IsMountedWeapon() && !weapon.IsToggleable();
        }

        internal static int Capacity(WeaponManager.WeaponEntry entry)
        {
            var weapon = Prefab(entry);
            return weapon != null && weapon.configuration != null ? Mathf.Max(1, weapon.configuration.ammo) : 0;
        }

        /// <summary>The item definition for one magazine of this weapon. Cached per entry.</summary>
        internal static InventoryItemDefinition Definition(WeaponManager.WeaponEntry entry)
        {
            if (!Supports(entry)) { return null; }
            InventoryItemDefinition definition;
            if (Definitions.TryGetValue(entry, out definition)) { return definition; }

            definition = new InventoryItemDefinition(
                "local.missiongunner.magazine." + entry.nameHash.ToString("X8"),
                NameOf(entry) + " magazine", Category, 1, 1,
                icon: Ammunition.MagazineSprite(),
                onUse: player => Use(player, entry));
            Definitions.Add(entry, definition);
            return definition;
        }

        /// <summary>
        /// Whether an item is a magazine. The category is the mark, so the answer survives a reset
        /// that drops the cached definitions while an item is still lying on the ground.
        /// </summary>
        internal static bool IsMagazine(InventoryItemDefinition item)
        {
            return item != null && item.Category == Category;
        }

        private static string NameOf(WeaponManager.WeaponEntry entry)
        {
            return string.IsNullOrEmpty(entry.name) ? "Weapon" : entry.name;
        }

        /// <summary>The equipped weapon that takes this magazine, in slot order, or null.</summary>
        internal static Weapon Equipped(Actor player, WeaponManager.WeaponEntry entry)
        {
            if (player == null || player.weapons == null || entry == null) { return null; }
            foreach (var weapon in player.weapons)
            {
                if (weapon != null && weapon.weaponEntry == entry) { return weapon; }
            }
            return null;
        }

        /// <summary>
        /// Uses one magazine item. A full magazine goes into the matching weapon's reserve. The item
        /// is spent. False leaves the item in the bag.
        /// </summary>
        internal static bool Use(Actor player, WeaponManager.WeaponEntry entry)
        {
            var weapon = Equipped(player, entry);
            if (weapon == null) { return false; }
            return Ammunition.AddMagazine(weapon, Capacity(entry)) > 0;
        }

        internal static void Reset()
        {
            Definitions.Clear();
        }
    }
}
