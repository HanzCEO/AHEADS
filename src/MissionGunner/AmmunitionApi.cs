using System;
using System.Collections.Generic;

namespace MissionGunner
{
    /// <summary>Compatible ammunition and reserve access for Mission Gunner add-ons on the game thread.</summary>
    public static class AmmunitionApi
    {
        private static readonly Dictionary<WeaponManager.WeaponEntry, Dictionary<int, string>> AmmoTypes =
            new Dictionary<WeaponManager.WeaponEntry, Dictionary<int, string>>();

        public static bool IsActive { get { return Ammunition.On; } }

        /// <summary>
        /// Registers a namespaced ammo type for an entry once it is loaded. Index -1 is the
        /// primary weapon; other indices match Weapon.GetSubWeapon. Duplicate registrations keep
        /// the first type.
        /// </summary>
        public static bool RegisterAmmoType(WeaponManager.WeaponEntry entry, string ammoTypeId, int subWeaponIndex = -1)
        {
            if (entry == null) { throw new ArgumentNullException("entry"); }
            if (string.IsNullOrWhiteSpace(ammoTypeId) || ammoTypeId.IndexOf('.') <= 0 ||
                ammoTypeId.EndsWith(".", StringComparison.Ordinal))
            {
                throw new ArgumentException("Use a namespaced ammo type such as example.armory.556.", "ammoTypeId");
            }
            if (subWeaponIndex < -1) { throw new ArgumentOutOfRangeException("subWeaponIndex"); }

            Dictionary<int, string> types;
            if (!AmmoTypes.TryGetValue(entry, out types))
            {
                types = new Dictionary<int, string>();
                AmmoTypes.Add(entry, types);
            }
            if (types.ContainsKey(subWeaponIndex)) { return false; }
            types.Add(subWeaponIndex, ammoTypeId);
            return true;
        }

        public static string GetAmmoType(Weapon part)
        {
            if (part == null) { return null; }
            var parent = part.parentWeapon;
            var root = parent != null ? parent : part;
            int index = parent != null ? parent.alternativeWeapons.IndexOf(part) : -1;
            string type;
            Dictionary<int, string> types;
            return (parent == null || index >= 0) && root.weaponEntry != null &&
                AmmoTypes.TryGetValue(root.weaponEntry, out types) && types.TryGetValue(index, out type) ? type : null;
        }

        /// <summary>The number of rounds a living user's weapon can accept into reserve.</summary>
        public static int ReserveRoom(Weapon part)
        {
            return CanSupply(part) ? Ammunition.ReserveRoom(part) : 0;
        }

        /// <summary>Supplies all rounds to a compatible weapon. Returns false if the whole amount cannot fit.</summary>
        public static bool TrySupplyRounds(Weapon part, string ammoTypeId, int rounds)
        {
            return rounds > 0 && !string.IsNullOrEmpty(ammoTypeId) && CanSupply(part) &&
                string.Equals(GetAmmoType(part), ammoTypeId, StringComparison.Ordinal) &&
                Ammunition.ReserveRoom(part) >= rounds && Ammunition.Supply(part, rounds) == rounds;
        }

        private static bool CanSupply(Weapon part)
        {
            return IsActive && part != null && part.user != null && !part.user.dead;
        }
    }
}
