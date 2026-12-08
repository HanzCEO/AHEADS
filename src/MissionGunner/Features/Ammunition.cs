using System;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace MissionGunner
{
    internal static class Ammunition
    {
        internal const string NaturalId = "useNaturalMags";
        internal const string RememberId = "alwaysRemember";
        internal const string RememberChanceId = "sometimesRememberChance";
        internal const string ChamberId = "keepChamberedRound";
        internal const string HudId = "showMagazines";

        internal static readonly string[] CountIds =
        {
            "magCountPrimary", "magCountSecondary", "magCountAccessory1", "magCountAccessory2", "magCountAccessory3"
        };

        internal static readonly int[] DefaultCounts = { 6, 4, 3, 3, 3 };
        internal const int MaxStartingCount = 32;
        private const int MaxCapacity = int.MaxValue / MagazinePack.MaxCount;
        private const Mutators.Feature Feature = Mutators.Feature.Ammunition;

        private sealed class State
        {
            internal bool Awoken;
            internal bool Deferred;
            internal bool Restored;
            internal MagazinePack Pack;
        }

        internal struct Snapshot
        {
            internal int Loaded;
            internal int Spare;
            internal MagazinePack Pack;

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

        private static readonly Color HudBacking = new Color(0.04f, 0.06f, 0.07f, 0.58f);
        private static readonly Color HudEmpty = new Color(0.65f, 0.73f, 0.75f, 0.26f);
        private static readonly Color HudFill = new Color(0.83f, 0.87f, 0.85f, 0.84f);
        private static readonly Color HudLoaded = new Color(0.94f, 0.72f, 0.44f, 0.96f);
        private static GUIStyle _hudLabel;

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

        private static MagazinePack NaturalPack(int capacity, int reserve)
        {
            long count = 1 + ((long)reserve + capacity - 1) / capacity;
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
                bool fixedCount = root == part && part.slot >= 0 && part.slot < CountIds.Length &&
                    !state.Restored && !Mutators.Bool(Feature, NaturalId, true);
                if (fixedCount)
                {
                    int count = Mathf.Clamp(Mathf.RoundToInt(Mutators.Range(Feature, CountIds[part.slot],
                        DefaultCounts[part.slot])), 1, MaxStartingCount);
                    state.Pack = new MagazinePack(capacity, count, (count - 1) * capacity);
                    part.spareAmmo = state.Pack.Reserve;
                    if (live) { RefreshAmmoFlag(part); }
                }
                else
                {
                    state.Pack = NaturalPack(capacity, reserve);
                }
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
                Pack = pack != null ? pack.Copy() : null
            };
        }

        internal static void Restore(Weapon part, Snapshot snapshot)
        {
            var config = part.configuration;
            if (config == null || config.ammo <= 0) { return; }

            var state = StateOf(part);
            state.Restored = true;
            state.Pack = null;
            if (On && Eligible(part))
            {
                state.Pack = snapshot.Pack != null && snapshot.Pack.Capacity == config.ammo
                    ? snapshot.Pack.Copy() : NaturalPack(config.ammo, snapshot.Spare);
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

        internal static void Draw()
        {
            if (Event.current.type != EventType.Repaint || !On || !Mutators.Bool(Feature, HudId, true)) { return; }
            var actor = LocalPlayer.actor;
            if (actor == null || actor.dead || actor.activeWeapon == null) { return; }
            var root = actor.activeWeapon;
            var weapon = root.GetActiveSubWeapon();
            if (weapon == null || !HasMagazine(weapon) || weapon.ammo < 0 || weapon.spareAmmo < 0) { return; }

            var pack = GetPack(weapon, root);
            int count = pack != null ? pack.Count : 1;
            int capacity = pack != null ? pack.Capacity : weapon.configuration.ammo;
            int shown = Math.Min(count, 10);
            float scale = Mathf.Clamp(Screen.height / 1080f, 0.75f, 2f);
            float step = 20f * scale;
            float height = 26f * scale;
            float iconWidth = 13f * scale;

            bool overflow = count > shown;
            float labelWidth = overflow ? 40f * scale : 0f;

            Rect safe = Screen.safeArea;
            if (safe.width <= 0f || safe.height <= 0f) { safe = new Rect(0f, 0f, Screen.width, Screen.height); }
            float x = safe.xMax - 24f * scale - shown * step - labelWidth;
            float y = Screen.height - safe.yMin - 112f * scale;
            Paint(new Rect(x - 7f * scale, y - 5f * scale, shown * step + labelWidth + 14f * scale,
                height + 12f * scale), HudBacking);
            // The selected magazine is marked without revealing its remaining rounds.
            Paint(new Rect(x, y, iconWidth, height), HudLoaded);
            Paint(new Rect(x, y + height + 2f * scale, iconWidth, scale), HudLoaded);
            for (int offset = 1; offset < shown; offset++)
            {
                x += step;
                int rounds = pack.RoundsAt((pack.Selected + offset) % count);
                Paint(new Rect(x, y, iconWidth, height), HudEmpty);
                if (rounds > 0)
                {
                    float fill = rounds >= capacity ? height : height * 0.5f;
                    Paint(new Rect(x, y + height - fill, iconWidth, fill), HudFill);
                }
            }
            if (overflow)
            {
                int fontSize = Mathf.RoundToInt(16f * scale);
                if (!HudStyle.IsCurrent(_hudLabel) || _hudLabel.fontSize != fontSize)
                {
                    _hudLabel = HudStyle.Label(fontSize, TextAnchor.MiddleLeft);
                }
                HudStyle.Text(new Rect(x + step, y, labelWidth, height), "+" + (count - shown),
                    _hudLabel, Color.white, HudStyle.Outline(scale));
            }
        }

        private static void Paint(Rect rect, Color color)
        {
            Color previous = GUI.color;
            GUI.color = color;
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = previous;
        }
    }
}
