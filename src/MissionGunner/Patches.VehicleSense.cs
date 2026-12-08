using HarmonyLib;
using UnityEngine;

namespace MissionGunner
{
    internal static class VehicleSensePatches
    {
        [HarmonyPatch(typeof(AiActorController), "GenerateCarInput")]
        private static class GroundDriving
        {
            [HarmonyPriority(Priority.First)]
            private static void Postfix(AiActorController __instance, bool ___waitForPlayer,
                                        ref TimedAction ___vehicleIsNotStuckAction, ref Vector2 __result)
            {
                if (VehicleSense.Drive(__instance, ___waitForPlayer, ref __result))
                {
                    ___vehicleIsNotStuckAction.StartLifetime(2.5f);
                }
            }
        }

        // The native dispatcher only recognizes exact vehicle types. Legacy ground vehicles and
        // subclasses can land in its aircraft branch even though they consume CarInput.
        [HarmonyPatch(typeof(AiActorController), "GenerateAirplaneInput")]
        private static class RouteGroundControls
        {
            private static bool Prefix(AiActorController __instance, ref Vector2 ___carInput, ref Vector4 __result)
            {
                if (!VehicleSense.On) { return true; }
                var vehicle = VehicleSense.GroundVehicle(__instance.actor);
                if (!(vehicle is Tank) && !(vehicle is Car) && !(vehicle is ArcadeCar) && !(vehicle is AnimationDrivenVehicle))
                {
                    return true;
                }

                ___carInput = __instance.GenerateCarInput();
                __result = Vector4.zero;
                return false;
            }
        }

        [HarmonyPatch(typeof(AiActorController), "Update")]
        private static class MountedTargetAcquisition
        {
            private static void Postfix(AiActorController __instance) { VehicleSense.AcquireMountedTarget(__instance); }
        }

        [HarmonyPatch(typeof(AiActorController), "WantsToFire")]
        private static class MountedTrigger
        {
            private static void Postfix(AiActorController __instance, bool ___spamFireInput, ref bool __result)
            {
                if (!__result) { __result = VehicleSense.MountedFire(__instance, ___spamFireInput); }
            }
        }
    }
}
