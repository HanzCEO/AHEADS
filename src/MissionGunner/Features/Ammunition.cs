using System;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace MissionGunner
{
    internal static partial class Ammunition
    {
        internal const string RememberId = "alwaysRemember";
        internal const string RememberChanceId = "sometimesRememberChance";
        internal const string ChamberId = "keepChamberedRound";
        internal const string HudId = "showMagazines";

        private const int MaxCapacity = int.MaxValue / MagazinePack.MaxCount;
        private const Mutators.Feature Feature = Mutators.Feature.Ammunition;

        private sealed class State
        {
            internal bool Awoken;
            internal bool Deferred;
            internal MagazinePack Pack;
        }

        internal struct Snapshot
        {
            internal int Loaded;
            internal int Spare;
            internal MagazinePack Pack;
            internal bool Jammed;

            internal void Take(int rounds)
            {
                int fromSpare = Math.Min(rounds, Math.Max(0, Spare));
                if (Pack != null) { Pack.Drain(fromSpare); }
                Spare -= fromSpare;
                Loaded -= rounds - fromSpare;
            }
        }

        // Weak keys follow individual weapon instances across slot changes and actor respawns.
        private static readonly ConditionalWeakTable<Weapon, State> States = new ConditionalWeakTable<Weapon, State>();
        private static readonly Action<Weapon> RefreshAmmoFlag = AccessTools.MethodDelegate<Action<Weapon>>(
            AccessTools.Method(typeof(Weapon), "UpdateHasAmmoFlag"));

        [ThreadStatic]
        internal static Weapon CompletingReload;

        internal static bool On { get { return Mutators.Active(Feature); } }

        private static bool HasMagazine(Weapon part)
        {
            var config = part.configuration;
            return config != null && config.ammo > 1 &&
                !(part is ThrowableWeapon) && !(part is ShellLoadedWeapon) && !(part is MeleeWeapon) &&
                !part.IsMountedWeapon();
        }

        private static bool Eligible(Weapon part)
        {
            var config = part.configuration;
            return HasMagazine(part) && config.ammo <= MaxCapacity && config.spareAmmo > 0 &&
                !config.advancedReload && !config.useMaxAmmoPerReload &&
                !config.unholsterIsReload && !config.changeFireModeIsReload;
        }

        private static State StateOf(Weapon part)
        {
            return States.GetValue(part, CreateState);
        }

        private static State CreateState(Weapon part) { return new State(); }

        private static bool HasLiveCounters(State state)
        {
            return state.Awoken || state.Deferred;
        }

        private static MagazinePack NaturalPack(int capacity, int reserve, int startingReserve)
        {
            long count = MagazinePack.CountForReserve(capacity, Math.Max(reserve, startingReserve));
            return reserve >= 0 && count <= MagazinePack.MaxCount
                ? new MagazinePack(capacity, (int)count, reserve) : null;
        }

        internal static MagazinePack GetPack(Weapon part, Weapon root = null)
        {
            if (part == null || !On || !Eligible(part)) { return null; }
            if (root == null) { root = part.parentWeapon != null ? part.parentWeapon : part; }
            if (root.user == null) { return null; }

            var state = StateOf(part);
            bool live = HasLiveCounters(state);
            int capacity = part.configuration.ammo;
            int reserve = live ? part.spareAmmo : part.configuration.spareAmmo;
            if (reserve < 0 || (live && (part.ammo < 0 || part.ammo > capacity + 1))) { return null; }
            if (state.Pack == null || state.Pack.Capacity != capacity)
            {
                state.Pack = NaturalPack(capacity, reserve, part.configuration.spareAmmo);
            }
            else if (live)
            {
                // Honor other native writes to this counter when they fit the existing magazines.
                int difference = reserve - state.Pack.Reserve;
                if (difference > state.Pack.Room) { return null; }
                if (difference > 0) { state.Pack.Supply(difference); }
                if (difference < 0) { state.Pack.Drain(-difference); }
            }
            return state.Pack;
        }

        internal static Snapshot Capture(Weapon part, Weapon root)
        {
            var pack = GetPack(part, root);
            bool live = HasLiveCounters(StateOf(part)) || part.configuration == null;
            return new Snapshot
            {
                Loaded = live ? part.ammo : part.configuration.ammo,
                Spare = pack != null ? pack.Reserve : live ? part.spareAmmo : part.configuration.spareAmmo,
                Pack = pack != null ? pack.Copy() : null,
                Jammed = WeaponHandling.HasJam(part)
            };
        }

        internal static void Restore(Weapon part, Snapshot snapshot)
        {
            var config = part.configuration;
            if (config == null || config.ammo <= 0) { return; }
            WeaponHandling.RestoreJam(part, snapshot.Jammed);

            var state = StateOf(part);
            state.Pack = null;
            if (On && Eligible(part))
            {
                state.Pack = snapshot.Pack != null && snapshot.Pack.Capacity == config.ammo
                    ? snapshot.Pack.Copy() : NaturalPack(config.ammo, snapshot.Spare, config.spareAmmo);
            }

            // A chambered round can travel with its weapon, even when the receiver has a different slot.
            int maxLoaded = state.Pack != null ? config.ammo + 1 : config.ammo;
            part.ammo = Mathf.Clamp(snapshot.Loaded, 0, maxLoaded);
            part.spareAmmo = config.spareAmmo == -2 ? -2 : Math.Max(0, snapshot.Spare);
            state.Deferred = !state.Awoken;
            if (state.Awoken) { Notify(part); }
        }

        // An inactive child may run Awake long after its weapon is picked up.
        internal static Snapshot? BeforeAwake(Weapon part)
        {
            State state;
            if (!States.TryGetValue(part, out state) || !state.Deferred) { return null; }
            return new Snapshot { Loaded = part.ammo, Spare = part.spareAmmo };
        }

        internal static void AfterAwake(Weapon part, Snapshot? restored)
        {
            var state = StateOf(part);
            state.Awoken = true;
            state.Deferred = false;
            if (!restored.HasValue) { return; }
            part.ammo = restored.Value.Loaded;
            part.spareAmmo = restored.Value.Spare;
            RefreshAmmoFlag(part);
        }

        private static void Notify(Weapon part)
        {
            // The rounds have already moved. A malformed weapon animator must not interrupt a transfer.
            RefreshAmmoFlag(part);
            if (!part.isActiveAndEnabled) { return; }
            try { part.OnAmmoChanged(); }
            catch (Exception e) { MissionGunnerPlugin.Log.LogWarning("ammunition notification failed: " + e.Message); }
        }

        internal static int ReserveRoom(Weapon part, Weapon root = null)
        {
            if (part == null || part.configuration == null || part.configuration.ammo <= 0 ||
                part.configuration.spareAmmo < 0 || part.IsMountedWeapon()) { return 0; }

            var pack = GetPack(part, root);
            if (pack != null) { return pack.Room; }

            var state = StateOf(part);
            int reserve = HasLiveCounters(state) ? part.spareAmmo : part.configuration.spareAmmo;
            return Math.Max(0, part.configuration.spareAmmo - Math.Max(0, reserve));
        }

        internal static int Supply(Weapon part, int rounds, Weapon root = null)
        {
            int amount = Math.Min(rounds, ReserveRoom(part, root));
            if (amount <= 0) { return 0; }

            var pack = GetPack(part, root);
            var state = StateOf(part);
            if (!HasLiveCounters(state))
            {
                part.ammo = part.configuration.ammo;
                part.spareAmmo = part.configuration.spareAmmo;
                state.Deferred = true;
            }
            if (pack != null)
            {
                amount = pack.Supply(amount);
                part.spareAmmo = pack.Reserve;
            }
            else
            {
                part.spareAmmo += amount;
            }
            if (state.Awoken) { Notify(part); }
            return amount;
        }

        /// <summary>
        /// Issues one whole spare magazine, full, to a weapon. This is what the pre-spawn bag hands
        /// over and what a magazine item does when it is used. It goes to a new magazine slot instead
        /// of topping up the reserve.
        ///
        /// A weapon the magazine system does not track - an integral or single-shot one, or any
        /// weapon while the feature is off - takes the rounds as ordinary reserve instead, which is
        /// what the game itself would have done with the ammo box this replaces.
        /// </summary>
        internal static int AddMagazine(Weapon part, int rounds, Weapon root = null)
        {
            if (part == null || part.configuration == null || rounds <= 0) { return 0; }
            if (part.configuration.ammo <= 0 || part.HasInfiniteSpareAmmo() || part.configuration.spareAmmo < 0)
            {
                return 0;
            }

            var pack = GetPack(part, root);
            if (pack == null)
            {
                int plain = Math.Max(0, Math.Min(rounds, part.configuration.ammo));
                if (plain == 0) { return 0; }
                part.spareAmmo = Math.Max(0, part.spareAmmo) + plain;
                return plain;
            }

            var state = StateOf(part);
            if (!HasLiveCounters(state))
            {
                part.ammo = part.configuration.ammo;
                part.spareAmmo = part.configuration.spareAmmo;
                state.Deferred = true;
            }

            int added = pack.Add(rounds);
            if (added <= 0) { return 0; }
            part.spareAmmo = pack.Reserve;
            if (state.Awoken) { Notify(part); }
            return added;
        }

        // Return true to let Ravenfield take rounds from its usual loose reserve.
        internal static bool UseNativeReload(Weapon part, int count)
        {
            bool completing = CompletingReload == part;
            bool starting = count < 0 && part.reloading && part.configuration != null &&
                part.configuration.dropAmmoWhenReloading;
            if (!completing && !starting) { return true; }
            var pack = GetPack(part);
            if (pack == null) { return true; }

            if (starting && !completing)
            {
                // Keep the rounds in the outgoing magazine if the animation is interrupted.
                part.ammo -= count;
            }
            else if (count > 0)
            {
                bool bot = part.user != null && part.user.aiControlled;
                part.ammo = pack.Exchange(part.ammo, !bot && SkipEmpty(), bot, Mutators.Bool(Feature, ChamberId, false));
                part.spareAmmo = pack.Reserve;
            }
            return false; // ReloadDone still calls the native ammo and animator notifications.
        }

        private static bool SkipEmpty()
        {
            float chance = Mutators.Range(Feature, RememberChanceId, 0.5f);
            return Mutators.Bool(Feature, RememberId, false) || chance >= 1f ||
                (chance > 0f && UnityEngine.Random.value < chance);
        }

        internal static void UpdateHud()
        {
            var actor = LocalPlayer.actor;
            if (!On || !Mutators.Bool(Feature, HudId, true))
            {
                HideHud();
                return;
            }

            var weapon = MagazineHudWeapon(actor);
            if (weapon == null)
            {
                HideHud();
                return;
            }

            var pack = GetPack(weapon, actor.activeWeapon);
            ShowMagazineHud(pack, MagazineHudCount(weapon, pack), weapon.configuration.ammo, weapon.spareAmmo);
        }

        internal static int MagazineHudCount(Actor actor)
        {
            var weapon = MagazineHudWeapon(actor);
            if (weapon == null) { return 1; }
            return MagazineHudCount(weapon, GetPack(weapon, actor.activeWeapon));
        }

        private static int MagazineHudCount(Weapon weapon, MagazinePack pack)
        {
            return pack != null ? pack.Count :
                MagazinePack.DisplayCount(weapon.configuration.ammo, weapon.configuration.spareAmmo, weapon.spareAmmo);
        }

        private static Weapon MagazineHudWeapon(Actor actor)
        {
            if (actor == null || actor.dead || actor.activeWeapon == null) { return null; }
            var weapon = actor.activeWeapon.GetActiveSubWeapon();
            return weapon != null && HasMagazine(weapon) && weapon.ammo >= 0 && weapon.spareAmmo >= 0 ? weapon : null;
        }
    }
}
