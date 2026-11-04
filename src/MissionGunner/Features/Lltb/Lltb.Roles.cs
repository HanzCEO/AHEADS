using System;
using System.Collections.Generic;
using UnityEngine;

namespace MissionGunner
{
    internal static partial class Lltb
    {
        /// <summary>How many actors a single fire team is: the size at which a squad is still one team.</summary>
        private const int FireTeamSize = 4;

        /// <summary>
        /// The AI roles for a squad of <paramref name="count"/> bots alongside a player holding
        /// <paramref name="playerRole"/>.
        ///
        /// One leader per squad, never one per four men. Above four the team is a squad of two fire
        /// teams, and the old rule - cycle the four roles - gave a seven-man team a second Team
        /// Leader: a second man with a leader's kit, a leader's weapon and nobody to lead. The kit
        /// is now laid out the way a squad is: a leader, then the fire teams. A team of four or fewer
        /// is leader, grenadier, automatic rifleman, rifleman. A bigger one adds the assaulter: the
        /// man who goes forward with the leader instead of holding the line with the riflemen, which
        /// is the role a squad of two fire teams has and a single fire team does not.
        ///
        /// The player fills one of those slots, so it is taken out of the list, and the squad always
        /// ends up with exactly one leader whether that is the player or a bot.
        /// </summary>
        private static List<SquadRole> RoleSetFor(SquadRole playerRole, int count)
        {
            var team = count + 1 > FireTeamSize
                ? new[] { SquadRole.Grenadier, SquadRole.AutomaticRifleman, SquadRole.Assault, SquadRole.Rifleman }
                : new[] { SquadRole.Grenadier, SquadRole.AutomaticRifleman, SquadRole.Rifleman };

            var slots = new List<SquadRole> { SquadRole.TeamLeader };
            for (int i = 0; slots.Count < count + 1; i++)
            {
                slots.Add(team[i % team.Length]);
            }

            // The player is one of the slots: take theirs out, leaving exactly `count` for the bots.
            if (!slots.Remove(playerRole) && slots.Count > count)
            {
                slots.RemoveRange(count, slots.Count - count);
            }

            return slots;
        }

        /// <summary>
        /// The role an actor's kit says it is. <see cref="SquadRole.Assault"/> is never detected: an
        /// assaulter carries the same rifle a rifleman does, and the difference is what the squad
        /// does with him, so it is assigned by <see cref="RoleSetFor"/> and not read off a loadout.
        /// </summary>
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

        /// <summary>
        /// How well a weapon has to suit a role before the bot's own is left alone. Every role's
        /// target weapon scores 60 or more, so this only fails for a weapon that is genuinely the
        /// wrong kind for the job.
        /// </summary>
        private const int RoleFits = 40;

        /// <summary>
        /// Gives a squadmate a weapon that suits its role, if the one it has does not already.
        ///
        /// The loadout a bot spawns with is the faction's and the era's - the game hands out the
        /// right kit for the battle being fought - so the first rule is to leave it alone. Only a
        /// bot whose weapon genuinely does not fit the role is re-equipped, and the replacement is
        /// the best-scoring entry that is also most like the weapon it already had. That keeps an
        /// assault rifle for an assault rifle, instead of handing a Raven rifleman an Eagle support
        /// weapon because the score happened to be higher.
        /// </summary>
        private static void EquipRole(Actor actor, SquadRole role)
        {
            if (actor == null || actor.dead || actor.IsSeated())
            {
                return;
            }

            var current = CurrentPrimary(actor);
            int currentScore = current != null
                ? ScorePrimary(role, current.weaponEntry, current)
                : int.MinValue;

            if (currentScore >= RoleFits)
            {
                return; // the bot's own weapon already does this job
            }

            // A grenadier is a grenadier because of the launcher it carries, wherever it carries
            // it. Swapping its rifle for one would take the rifle out of its hands for no reason.
            if (role == SquadRole.Grenadier && HasGrenadeLauncher(actor))
            {
                return;
            }

            int bestScore;
            var best = FindPrimary(role, current, out bestScore);
            if (best == null || bestScore <= currentScore || (current != null && best == current.weaponEntry))
            {
                return;
            }

            actor.EquipNewWeaponEntry(best, 0, false);
            actor.SwitchToFirstAvailableWeapon();
        }

        /// <summary>The weapon in the bot's primary slot, or null when it has none.</summary>
        private static Weapon CurrentPrimary(Actor actor)
        {
            if (actor == null || actor.weapons == null || actor.weapons.Length == 0)
            {
                return null;
            }

            var weapon = actor.weapons[0];
            return weapon != null && weapon.weaponEntry != null ? weapon : null;
        }

        private static WeaponManager.WeaponEntry FindPrimary(SquadRole role, Weapon current, out int bestScore)
        {
            bestScore = int.MinValue;
            int bestFit = int.MinValue;

            var manager = WeaponManager.instance;
            if (manager == null || manager.allWeapons == null)
            {
                return null;
            }

            WeaponManager.WeaponEntry best = null;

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
                int fit = Similarity(current, entry);
                if (score < bestScore || (score == bestScore && fit <= bestFit))
                {
                    continue;
                }

                best = entry;
                bestScore = score;
                bestFit = fit;
            }

            return best;
        }

        /// <summary>
        /// How much an entry resembles the bot's own weapon: same weapon role, same distance band
        /// and shared tags. Only ever used to break ties between two weapons that suit the role
        /// equally well, which is what keeps a re-equipped bot on its own faction's and its own
        /// era's kit instead of the best gun in the game's weapon list.
        /// </summary>
        private static int Similarity(Weapon current, WeaponManager.WeaponEntry entry)
        {
            if (current == null || current.weaponEntry == null || entry == null)
            {
                return 0;
            }

            var mine = current.weaponEntry;
            mine.GenerateMainWeaponRole();

            int score = 0;
            if (mine.mainRole == entry.mainRole)
            {
                score += 2;
            }

            if (mine.distance == entry.distance)
            {
                score += 1;
            }

            if (mine.tags == null || entry.tags == null)
            {
                return score;
            }

            for (int i = 0; i < mine.tags.Length; i++)
            {
                for (int j = 0; j < entry.tags.Length; j++)
                {
                    if (string.Equals(mine.tags[i], entry.tags[j], StringComparison.OrdinalIgnoreCase))
                    {
                        score += 1;
                        i = mine.tags.Length;
                        break;
                    }
                }
            }

            return score;
        }

        private static int ScorePrimary(SquadRole role, WeaponManager.WeaponEntry entry, Weapon weapon)
        {
            if (entry == null || weapon == null || weapon.configuration == null)
            {
                return 0;
            }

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

                case SquadRole.Assault:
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
