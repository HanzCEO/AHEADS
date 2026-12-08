using HarmonyLib;

namespace MissionGunner
{
    internal static class NerveSystemPatches
    {
        [HarmonyPatch(typeof(SteelInput), "GetButton")]
        private static class DeathMapInput
        {
            private static bool Prefix(SteelInput.KeyBinds input, ref bool __result)
            {
                if (input != SteelInput.KeyBinds.Map || !NerveSystem.BlocksDeathViews) { return true; }
                __result = false;
                return false;
            }
        }

        [HarmonyPatch(typeof(MinimapUi), "Update")]
        private static class CloseExpandedMap
        {
            private static void Prefix(ref float ___minimapOpenness)
            {
                if (___minimapOpenness > 0f && NerveSystem.BlocksDeathViews) { ___minimapOpenness = 0f; }
            }
        }

        [HarmonyPatch(typeof(StrategyUi), "Show")]
        private static class DeathStrategyMap
        {
            private static bool Prefix() { return !NerveSystem.BlocksDeathViews; }
        }

        [HarmonyPatch(typeof(FpsActorController), "Die")]
        private static class SkipKillerView
        {
            private static void Prefix(out KillCamera __state)
            {
                __state = null;
                if (!NerveSystem.BlocksDeathViews) { return; }

                if (StrategyUi.instance != null && MinimapUi.instance != null && StrategyUi.IsOpen())
                {
                    StrategyUi.Hide();
                }

                var killCamera = KillCamera.instance;
                if (killCamera == null) { return; }
                KillCamera.Hide();
                if (!killCamera.enabled) { return; }

                // The native death handler checks this before rendering, showing or turning toward the killer.
                __state = killCamera;
                killCamera.enabled = false;
            }

            private static void Finalizer(KillCamera __state)
            {
                if (__state != null) { __state.enabled = true; }
            }
        }
    }
}
