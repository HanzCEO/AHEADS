using HarmonyLib;

namespace MissionGunner
{
    /// <summary>
    /// The two things the mod needs from the native loadout screen. One is a place for its own
    /// button. The other is a way to keep the two area supplies out of the player's hands.
    ///
    /// The patches only ever read and adjust the player's <see cref="LoadoutUi"/>. A bot's loadout
    /// is built by <c>AiActorController</c> from the faction and the era and never passes through
    /// here, which leaves the AI with its medipack and ammo box.
    /// </summary>
    internal static class LoadoutPatches
    {
        // LoadoutUi.Start. The native panel and its buttons exist, which is the moment to clone the
        // Bags button from one of them and place it under the gear row.
        [HarmonyPatch(typeof(LoadoutUi), "Start")]
        private static class LoadoutStartPatch
        {
            private static void Postfix(LoadoutUi __instance)
            {
                LoadoutKit.Attach(__instance);
            }
        }

        // LoadoutUi.LoadInitialLoadout. A medipack or ammo box saved in the player's setup from
        // before this feature is dropped, which leaves the gear row empty instead of armed with one.
        [HarmonyPatch(typeof(LoadoutUi), "LoadInitialLoadout")]
        private static class LoadoutInitialLoadoutPatch
        {
            private static void Postfix(LoadoutUi __instance)
            {
                LoadoutKit.HideSupplySlots(__instance);
            }
        }

        // WeaponSelectionUi.ShouldRemoveWeapon. The gear list no longer offers the two supplies the
        // kit replaces. The list is only ever the player's, since bots never open it.
        [HarmonyPatch(typeof(WeaponSelectionUi), "ShouldRemoveWeapon")]
        private static class SupplySelectionPatch
        {
            private static void Postfix(WeaponManager.WeaponEntry __0, ref bool __result)
            {
                if (!__result && LoadoutKit.Hides(__0)) { __result = true; }
            }
        }
    }
}
