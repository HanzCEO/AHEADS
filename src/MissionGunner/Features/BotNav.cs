using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using Pathfinding;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Feature 3: bot navigation stabiliser.
    ///
    /// Ravenfield's infantry AI has four behaviours that read as "frantic" in play:
    ///
    ///   1. <c>AiActorController.Goto</c> starts a fresh A* path whenever the requested destination
    ///      is more than 2 m from the current path end. Several callers run every frame
    ///      (<c>AiTrack</c>, patrol/order code, <c>GotoCheckCachedTargetNode</c>), so a moving
    ///      target or an unreachable destination can produce a path request every frame.
    ///   2. <c>AiTrack</c> chases <c>ExtrapolateLastSeenTargetPosition(2f)</c>. That projects the
    ///      target's last velocity seconds into the future, so the destination slides even though
    ///      the bot has not seen the target for a while, and every slide is another repath.
    ///   3. <c>StrafeTarget</c> picks a random side and immediately pathfinds 2 m sideways. As soon
    ///      as its 1.4-3 s action ends it picks again, which is the close-range left-right shuffle.
    ///   4. <c>Velocity</c> points straight at the current waypoint, so movement direction snaps at
    ///      every path corner while the body turns much more slowly.
    ///
    /// This class does not replace the AI. It adds a small governor in front of those four
    /// behaviours: a per-bot path-request cooldown with a deadzone and failure backoff, a clamp on
    /// the chase lead, a pause between strafes, and a turn-rate limit on infantry movement. It also
    /// counts the problems it sees so a bad map or order can be identified from the log.
    /// </summary>
    internal static class BotNav
    {
        internal static void StopMovement(AiActorController bot)
        {
            // Cancel the pending calculation as well as the active route so its callback cannot
            // put a holding bot back on the old path.
            var seeker = bot.GetComponent<Seeker>();
            if (seeker != null) { seeker.CancelCurrentPathRequest(); }
            bot.CancelPath(true);
        }

        internal static ConfigEntry<bool> Enabled;

        /// <summary>Enabled, and the "Bot Navigation" box on the "AHEADS: Bot Mechanics" mutator is ticked.</summary>
        internal static bool On
        {
            get { return Enabled.Value && Mutators.Active(Mutators.Feature.BotNavigation); }
        }

        internal static Mutators.Setting<float> PathCooldown;
        internal static Mutators.Setting<float> RepathDeadzone;
        internal static Mutators.Setting<float> FailedPathBackoff;
        internal static Mutators.Setting<float> ChaseLeadLimit;
        internal static Mutators.Setting<float> StrafeCooldown;
        internal static Mutators.Setting<float> TurnRate;
        internal static Mutators.Setting<bool> Diagnostic;

        private const float Never = -9999f;

        /// <summary>A heading change bigger than this is a corner, not a wobble, and is not blended.</summary>
        private const float SharpTurn = 50f;

        // A bot that has a path, wants to move, and has not moved for this long is stuck on
        // something. Its path is dropped so the AI asks for a fresh one.
        private const float StuckSeconds = 2f;
        private const float StuckDistance = 0.6f;

        private sealed class State
        {
            internal Vector3 LastDestination;
            internal float LastRequestTime = Never;
            internal float LastFailureTime = Never;
            internal Vector3 LastFailureDestination;
            internal bool HasPendingDestination;
            internal Vector3 PendingDestination;
            internal int RequestCount;
            internal float RequestWindowStart = Never;
            internal bool LoggedStorm;

            internal Vector3 SmoothedDirection;
            internal Vector3 DesiredDirection;
            internal int SmoothedFrame = -1;
            internal float LastVelocityTime = Never;

            internal float NextStrafeTime;
            internal bool StrafePending;

            internal Vector3 LastMoveDirection;
            internal float LastMoveTime = Never;
            internal int ReversalCount;
            internal float ReversalWindowStart = Never;
            internal bool LoggedReversal;

            internal float StuckCheckTime = Never;
            internal Vector3 StuckCheckPosition;
            internal bool LoggedStuck;

            internal float AllowImmediateUntil;

            internal float StuckSince;
            internal Vector3 StuckFrom;
            internal float LastUnstick = Never;
        }

        private static readonly Dictionary<int, State> States = new Dictionary<int, State>();

        private static FieldInfo _lastSeenField;
        private static FieldInfo _lastSeenVelocityField;
        private static FieldInfo _lastSeenTimeField;
        private static FieldInfo _strafeActionField;
        private static int _loggedStorms;
        private static int _loggedFailures;
        private static int _loggedReversals;
        private static int _loggedStuck;
        private static int _loggedStuckRecovery;

        internal static void Reset()
        {
            States.Clear();
            _loggedStorms = 0;
            _loggedFailures = 0;
            _loggedReversals = 0;
            _loggedStuck = 0;
            _loggedStuckRecovery = 0;
        }

        internal static void OnSpawn(AiActorController bot)
        {
            if (bot == null)
            {
                return;
            }

            States.Remove(Key(bot));
        }

        internal static void OnPathCancelled(AiActorController bot)
        {
            if (bot == null || !On)
            {
                return;
            }

            // CancelPath is normally followed immediately by a new Goto (stuck recovery, cover
            // change, vehicle entry). Do not make that new order wait for the cooldown.
            GetState(bot).AllowImmediateUntil = Time.time + 0.15f;
            ResetMovement(bot);
        }

        /// <summary>
        /// Called from the private <c>Goto(GotoRequest, bool)</c> overload, which every public Goto
        /// path ends up in. Returning false prevents the A* request before it is started.
        /// </summary>
        internal static bool ShouldAllowPathRequest(AiActorController bot, Vector3 destination,
                                                    bool isMovementOverride)
        {
            if (!On || isMovementOverride || bot == null || bot.actor == null)
            {
                return true;
            }

            // Moving to a cover point is a one-shot order: EnterCover sets the cover and only
            // calls Goto once, so dropping that request would leave the bot standing in the open
            // while believing it is in temporary cover.
            if (bot.IsMovingToCover())
            {
                return true;
            }

            Squad squad = bot.GetSquad();
            if (squad != null)
            {
                // Passenger pickup and player move orders are also issued once. They must not be
                // swallowed by the governor, or the whole squad silently stays put.
                if (squad.pickingUpPassengers || bot.isCompletingPlayerMoveOrder)
                {
                    return true;
                }

                // Repair is issued once per order; only bypass while still travelling to the
                // vehicle, not after the bot has arrived.
                if (squad.order != null && squad.order.type == Order.OrderType.Repair &&
                    bot.targetRepairVehicle != null && !bot.IsRepairing())
                {
                    return true;
                }
            }

            var state = GetState(bot);
            float now = Time.time;

            if (now <= state.AllowImmediateUntil)
            {
                state.AllowImmediateUntil = 0f;
                return true;
            }

            // A failed path is the worst case: unreachable patrol points and failed chase
            // destinations are retried every frame otherwise. Back off for a moment.
            if (now - state.LastFailureTime < FailedPathBackoff.Value)
            {
                return false;
            }

            float deadzone = RepathDeadzone.Value;
            float deltaSqr = (destination - state.LastDestination).sqrMagnitude;

            // A genuinely different order is allowed through immediately, so responding to a new
            // objective does not feel laggy.
            float urgent = deadzone * 4f;
            if (deltaSqr > urgent * urgent)
            {
                return true;
            }

            return now - state.LastRequestTime >= PathCooldown.Value;
        }

        internal static void SetPendingDestination(AiActorController bot, Vector3 destination)
        {
            if (!On || bot == null)
            {
                return;
            }

            var state = GetState(bot);
            state.PendingDestination = destination;
            state.HasPendingDestination = true;
        }

        /// <summary>
        /// Returns the destination the prefix settled on (it may have clamped the chase lead) and
        /// clears it, so a request that never started a path cannot leak into the next one.
        /// </summary>
        internal static Vector3 TakePendingDestination(AiActorController bot, Vector3 fallback)
        {
            if (!On || bot == null)
            {
                return fallback;
            }

            var state = GetState(bot);
            if (!state.HasPendingDestination)
            {
                return fallback;
            }

            state.HasPendingDestination = false;
            return state.PendingDestination;
        }

        internal static void CommitPathRequest(AiActorController bot, Vector3 destination)
        {
            if (!On || bot == null)
            {
                return;
            }

            var state = GetState(bot);
            float now = Time.time;

            state.LastDestination = destination;
            state.LastRequestTime = now;

            if (now - state.RequestWindowStart > 1f)
            {
                state.RequestWindowStart = now;
                state.RequestCount = 0;
                state.LoggedStorm = false;
            }

            state.RequestCount++;

            if (Diagnostic.Value && state.RequestCount >= 6 && !state.LoggedStorm)
            {
                state.LoggedStorm = true;
                if (_loggedStorms++ < 20)
                {
                    MissionGunnerPlugin.Log.LogInfo(
                        "bot nav: actor " + ActorKey(bot) + " started " + state.RequestCount +
                        " paths in one second (destination " + Format(destination) + ")");
                }
            }
        }

        internal static void NotePathResult(AiActorController bot, Path path)
        {
            if (!On || bot == null || path == null)
            {
                return;
            }

            var state = GetState(bot);

            if (!path.error)
            {
                state.LastFailureTime = Never;
                return;
            }

            state.LastFailureTime = Time.time;
            state.LastFailureDestination = bot.lastGotoRequest.destination;

            if (Diagnostic.Value && _loggedFailures++ < 20)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "bot nav: actor " + ActorKey(bot) + " path failed to " +
                    Format(state.LastFailureDestination) + "; waiting " +
                    FailedPathBackoff.Value.ToString("0.0") + "s before retrying");
            }
        }

        /// <summary>
        /// Clamps how far a bot may project a target it cannot see. Vanilla asks for a two-second
        /// extrapolation on top of the time already elapsed, so the point can run far ahead of the
        /// last real sighting and pull the bot away from where the player actually went.
        /// </summary>
        internal static void ClampChaseDestination(AiActorController bot, ref Vector3 destination)
        {
            if (!On || bot == null || bot.actor == null)
            {
                return;
            }

            float limit = ChaseLeadLimit.Value;
            if (limit < 0f)
            {
                return;
            }

            Vector3 lastSeen = LastSeenPosition(bot);
            Vector3 delta = destination - lastSeen;

            if (limit <= 0f)
            {
                destination = lastSeen;
                return;
            }

            if (delta.sqrMagnitude > limit * limit)
            {
                destination = lastSeen + delta.normalized * limit;
            }
        }

        /// <summary>
        /// Fallback for the chase clamp: <c>ExtrapolateLastSeenTargetPosition</c> is small enough
        /// that Mono may inline it into the AiTrack coroutine, in which case patching the method
        /// alone does nothing. This recognises the resulting Goto request by matching it against
        /// the same extrapolated point and clamps the destination before the path is started.
        /// </summary>
        internal static void ClampChaseRequest(AiActorController bot, ref Vector3 destination)
        {
            if (!On || bot == null || bot.actor == null || bot.target == null)
            {
                return;
            }

            if (!bot.HasSpottedTarget())
            {
                return;
            }

            // AiTrack only chases on foot; a seated bot's destination belongs to its vehicle AI.
            if (bot.actor.IsSeated())
            {
                return;
            }

            float limit = ChaseLeadLimit.Value;
            if (limit < 0f)
            {
                return;
            }

            Vector3 lastSeen = LastSeenPosition(bot);
            float deltaFromSight = (destination - lastSeen).sqrMagnitude;

            // A destination already inside the allowed lead cannot need clamping. This avoids the
            // extra field reads for ordinary orders while still checking real chase requests.
            float allowed = limit + 2f;
            if (deltaFromSight <= allowed * allowed)
            {
                return;
            }

            Vector3 lastVelocity = LastSeenVelocity(bot);
            float elapsed = Time.time - LastSeenTime(bot) + 2f;
            if (elapsed < 0f)
            {
                elapsed = 0f;
            }

            Vector3 predicted = lastSeen + lastVelocity * elapsed;
            Vector3 match = destination - predicted;

            // Only touch requests that are actually the AiTrack chase request. A normal order can
            // be anywhere, but this one lands on the extrapolated last-seen point.
            if (match.sqrMagnitude > 4f)
            {
                return;
            }

            if (limit <= 0f)
            {
                destination = lastSeen;
                return;
            }

            Vector3 lead = predicted - lastSeen;
            if (lead.sqrMagnitude > limit * limit)
            {
                destination = lastSeen + lead.normalized * limit;
            }
        }

        /// <summary>Pauses combat strafing after each strafe so bots stop shuffling every 1.4 s.</summary>
        internal static bool ShouldStrafe(AiActorController bot)
        {
            if (!On || StrafeCooldown.Value <= 0f || bot == null)
            {
                return true;
            }

            var state = GetState(bot);
            float now = Time.time;

            if (now < state.NextStrafeTime)
            {
                state.StrafePending = false;
                return false;
            }

            state.StrafePending = true;
            return true;
        }

        /// <summary>
        /// Runs after a strafe actually starts. The pause is measured from the end of the vanilla
        /// strafe action, not from its start - a fixed delay from the start would expire while the
        /// 1.4-3 s strafe is still running and add no pause at all.
        /// </summary>
        internal static void NoteStrafeStarted(AiActorController bot)
        {
            if (!On || StrafeCooldown.Value <= 0f || bot == null)
            {
                return;
            }

            var state = GetState(bot);
            if (!state.StrafePending)
            {
                return;
            }

            state.StrafePending = false;

            float remaining = 0f;

            if (_strafeActionField == null)
            {
                _strafeActionField = typeof(AiActorController).GetField(
                    "strafeAction",
                    BindingFlags.Instance | BindingFlags.NonPublic);
            }

            if (_strafeActionField != null)
            {
                object boxed = _strafeActionField.GetValue(bot);
                if (boxed is TimedAction)
                {
                    remaining = ((TimedAction)boxed).Remaining();
                }
            }

            if (remaining < 0f)
            {
                remaining = 0f;
            }

            state.NextStrafeTime = Time.time + remaining +
                                   StrafeCooldown.Value * UnityEngine.Random.Range(0.85f, 1.2f);
        }

        internal static void ResetMovement(AiActorController bot)
        {
            State state;
            if (States.TryGetValue(Key(bot), out state))
            {
                state.SmoothedFrame = -1;
                state.LastVelocityTime = Never;
                state.StuckSince = 0f;
            }
        }

        /// <summary>
        /// Limits how fast an infantry bot's movement direction can change. The actor body already
        /// turns slowly, so without this the legs slide sideways whenever a waypoint flips.
        /// </summary>
        internal static Vector3 SmoothVelocity(AiActorController bot, Vector3 velocity)
        {
            if (!On || TurnRate.Value <= 0f || velocity.sqrMagnitude < 0.0001f)
            {
                ResetMovement(bot);
                return velocity;
            }

            var state = GetState(bot);
            float speed = velocity.magnitude;
            Vector3 desired = velocity / speed;

            // Apply the turn budget once per frame. The game can advance a waypoint during a
            // velocity query, so a new heading in the same frame must use the latest direction.
            if (state.SmoothedFrame == Time.frameCount)
            {
                if ((state.DesiredDirection - desired).sqrMagnitude > 0.0001f)
                {
                    state.DesiredDirection = desired;
                    state.SmoothedDirection = desired;
                }

                return state.SmoothedDirection * speed;
            }

            float now = Time.time;
            bool resumed = now - state.LastVelocityTime > 0.35f;
            if (resumed)
            {
                state.StuckSince = 0f;
            }

            // Preserve the updated game's precise waypoint arrival and slope traversal.
            float remaining = (bot.currentWaypoint - bot.actor.Position()).ToGround().magnitude;
            if (resumed || (bot.HasPath() && remaining < Mathf.Max(0.35f, speed * Time.deltaTime * 2f)))
            {
                state.SmoothedDirection = desired;
            }
            else
            {
                float dt = Mathf.Min(Time.deltaTime, 0.1f);
                float maxRadians = TurnRate.Value * Mathf.Deg2Rad * dt;
                Vector3 turned = Vector3.RotateTowards(state.SmoothedDirection, desired, maxRadians, 0f);

                // Smoothing rounds a corner, and rounding a corner walks into it: the leg the bot is
                // about to walk is clear, the diagonal between the two is not. A heading change too
                // big to be a wobble is a corner, so it is taken exactly, not blended through.
                if (Vector3.Angle(turned, desired) > SharpTurn)
                {
                    turned = desired;
                }

                state.SmoothedDirection = turned;
            }

            state.LastVelocityTime = now;
            state.SmoothedFrame = Time.frameCount;
            state.DesiredDirection = desired;

            if (Diagnostic.Value)
            {
                TrackDiagnostics(bot, state, desired, now);
            }

            RecoverIfStuck(bot, state, now);

            return state.SmoothedDirection * speed;
        }

        /// <summary>
        /// A bot that wants to walk and has not moved for a couple of seconds is on something - a
        /// wall it walked into, a ledge, a corner its route cut. Rather than leaving it there for the
        /// rest of the match, its path is dropped so the AI asks for a new one; the cancellation also
        /// lets that request through the cooldown immediately.
        /// </summary>
        private static void RecoverIfStuck(AiActorController bot, State state, float now)
        {
            if (!bot.HasPath() || bot.IsGroupedUp())
            {
                state.StuckSince = 0f;
                return;
            }

            Vector3 position = bot.actor.Position();

            if (state.StuckSince <= 0f)
            {
                state.StuckSince = now;
                state.StuckFrom = position;
                return;
            }

            if (now - state.StuckSince < StuckSeconds)
            {
                return;
            }

            Vector3 moved = position - state.StuckFrom;
            moved.y = 0f;

            state.StuckSince = now;
            state.StuckFrom = position;

            if (moved.magnitude >= StuckDistance || now < state.LastUnstick + 1f)
            {
                return;
            }

            state.LastUnstick = now;
            bot.CancelPath(false);

            if (_loggedStuckRecovery++ < 20)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "bot nav: actor " + ActorKey(bot) + " was stuck; dropped its path so it re-routes");
            }
        }

        private static void TrackDiagnostics(AiActorController bot, State state, Vector3 desired,
                                             float now)
        {
            // A bot whose desired heading flips repeatedly in a short window is the visual
            // signature of a destination that keeps changing under it.
            if (state.LastMoveTime != Never && now - state.LastMoveTime < 0.35f &&
                state.LastMoveDirection.sqrMagnitude > 0.1f)
            {
                if (Vector3.Dot(state.LastMoveDirection, desired) < -0.5f)
                {
                    if (now - state.ReversalWindowStart > 2f)
                    {
                        state.ReversalWindowStart = now;
                        state.ReversalCount = 0;
                        state.LoggedReversal = false;
                    }

                    state.ReversalCount++;

                    if (state.ReversalCount >= 4 && !state.LoggedReversal)
                    {
                        state.LoggedReversal = true;
                        if (_loggedReversals++ < 20)
                        {
                            MissionGunnerPlugin.Log.LogInfo(
                                "bot nav: actor " + ActorKey(bot) + " reversed heading " +
                                state.ReversalCount + " times in two seconds");
                        }
                    }
                }
            }

            state.LastMoveDirection = desired;
            state.LastMoveTime = now;

            // Stuck detection: it has a path and wants to move, but its position barely changes.
            if (state.StuckCheckTime == Never)
            {
                state.StuckCheckTime = now;
                state.StuckCheckPosition = bot.actor.Position();
                return;
            }

            if (now - state.StuckCheckTime < 1.5f)
            {
                return;
            }

            Vector3 moved = bot.actor.Position() - state.StuckCheckPosition;
            moved.y = 0f;

            if (bot.HasPath() && desired.sqrMagnitude > 0.1f && moved.magnitude < 0.4f &&
                !state.LoggedStuck)
            {
                state.LoggedStuck = true;
                if (_loggedStuck++ < 20)
                {
                    MissionGunnerPlugin.Log.LogInfo(
                        "bot nav: actor " + ActorKey(bot) + " is stuck on a path (moved " +
                        moved.magnitude.ToString("0.00") + "m in 1.5s)");
                }
            }
            else if (moved.magnitude > 1f)
            {
                state.LoggedStuck = false;
            }

            state.StuckCheckTime = now;
            state.StuckCheckPosition = bot.actor.Position();
        }

        private static State GetState(AiActorController bot)
        {
            int key = Key(bot);

            State state;
            if (!States.TryGetValue(key, out state))
            {
                state = new State();
                States[key] = state;
            }

            return state;
        }

        private static int Key(AiActorController bot)
        {
            if (bot.actor != null && bot.actor.actorIndex >= 0)
            {
                return bot.actor.actorIndex;
            }

            return bot.GetInstanceID();
        }

        private static int ActorKey(AiActorController bot)
        {
            if (bot.actor != null)
            {
                return bot.actor.actorIndex;
            }

            return -1;
        }

        private static Vector3 LastSeenPosition(AiActorController bot)
        {
            if (_lastSeenField == null)
            {
                _lastSeenField = typeof(AiActorController).GetField(
                    "lastSeenTargetPosition",
                    BindingFlags.Instance | BindingFlags.NonPublic);
            }

            if (_lastSeenField == null)
            {
                return bot.actor.Position();
            }

            return (Vector3)_lastSeenField.GetValue(bot);
        }

        private static Vector3 LastSeenVelocity(AiActorController bot)
        {
            if (_lastSeenVelocityField == null)
            {
                _lastSeenVelocityField = typeof(AiActorController).GetField(
                    "lastSeenTargetVelocity",
                    BindingFlags.Instance | BindingFlags.NonPublic);
            }

            if (_lastSeenVelocityField == null)
            {
                return Vector3.zero;
            }

            return (Vector3)_lastSeenVelocityField.GetValue(bot);
        }

        private static float LastSeenTime(AiActorController bot)
        {
            if (_lastSeenTimeField == null)
            {
                _lastSeenTimeField = typeof(AiActorController).GetField(
                    "lastSeenTargetTimestamp",
                    BindingFlags.Instance | BindingFlags.NonPublic);
            }

            if (_lastSeenTimeField == null)
            {
                return Time.time;
            }

            return (float)_lastSeenTimeField.GetValue(bot);
        }

        private static string Format(Vector3 position)
        {
            return position.x.ToString("0") + "," + position.y.ToString("0") + "," +
                   position.z.ToString("0");
        }
    }
}
