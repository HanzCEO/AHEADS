using HarmonyLib;
using UnityEngine;

namespace MissionGunner
{
    internal static class GrenadeFragments
    {
        internal const string StrengthId = "fragmentStrength";
        private const Mutators.Feature Feature = Mutators.Feature.Fragmentation;
        private const int SolidMask = 32769 | (1 << 12);

        [HarmonyPatch(typeof(GrenadeProjectile), "Explode")]
        private static class GrenadePatch
        {
            private static void Prefix(GrenadeProjectile __instance, out bool __state)
            {
                // Smoke, flash-only and scripted effects can share the grenade projectile class.
                var config = __instance.explosionConfiguration;
                __state = Mutators.Active(Feature) && __instance.enabled && config != null &&
                    config.damage >= 18f && config.damageRange > 0f;
            }

            private static void Postfix(GrenadeProjectile __instance, bool __state)
            {
                if (!__state) { return; }
                var source = __instance.killCredit;
                var weapon = __instance.sourceWeapon;
                var config = __instance.explosionConfiguration;
                Vector3 origin = __instance.transform.position + Vector3.up * 0.15f;
                float reach = Mathf.Clamp(config.damageRange * 1.5f, 3f, 24f);
                float scale = Mutators.Range(Feature, StrengthId, 1f);
                if (scale <= 0f) { return; }
                foreach (var actor in ActorManager.AliveActorsInRange(origin, reach))
                {
                    if (actor == null || actor.dead) { continue; }
                    Vector3 target = actor.CenterPosition();
                    Vector3 delta = target - origin;
                    float exposure = Mathf.Clamp01(1f - delta.magnitude / reach);
                    if (exposure <= 0f || Random.value > exposure ||
                        Physics.Linecast(origin, target, SolidMask, QueryTriggerInteraction.Ignore)) { continue; }

                    float damage = Mathf.Min(32f, config.damage * 0.28f) * Mathf.Lerp(0.35f, 1f, exposure) * scale;
                    actor.Damage(new DamageInfo(DamageInfo.DamageSourceType.ProjectileShatter, source, weapon)
                    {
                        healthDamage = damage,
                        balanceDamage = damage * 0.5f,
                        point = target,
                        direction = delta.normalized
                    });
                }
            }
        }
    }
}
