using System;
using HarmonyLib;

namespace MissionGunner
{
    internal static class AmmunitionPatches
    {
        [HarmonyPatch(typeof(ModManager), "SpawnAllEnabledMutatorPrefabs")]
        private static class ReplaceLegacyMutator
        {
            private static void Prefix() { Mutators.MigrateLegacyAmmunition(); }
        }

        [HarmonyPatch(typeof(Weapon), "Awake")]
        private static class InitializeWeapon
        {
            private static void Prefix(Weapon __instance, out Ammunition.Snapshot? __state)
            {
                __state = Ammunition.BeforeAwake(__instance);
            }

            private static void Postfix(Weapon __instance, Ammunition.Snapshot? __state)
            {
                Ammunition.AfterAwake(__instance, __state);
            }
        }

        [HarmonyPatch(typeof(Actor), "SpawnWeapon")]
        private static class InitializeSlot
        {
            private static void Postfix(Weapon __result)
            {
                Ammunition.GetPack(__result);
            }
        }

        [HarmonyPatch(typeof(Weapon), "ReloadDone")]
        private static class FinishReload
        {
            private static void Prefix(Weapon __instance, out Weapon __state)
            {
                __state = Ammunition.CompletingReload;
                Ammunition.CompletingReload = __instance;
            }

            private static void Finalizer(Weapon __state)
            {
                Ammunition.CompletingReload = __state;
            }
        }

        [HarmonyPatch(typeof(Weapon), "RemoveSpareAmmo")]
        private static class ExchangeMagazine
        {
            private static bool Prefix(Weapon __instance, int count, ref int __result)
            {
                if (Ammunition.UseNativeReload(__instance, count)) { return true; }
                __result = 0;
                return false;
            }
        }

        [HarmonyPatch(typeof(Weapon), "Resupply")]
        private static class ResupplyMagazine
        {
            private static bool Prefix(Weapon __instance, ref bool __result)
            {
                var pack = Ammunition.GetPack(__instance);
                if (pack == null) { return true; }

                int rounds = Math.Min(pack.Capacity, __instance.configuration.resupplyNumber);
                __result = Ammunition.Supply(__instance, rounds) > 0;
                foreach (var part in __instance.alternativeWeapons)
                {
                    __result |= part.Resupply();
                }
                return false;
            }
        }
    }
}
