using System;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace MissionGunner
{
    internal static partial class VehicleSense
    {
        internal const string NaturalId = "predictiveInfantryAvoidance";
        private const int TerrainAndCover = 8388609;
        private const float PredictionTime = 2f;
        private const float ScanInterval = 0.12f;

        private sealed class DrivingState
        {
            internal Vehicle Vehicle;
            internal Vector3 ProgressOrigin;
            internal float ProgressSince;
            internal float RecoverUntil;
            internal Vector2 Escape;
            internal float NextRecovery;
            internal float NextScan;
            internal bool Yielding;
            internal float YieldStarted;
            internal float Steering;
            internal float ThrottleLimit;
        }

        private static readonly ConditionalWeakTable<AiActorController, DrivingState> Driving =
            new ConditionalWeakTable<AiActorController, DrivingState>();
        private static readonly Action<AiActorController> RecalculatePath = AccessTools.MethodDelegate<Action<AiActorController>>(
            AccessTools.Method(typeof(AiActorController), "RecalculatePath"));

        internal static bool On { get { return Mutators.Active(Mutators.Feature.VehicleSense); } }
        internal static bool Natural { get { return Mutators.Bool(Mutators.Feature.VehicleSense, NaturalId, true); } }

        internal static Vehicle GroundVehicle(Actor actor)
        {
            var seat = actor != null && !actor.dead ? actor.seat : null;
            var vehicle = seat != null ? seat.vehicle : null;
            return vehicle != null && !vehicle.dead && !vehicle.IsAircraft() && !vehicle.IsWatercraft() ? vehicle : null;
        }

        internal static bool Drive(AiActorController driver, bool waiting, ref Vector2 input)
        {
            if (!On) { return false; }
            var vehicle = GroundVehicle(driver.actor);
            if (vehicle == null || vehicle.isTurret || vehicle.Driver() != driver.actor) { return false; }
            var state = Driving.GetOrCreateValue(driver);
            float now = Time.time;
            if (state.Vehicle != vehicle)
            {
                Driving.Remove(driver);
                state = Driving.GetOrCreateValue(driver);
                state.Vehicle = vehicle;
                TrackProgress(state, vehicle.transform.position, now);
            }

            float speed = vehicle.LocalVelocity().z;
            bool mayMove = driver.HasPath() && !waiting && !driver.ForceStopVehicle();
            bool recovering = Recover(driver, vehicle, state, mayMove, now, ref input);
            if (!Natural)
            {
                state.Yielding = false;
                state.NextScan = 0f;
                return recovering;
            }

            if (now >= state.NextScan)
            {
                state.NextScan = now + ScanInterval;
                PredictTraffic(driver.actor, vehicle, state, speed, input);
            }
            if (!state.Yielding) { return recovering; }

            TrackProgress(state, vehicle.transform.position, now);
            if (state.ThrottleLimit == 0f)
            {
                // Opposite throttle brakes while rolling. At rest, zero input keeps the vehicle stopped.
                input = new Vector2(0f, Mathf.Abs(speed) > 0.6f ? -Mathf.Sign(speed) : 0f);
            }
            else
            {
                input.x = state.Steering;
                input.y = Mathf.Abs(speed) > 4f ? 0f : Mathf.Clamp(input.y, -state.ThrottleLimit, state.ThrottleLimit);
            }
            return true;
        }

        private static void TrackProgress(DrivingState state, Vector3 position, float now)
        {
            state.ProgressOrigin = position;
            state.ProgressSince = now;
        }

        private static bool Recover(AiActorController driver, Vehicle vehicle, DrivingState state, bool mayMove,
                                    float now, ref Vector2 input)
        {
            Vector3 position = vehicle.transform.position;
            if (!mayMove || driver.IsFollowingScriptedPath())
            {
                state.RecoverUntil = 0f;
                TrackProgress(state, position, now);
                return false;
            }

            if (state.RecoverUntil > now)
            {
                input = state.Escape;
                return true;
            }
            if (state.RecoverUntil > 0f)
            {
                state.RecoverUntil = 0f;
                TrackProgress(state, position, now);
                RecalculatePath(driver);
                return true;
            }

            Vector3 progress = position - state.ProgressOrigin;
            progress.y = 0f;
            bool stoppedByTraffic = state.Yielding && now - state.YieldStarted > 3f;
            if (progress.sqrMagnitude > 1.44f || (state.Yielding && !stoppedByTraffic) ||
                Mathf.Abs(input.y) + Mathf.Abs(input.x) < 0.35f)
            {
                TrackProgress(state, position, now);
                return false;
            }
            if ((!stoppedByTraffic && now - state.ProgressSince < 2.2f) || now < state.NextRecovery) { return false; }

            // Pick the clearer side of a short escape before asking for a route to the original destination.
            state.NextRecovery = now + 4f;
            float escapeDirection = input.y < -0.2f ? 1f : -1f;
            bool left = LaneClear(vehicle, -1f, escapeDirection);
            bool right = LaneClear(vehicle, 1f, escapeDirection);
            if (!left && !right)
            {
                RecalculatePath(driver);
                TrackProgress(state, position, now);
                return true;
            }

            float side = left && right ? (input.x > 0f ? -1f : 1f) : (left ? -1f : 1f);
            state.Escape = new Vector2(0.55f * side * escapeDirection, 0.5f * escapeDirection);
            state.RecoverUntil = now + 1.25f;
            state.NextScan = 0f;
            input = state.Escape;
            return true;
        }

        private static void PredictTraffic(Actor driver, Vehicle vehicle, DrivingState state, float speed, Vector2 input)
        {
            bool wasYielding = state.Yielding;
            state.Yielding = false;
            if (ActorManager.instance == null || driver.team < 0 || driver.team > 1) { return; }
            if (Mathf.Abs(speed) < 0.65f)
            {
                if (Mathf.Abs(input.y) < 0.1f) { return; }
                speed = input.y * 4f;
            }

            var allies = ActorManager.AliveActorsOnTeam(driver.team);
            var transform = vehicle.transform;
            float halfWidth = Mathf.Max(1.25f, vehicle.avoidanceSize.x) + 0.65f;
            float halfLength = Mathf.Max(1.7f, vehicle.avoidanceSize.y) + 0.8f;
            var extents = new Vector3(halfWidth, 2.6f, halfLength);
            float reach = halfLength + (Mathf.Abs(speed) + 9f) * PredictionTime;
            float lateralSpeed = speed * input.x * 0.32f;
            float maneuverSpeed = speed * 0.32f;
            float firstContact = float.PositiveInfinity;
            float leftContact = float.PositiveInfinity;
            float rightContact = float.PositiveInfinity;
            float crossingSide = 0f;
            for (int i = 0; i < allies.Count; i++)
            {
                Actor ally = allies[i];
                if (ally == null || ally == driver || ally.dead || ally.isDeactivated || ally.IsSeated()) { continue; }
                Vector3 offset = ally.Position() - transform.position;
                if (offset.sqrMagnitude > reach * reach) { continue; }
                Vector3 position = transform.InverseTransformDirection(offset);
                Vector3 motion = transform.InverseTransformDirection(ally.Velocity());
                // Moving away from someone already inside the extra bumper clearance should free the lane.
                if (Mathf.Abs(position.z) > halfLength - 0.8f && position.z * speed < 0f &&
                    position.z * (motion.z - speed) > 0f) { continue; }
                float contact = Contact(position, motion, lateralSpeed, speed, extents);
                if (contact < firstContact)
                {
                    firstContact = contact;
                    crossingSide = position.x + (motion.x - lateralSpeed) * contact;
                    if (Mathf.Abs(crossingSide) < 0.1f) { crossingSide = motion.x; }
                }
                leftContact = Mathf.Min(leftContact, Contact(position, motion, -maneuverSpeed, speed, extents));
                rightContact = Mathf.Min(rightContact, Contact(position, motion, maneuverSpeed, speed, extents));
            }
            if (firstContact > PredictionTime) { return; }

            state.Yielding = true;
            if (!wasYielding) { state.YieldStarted = Time.time; }
            state.ThrottleLimit = 0f;
            // Leave close crossings to braking. Farther out, steer only when the alternate path is clear.
            if (firstContact < 0.85f) { return; }
            float direction = Mathf.Sign(speed);
            bool leftClear = leftContact > PredictionTime && LaneClear(vehicle, -direction, direction);
            bool rightClear = rightContact > PredictionTime && LaneClear(vehicle, direction, direction);
            if (leftClear || rightClear)
            {
                float steer = leftClear && rightClear ? (crossingSide >= 0f ? -1f : 1f) : (leftClear ? -1f : 1f);
                state.Steering = 0.7f * steer;
                state.ThrottleLimit = 0.28f;
            }
        }

        private static bool LaneClear(Vehicle vehicle, float side, float direction)
        {
            var transform = vehicle.transform;
            Vector3 heading = (transform.forward * direction + transform.right * (0.7f * side)).normalized;
            Vector3 origin = transform.position + Vector3.up * 1.4f;
            float distance = Mathf.Max(3f, vehicle.avoidanceSize.y + 2f);
            RaycastHit hit;
            return !Physics.SphereCast(origin, Mathf.Max(0.45f, vehicle.avoidanceSize.x * 0.55f), heading,
                out hit, distance, TerrainAndCover, QueryTriggerInteraction.Ignore);
        }

        private static float Contact(Vector3 position, Vector3 motion, float lateralSpeed, float speed, Vector3 extents)
        {
            float enter = 0f;
            float exit = PredictionTime;
            return AcrossAxis(position.x, motion.x - lateralSpeed, extents.x, ref enter, ref exit) &&
                   AcrossAxis(position.y, motion.y, extents.y, ref enter, ref exit) &&
                   AcrossAxis(position.z, motion.z - speed, extents.z, ref enter, ref exit)
                ? enter : float.PositiveInfinity;
        }

        private static bool AcrossAxis(float position, float speed, float extent, ref float enter, ref float exit)
        {
            if (Mathf.Abs(speed) < 0.001f) { return Mathf.Abs(position) <= extent; }
            float first = (-extent - position) / speed;
            float last = (extent - position) / speed;
            enter = Mathf.Max(enter, Mathf.Min(first, last));
            exit = Mathf.Min(exit, Mathf.Max(first, last));
            return enter <= exit;
        }
    }
}
