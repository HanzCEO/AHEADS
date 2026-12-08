using System;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace MissionGunner
{
    internal static partial class VehicleSense
    {
        private const int ShotObstacles = TerrainAndCover | 5376 | (1 << Hitbox.SEATED_LAYER);
        private static readonly RaycastHit[] ShotHits = new RaycastHit[24];
        private static readonly Action<AiActorController, Actor> SetTarget = AccessTools.MethodDelegate<Action<AiActorController, Actor>>(
            AccessTools.Method(typeof(AiActorController), "SetTarget"));
        private static readonly Func<AiActorController, Vector3> WeaponLead = AccessTools.MethodDelegate<Func<AiActorController, Vector3>>(
            AccessTools.Method(typeof(AiActorController), "WeaponLead"));

        private sealed class GunnerState
        {
            internal float NextSearch;
        }

        private static readonly ConditionalWeakTable<AiActorController, GunnerState> Gunners =
            new ConditionalWeakTable<AiActorController, GunnerState>();

        internal static void AcquireMountedTarget(AiActorController gunner)
        {
            if (!On || gunner.HasTarget() || gunner.squad == null || ActorManager.instance == null) { return; }
            var actor = gunner.actor;
            var vehicle = GroundVehicle(actor);
            var weapon = DirectMountedWeapon(actor, vehicle);
            if (weapon == null || !weapon.HasAnyAmmo() || actor.team < 0 || actor.team > 1) { return; }

            var state = Gunners.GetOrCreateValue(gunner);
            if (Time.time < state.NextSearch) { return; }
            state.NextSearch = Time.time + 0.4f;

            var muzzle = weapon.CurrentMuzzle();
            if (muzzle == null) { return; }
            var enemies = ActorManager.AliveActorsOnTeam(1 - actor.team);
            Actor target = null;
            float range = Mathf.Clamp(weapon.configuration.effectiveRange, 35f, 220f);
            float best = range * range;
            foreach (Actor enemy in enemies)
            {
                if (enemy == null || enemy.dead || enemy.isDeactivated) { continue; }
                Vector3 aim = enemy.CenterPosition();
                Vector3 toEnemy = aim - muzzle.position;
                float distanceSqr = toEnemy.sqrMagnitude;
                if (distanceSqr >= best || Vector3.Dot(toEnemy.normalized, muzzle.forward) < 0.65f ||
                    !CanEngage(gunner, weapon, enemy) ||
                    !gunner.CanSeeActorFog(enemy, Mathf.Sqrt(distanceSqr)) ||
                    !ClearShot(vehicle, actor, enemy, muzzle.position, toEnemy.normalized, Mathf.Sqrt(distanceSqr))) { continue; }

                target = enemy;
                best = distanceSqr;
            }

            if (target != null) { SetTarget(gunner, target); }
        }

        // Give a ready, aligned mounted gun the fire input when the native weapon loop missed the firing window.
        internal static bool MountedFire(AiActorController gunner, bool triggerPulse)
        {
            if (!On || !gunner.HasSpottedTarget() || ActorManager.instance == null) { return false; }
            var actor = gunner.actor;
            var vehicle = GroundVehicle(actor);
            var weapon = DirectMountedWeapon(actor, vehicle);
            var target = gunner.GetTarget();
            if (weapon == null || actor.team < 0 || actor.team > 1 || weapon.configuration.fireFromAllMuzzles ||
                (!weapon.configuration.auto && !triggerPulse) || !weapon.CanFire() ||
                !CanEngage(gunner, weapon, target)) { return false; }

            var muzzle = weapon.CurrentMuzzle();
            if (muzzle == null) { return false; }
            Vector3 targetPoint = target.CenterPosition();
            Vector3 toAim = targetPoint + WeaponLead(gunner) - muzzle.position;
            float range = Vector3.Dot(toAim, muzzle.forward);
            float tolerance = Mathf.Clamp(target.GetTargetSize() + 0.25f, 0.45f, 3f);
            if (range <= 0f || range > Mathf.Clamp(weapon.configuration.effectiveRange * 1.25f, 45f, 280f) ||
                (toAim - range * muzzle.forward).sqrMagnitude > tolerance * tolerance) { return false; }

            Vector3 toTarget = targetPoint - muzzle.position;
            return ClearShot(vehicle, actor, target, muzzle.position, muzzle.forward, range) &&
                   ClearShot(vehicle, actor, target, muzzle.position, toTarget.normalized, toTarget.magnitude) &&
                   ClearBlast(actor, targetPoint, weapon.teammateDangerRange);
        }

        private static Weapon DirectMountedWeapon(Actor actor, Vehicle vehicle)
        {
            if (vehicle == null || vehicle.isTurret || actor.activeWeapon == null || !actor.HasUnholsteredWeapon()) { return null; }
            var weapon = actor.activeWeapon.GetActiveSubWeapon() as MountedWeapon;
            return weapon != null && weapon.configuration != null && !weapon.isBomb &&
                   weapon.targetTracker == null && !weapon.configuration.useChargeTime ? weapon : null;
        }

        private static bool CanEngage(AiActorController gunner, Weapon weapon, Actor enemy)
        {
            return enemy != null && !enemy.dead && enemy.team != gunner.actor.team && enemy.CanBeDamagedBy(weapon) &&
                   weapon.CanAimAt(enemy.Position()) && (gunner.squad == null || gunner.squad.MayEngageTarget(enemy));
        }

        private static bool ClearShot(Vehicle ownVehicle, Actor gunner, Actor target, Vector3 origin, Vector3 direction, float range)
        {
            int count = Physics.RaycastNonAlloc(origin, direction, ShotHits, range, ShotObstacles, QueryTriggerInteraction.Collide);
            if (count == ShotHits.Length) { return false; }
            var targetVehicle = target.seat != null ? target.seat.vehicle : null;
            for (int i = 0; i < count; i++)
            {
                Collider collider = ShotHits[i].collider;
                var hitbox = collider.GetComponent<Hitbox>();
                if (collider.isTrigger && hitbox == null) { continue; }
                var vehicle = collider.GetComponentInParent<Vehicle>();
                if (vehicle != null && (vehicle == ownVehicle || vehicle == targetVehicle)) { continue; }
                var actor = hitbox != null ? hitbox.parent as Actor : collider.GetComponentInParent<Actor>();
                if (actor != gunner && actor != target) { return false; }
            }
            return true;
        }

        private static bool ClearBlast(Actor gunner, Vector3 point, float radius)
        {
            if (radius <= 0f) { return true; }
            float radiusSquared = radius * radius;
            foreach (Actor ally in ActorManager.AliveActorsOnTeam(gunner.team))
            {
                if (ally != null && !ally.dead && (ally.Position() - point).sqrMagnitude < radiusSquared) { return false; }
            }
            return true;
        }
    }
}
