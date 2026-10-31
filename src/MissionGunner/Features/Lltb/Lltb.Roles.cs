using System;
using System.Collections.Generic;
using UnityEngine;

namespace MissionGunner
{
    internal static partial class Lltb
    {
        private static List<SquadRole> RoleSetFor(SquadRole playerRole, int count)
        {
            var order = new[]
            {
                SquadRole.TeamLeader,
                SquadRole.Grenadier,
                SquadRole.AutomaticRifleman,
                SquadRole.Rifleman
            };

            var available = new List<SquadRole>();
            for (int i = 0; i < order.Length; i++)
            {
                if (order[i] != playerRole)
                {
                    available.Add(order[i]);
                }
            }

            if (available.Count == 0)
            {
                available.Add(playerRole);
            }

            var roles = new List<SquadRole>(count);
            for (int i = 0; i < count; i++)
            {
                roles.Add(available[i % available.Count]);
            }

            return roles;
        }

        private static SquadRole DetectRole(Actor actor)
        {
            if (actor == null || actor.weapons == null)
            {
                return SquadRole.Rifleman;
            }

            if (HasLeaderKit(actor))
            {
                return SquadRole.TeamLeader;
            }

            if (HasGrenadeLauncher(actor))
            {
                return SquadRole.Grenadier;
            }

            var primary = actor.weapons.Length > 0 ? actor.weapons[0] : null;
            if (primary == null || primary.weaponEntry == null)
            {
                return SquadRole.Rifleman;
            }

            var entry = primary.weaponEntry;
            entry.GenerateMainWeaponRole();

            if (HasTag(entry, "SUPPORT"))
            {
                return SquadRole.AutomaticRifleman;
            }

            if (primary.configuration != null && primary.configuration.auto &&
                (primary.configuration.ammo >= 45 || primary.configuration.spareAmmo >= 200))
            {
                return SquadRole.AutomaticRifleman;
            }

            return SquadRole.Rifleman;
        }

        /// <summary>
        /// Whether the loadout carries a grenade launcher anywhere. A launcher in a gear slot is as
        /// much a Grenadier choice as one in the primary slot, but a thrown grenade (role Grenade)
        /// only counts in the primary slot.
        /// </summary>
        private static bool HasGrenadeLauncher(Actor actor)
        {
            if (actor == null || actor.weapons == null)
            {
                return false;
            }

            for (int i = 0; i < actor.weapons.Length; i++)
            {
                var weapon = actor.weapons[i];
                if (weapon == null)
                {
                    continue;
                }

                var entry = weapon.weaponEntry;
                if (entry != null)
                {
                    entry.GenerateMainWeaponRole();
                    if (entry.mainRole == Weapon.WeaponRole.GrenadeLauncher)
                    {
                        return true;
                    }

                    if (i == 0 && entry.mainRole == Weapon.WeaponRole.Grenade)
                    {
                        return true;
                    }
                }

                if (HasGrenadeSubWeapon(weapon))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool HasLeaderKit(Actor actor)
        {
            if (actor == null || actor.weapons == null)
            {
                return false;
            }

            for (int i = 0; i < actor.weapons.Length; i++)
            {
                var weapon = actor.weapons[i];
                if (weapon == null)
                {
                    continue;
                }

                if (weapon is SquadLeaderKit)
                {
                    return true;
                }

                var entry = weapon.weaponEntry;
                if (entry != null && !string.IsNullOrEmpty(entry.name) &&
                    entry.name.IndexOf("leader kit", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static void EquipRole(Actor actor, SquadRole role)
        {
            if (actor == null || actor.dead || actor.IsSeated())
            {
                return;
            }

            var primary = FindPrimary(role);
            if (primary != null)
            {
                actor.EquipNewWeaponEntry(primary, 0, false);
            }

            actor.SwitchToFirstAvailableWeapon();
        }

        private static WeaponManager.WeaponEntry FindPrimary(SquadRole role)
        {
            var manager = WeaponManager.instance;
            if (manager == null || manager.allWeapons == null)
            {
                return null;
            }

            WeaponManager.WeaponEntry best = null;
            int bestScore = int.MinValue;

            for (int i = 0; i < manager.allWeapons.Count; i++)
            {
                var entry = manager.allWeapons[i];
                if (entry == null || entry.prefab == null || entry.hidden)
                {
                    continue;
                }

                if (entry.slot != WeaponManager.WeaponSlot.Primary)
                {
                    continue;
                }

                if (!entry.usableByAi && !entry.usableByAiAllowOverride)
                {
                    continue;
                }

                var weapon = entry.prefab.GetComponent<Weapon>();
                if (weapon == null || weapon.configuration == null || weapon.IsMountedWeapon())
                {
                    continue;
                }

                entry.GenerateMainWeaponRole();

                int score = ScorePrimary(role, entry, weapon);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = entry;
                }
            }

            return best;
        }

        private static int ScorePrimary(SquadRole role, WeaponManager.WeaponEntry entry, Weapon weapon)
        {
            int score = 0;

            bool isLauncher = entry.mainRole == Weapon.WeaponRole.GrenadeLauncher ||
                              entry.mainRole == Weapon.WeaponRole.Grenade;
            bool isAuto = weapon.configuration.auto;
            int ammo = weapon.configuration.ammo;
            int spare = weapon.configuration.spareAmmo;

            switch (role)
            {
                case SquadRole.TeamLeader:
                    if (HasTag(entry, "ASSAULT")) score += 60;
                    if (entry.mainRole == Weapon.WeaponRole.AutoRifle ||
                        entry.mainRole == Weapon.WeaponRole.SemiAutoRifle) score += 30;
                    if (isLauncher) score -= 120;
                    break;

                case SquadRole.Grenadier:
                    if (isLauncher) score += 120;
                    if (HasGrenadeSubWeapon(weapon)) score += 90;
                    if (HasTag(entry, "ASSAULT")) score += 20;
                    if (HasTag(entry, "SUPPORT")) score -= 20;
                    break;

                case SquadRole.AutomaticRifleman:
                    if (HasTag(entry, "SUPPORT")) score += 120;
                    if (isAuto && ammo >= 45) score += 70;
                    if (spare >= 200) score += 30;
                    if (isLauncher) score -= 120;
                    break;

                case SquadRole.Rifleman:
                    if (HasTag(entry, "ASSAULT")) score += 60;
                    if (entry.mainRole == Weapon.WeaponRole.AutoRifle ||
                        entry.mainRole == Weapon.WeaponRole.SemiAutoRifle) score += 40;
                    if (HasTag(entry, "SUPPORT")) score -= 20;
                    if (isLauncher) score -= 120;
                    break;
            }

            return score;
        }

        private static bool HasGrenadeSubWeapon(Weapon weapon)
        {
            if (weapon == null || weapon.alternativeWeapons == null)
            {
                return false;
            }

            for (int i = 0; i < weapon.alternativeWeapons.Count; i++)
            {
                var alternative = weapon.alternativeWeapons[i];
                if (alternative == null)
                {
                    continue;
                }

                var entry = alternative.weaponEntry;
                if (entry != null)
                {
                    entry.GenerateMainWeaponRole();
                    if (entry.mainRole == Weapon.WeaponRole.GrenadeLauncher ||
                        entry.mainRole == Weapon.WeaponRole.Grenade)
                    {
                        return true;
                    }
                }

                var projectile = alternative.configuration != null
                    ? alternative.configuration.projectilePrefab
                    : null;

                if (projectile != null &&
                    (projectile.GetComponent<GrenadeProjectile>() != null ||
                     projectile.GetComponent<ExplodingProjectile>() != null))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool HasTag(WeaponManager.WeaponEntry entry, string tag)
        {
            if (entry == null || entry.tags == null)
            {
                return false;
            }

            for (int i = 0; i < entry.tags.Length; i++)
            {
                if (string.Equals(entry.tags[i], tag, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
