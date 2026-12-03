using System.Collections.Generic;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>Shared squad/platoon judgement, not a replacement for the game's targeting AI.</summary>
    internal static class CalloutContext
    {
        private sealed class AirAttack
        {
            internal Vehicle Aircraft;
            internal Vector3 At;
            internal float Time;
        }

        private const float AttackMemory = 30f;
        private const float LocalDangerRange = 150f;
        private static readonly List<AirAttack> AirAttacks = new List<AirAttack>();

        internal static void Reset()
        {
            AirAttacks.Clear();
        }

        internal static Vehicle VehicleOf(Actor actor)
        {
            return actor != null && actor.IsSeated() && actor.seat != null ? actor.seat.vehicle : null;
        }

        internal static bool IsAircraft(Actor actor)
        {
            var vehicle = VehicleOf(actor);
            return vehicle != null && vehicle.IsAircraft();
        }

        internal static bool Relevant(AiActorController observer, Actor target)
        {
            if (observer == null || observer.actor == null || target == null || target.dead ||
                target.team == observer.actor.team)
            {
                return false;
            }

            Vector3 from = observer.actor.Position();
            Vector3 offset = target.Position() - from;
            var aircraft = VehicleOf(target);
            if (aircraft != null && aircraft.IsAircraft())
            {
                if (IsAircraft(observer.actor)) { return offset.sqrMagnitude <= 1000f * 1000f; }
                // Being overhead, armed, or named Cassowary is not evidence of an attack.
                for (int i = AirAttacks.Count - 1; i >= 0; i--)
                {
                    var attack = AirAttacks[i];
                    if (attack.Aircraft == null || Time.time - attack.Time > AttackMemory)
                    {
                        AirAttacks.RemoveAt(i);
                        continue;
                    }
                    if (attack.Aircraft == aircraft &&
                        (attack.At - from).sqrMagnitude <= LocalDangerRange * LocalDangerRange)
                    {
                        return true;
                    }
                }
                return false;
            }

            // Ground vehicles no longer get an unlimited-range exception either.
            offset.y = 0f;
            float range = Lltb.CalloutRange.Value;
            return offset.sqrMagnitude <= range * range;
        }

        internal static bool HasRelevantContact(Squad squad)
        {
            if (squad == null || squad.aiMembers == null) { return false; }
            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai != null && ai.actor != null && !ai.actor.dead && ai.HasSpottedTarget() &&
                    Relevant(ai, ai.GetTarget()) && !ObservingOnly(ai, ai.GetTarget())) { return true; }
            }
            return false;
        }

        // A sighting is still useful during infiltration, but it is not a command to open fire.
        internal static bool ObservingOnly(AiActorController observer, Actor target)
        {
            var squad = observer != null ? observer.squad : null;
            return squad != null && target != null && !squad.MayEngageTarget(target) && !observer.IsTakingFire();
        }

        internal static bool GroundCombatTarget(AiActorController observer, Actor target)
        {
            return Relevant(observer, target) && !IsAircraft(target) && !ObservingOnly(observer, target);
        }

        internal static bool HasGroundCombatContact(Squad squad)
        {
            if (squad == null || squad.aiMembers == null) { return false; }
            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai != null && ai.actor != null && !ai.actor.dead && ai.HasSpottedTarget() &&
                    GroundCombatTarget(ai, ai.GetTarget())) { return true; }
            }
            return false;
        }

        private static Vehicle SourceAircraft(Actor source, Weapon weapon)
        {
            var vehicle = weapon != null ? weapon.GetComponentInParent<Vehicle>() : null;
            if (vehicle == null) { vehicle = VehicleOf(source); }
            return vehicle != null && vehicle.IsAircraft() ? vehicle : null;
        }

        private static void RememberAttack(Vehicle aircraft, Vector3 at)
        {
            for (int i = AirAttacks.Count - 1; i >= 0; i--)
            {
                var attack = AirAttacks[i];
                if (attack.Aircraft == null || Time.time - attack.Time > AttackMemory)
                {
                    AirAttacks.RemoveAt(i);
                }
                else if (attack.Aircraft == aircraft && (attack.At - at).sqrMagnitude < 40f * 40f)
                {
                    attack.At = at;
                    attack.Time = Time.time;
                    return;
                }
            }
            if (AirAttacks.Count >= 64) { AirAttacks.RemoveAt(0); }
            AirAttacks.Add(new AirAttack { Aircraft = aircraft, At = at, Time = Time.time });
        }

        internal static void OnDamage(Actor victim, DamageInfo info)
        {
            if (!Lltb.On || victim == null || info.sourceActor == null ||
                info.sourceActor.team == victim.team || (info.healthDamage <= 0f && info.balanceDamage <= 0f)) { return; }
            var aircraft = SourceAircraft(info.sourceActor, info.sourceWeapon);
            if (aircraft != null) { RememberAttack(aircraft, victim.Position()); }
        }

        internal static void OnExplosion(ExplosionInfo info)
        {
            if (!Lltb.On || info.sourceActor == null || info.configuration == null) { return; }
            var aircraft = SourceAircraft(info.sourceActor, info.sourceWeapon);
            var config = info.configuration;
            if (aircraft == null || Mathf.Max(config.damage, config.balanceDamage) < 10f) { return; }
            float radius = Mathf.Max(config.damageRange, config.balanceRange);
            if (radius <= 0f) { return; } // smoke and cosmetic effects do not establish danger
            // Store the impact, not the bomber's position: only nearby observers may use it.
            RememberAttack(aircraft, info.point);
        }

        internal static void OnProjectileMoved(Projectile projectile, Vector3 from, Vector3 to)
        {
            if (!Lltb.On || projectile == null || projectile.killCredit == null) { return; }
            var player = LocalPlayer.actor;
            if (player == null || player.dead || projectile.killCredit.team == player.team) { return; }
            // This is the per-projectile hot path; do not walk the component hierarchy for every
            // infantry round on every frame. Blasts/damage still resolve weapons after a pilot exits.
            var aircraft = VehicleOf(projectile.killCredit);
            if (aircraft == null || !aircraft.IsAircraft()) { return; }
            var squad = LocalPlayer.controller != null ? LocalPlayer.controller.playerSquad : null;
            if (NearSegment(player, from, to)) { RememberAttack(aircraft, player.Position()); return; }
            if (squad == null) { return; }
            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai != null && ai.actor != null && !ai.actor.dead && NearSegment(ai.actor, from, to))
                {
                    RememberAttack(aircraft, ai.actor.Position());
                    return;
                }
            }
        }

        private static bool NearSegment(Actor actor, Vector3 from, Vector3 to)
        {
            Vector3 segment = to - from;
            float length = segment.sqrMagnitude;
            if (length < 0.0001f) { return false; }
            Vector3 body = actor.CenterPosition();
            float t = Mathf.Clamp01(Vector3.Dot(body - from, segment) / length);
            return (body - (from + segment * t)).sqrMagnitude <= 12f * 12f;
        }
    }
}
