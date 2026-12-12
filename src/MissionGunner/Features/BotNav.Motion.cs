using UnityEngine;

namespace MissionGunner
{
    internal static partial class BotNav
    {
        private const float Acceleration = 11f;
        private const float Braking = 18f;
        private const float ArrivalSpeed = 0.8f;
        private const float MovingAnimationSpeed = 0.25f;
        private const float StandDelay = 0.12f;
        private const float MinSteeringDot = 0.819f; // Up to 35 degrees off the path leg.
        private const int GroundMask = 2232321; // Actor.UpdateMovement ground projection.
        private const int ObstacleMask = GroundMask | (1 << 23); // Include AI path blockers.

        private struct Motion
        {
            internal int Frame;
            internal float Time;
            internal Vector3 Position;
            internal Vector3 Heading;
            internal Vector3 Velocity;
            internal bool SprintGait;
        }

        private static bool SmoothMovement { get { return On && TurnRate.Value > 0f; } }

        internal static void ResetMovement(AiActorController bot)
        {
            State state;
            if (States.TryGetValue(Key(bot), out state))
            {
                state.Motion = new Motion { Frame = -1 };
                state.StuckSince = 0f;
            }
        }

        internal static Vector3 StopGroundMovement(AiActorController bot, Vector3 velocity)
        {
            ResetMovement(bot);
            if (SmoothMovement)
            {
                // The animator still needs this frame's zero even if the AI has a queued path.
                GetState(bot).Motion.Frame = Time.frameCount;
            }
            return velocity;
        }

        internal static Vector3 SmoothVelocity(AiActorController bot, Vector3 velocity, int waypoint,
                                               bool keepSpeedLimit, bool recoverStuck)
        {
            if (!SmoothMovement || Mathf.Abs(velocity.y) > 0.001f)
            {
                ResetMovement(bot);
                return velocity;
            }

            // Velocity can return the previous leg on the call that advances the waypoint.
            // Once the path is done, prevent that final sample from stepping beyond its endpoint.
            var path = bot.vectorPath;
            if (!bot.HasPath() || path == null || waypoint < 0 || waypoint >= path.Count)
            {
                return StopGroundMovement(bot, Vector3.zero);
            }

            var state = GetState(bot);
            int frame = Time.frameCount;
            Motion previous = state.Motion;
            if (previous.Frame == frame)
            {
                return previous.Velocity;
            }

            Vector3 position = bot.actor.Position();
            Vector3 destination = path[waypoint];
            Vector3 delta = destination - position;
            Vector3 flat = delta.ToGround();
            float remaining = flat.magnitude;
            if (remaining < 0.001f || velocity.sqrMagnitude < 0.0001f)
            {
                return StopGroundMovement(bot, Vector3.zero);
            }

            Vector3 desired = flat / remaining;
            float now = Time.time;
            bool continuous = previous.Heading.sqrMagnitude > 0.5f &&
                              now - previous.Time <= 0.25f &&
                              (position - previous.Position).sqrMagnitude < 6.25f;
            if (!continuous || !recoverStuck)
            {
                state.StuckSince = 0f;
            }
            if (recoverStuck && RecoverIfStuck(bot, state, now))
            {
                return StopGroundMovement(bot, Vector3.zero);
            }
            if (Diagnostic.Value)
            {
                TrackDiagnostics(bot, state, desired, now);
            }

            float dt = Mathf.Min(Time.deltaTime, 0.1f);
            float requested = velocity.magnitude;
            float stanceLimit = bot.actor.stance == Actor.Stance.Prone ? 1f :
                                bot.actor.stance == Actor.Stance.Crouch ? 2f : float.PositiveInfinity;
            stanceLimit *= Mathf.Max(0.01f, bot.actor.speedMultiplier);
            float gaitLimit = keepSpeedLimit ? Mathf.Min(stanceLimit, requested) : stanceLimit;

            Vector3 leg = destination - bot.lastWaypoint;
            float grade = Mathf.Abs(leg.y) / Mathf.Max(0.35f, leg.ToGround().magnitude);
            float slopePace = 1f - 0.28f * Mathf.InverseLerp(0.25f, 0.85f, grade);
            float target = Mathf.Min(requested * slopePace, gaitLimit);
            float exitSpeed = ArrivalSpeed;
            if (waypoint + 1 < path.Count)
            {
                Vector3 next = (path[waypoint + 1] - destination).ToGround().normalized;
                Vector3 incoming = leg.ToGround().normalized;
                exitSpeed = target * TurnPace(Vector3.Dot(incoming, next));
            }
            float routeLimit = BrakingLimit(remaining, exitSpeed);
            target = Mathf.Min(target, routeLimit);
            float speed = ApproachPace(continuous ? previous.Velocity.magnitude : 0f, target, dt);
            speed = Mathf.Min(speed, Mathf.Min(gaitLimit, routeLimit));

            Vector3 heading = continuous ?
                Vector3.RotateTowards(previous.Heading, desired, TurnRate.Value * Mathf.Deg2Rad * dt, 0f) :
                desired;
            float alignment = Vector3.Dot(heading, desired);
            bool exact = remaining <= Mathf.Max(0.3f, speed * dt * 2f) || alignment < MinSteeringDot;
            if (!exact && alignment < 0.9998f)
            {
                exact = !SteeringIsSupported(position, heading, delta.y / remaining, speed, remaining);
            }
            if (alignment < 0.96f)
            {
                speed = Mathf.Min(speed, Mathf.Max(ArrivalSpeed, requested * TurnPace(alignment)));
            }
            Vector3 result = (exact ? desired : heading) * speed;
            state.Motion = new Motion
            {
                Frame = frame,
                Time = now,
                Position = position,
                Heading = heading,
                Velocity = result,
                SprintGait = bot.IsSprinting() && speed >= (continuous && previous.SprintGait ? 4.05f : 4.5f)
            };
            return result;
        }

        private static float ApproachPace(float speed, float target, float dt)
        {
            return Mathf.MoveTowards(speed, target, (speed < target ? Acceleration : Braking) * dt);
        }

        private static float BrakingLimit(float distance, float exitSpeed)
        {
            return Mathf.Sqrt(exitSpeed * exitSpeed + 2f * Braking * Mathf.Max(0f, distance - 0.12f));
        }

        private static float TurnPace(float dot)
        {
            return Mathf.Lerp(0.32f, 1f, Mathf.InverseLerp(-0.1f, 0.96f, dot));
        }

        private static bool SteeringIsSupported(Vector3 position, Vector3 heading, float grade,
                                                float speed, float remaining)
        {
            float reach = Mathf.Min(remaining, Mathf.Clamp(speed * 0.14f, 0.3f, 0.75f));
            float expectedHeight = position.y + Mathf.Clamp(grade * reach, -0.5f, 0.5f);
            Vector3 ahead = position + heading * reach;
            ahead.y = expectedHeight;
            RaycastHit ground;
            if (!Physics.Raycast(ahead + Vector3.up * 0.55f, Vector3.down, out ground, 0.95f,
                                 GroundMask, QueryTriggerInteraction.Ignore) || ground.normal.y < 0.55f)
            {
                return false;
            }

            Vector3 foot = ground.point;
            return !Physics.Linecast(position + Vector3.up * 0.55f, foot + Vector3.up * 0.55f,
                                     ObstacleMask, QueryTriggerInteraction.Ignore);
        }

        internal static bool AllowStanceChange(AiActorController bot, Actor.Stance stance)
        {
            if (!SmoothMovement || BotDirector.NativeTraversal(bot))
            {
                return true;
            }

            var state = GetState(bot);
            if (stance != Actor.Stance.Stand)
            {
                state.LastStandRequestFrame = -2;
                return true;
            }

            // Going low is a director decision and is immediate when a policy asks for it. Standing
            // up still requires a continuous request, so a cover hide cannot flicker at the weapon's
            // cooldown rate.
            int frame = Time.frameCount;
            if (state.LastStandRequestFrame < frame - 1)
            {
                state.StandRequestedAt = Time.time;
            }
            state.LastStandRequestFrame = frame;
            return Time.time - state.StandRequestedAt >= StandDelay;
        }

        internal static void ApplyGaitAnimation(Actor actor)
        {
            var bot = actor.controller as AiActorController;
            Motion motion;
            if (bot == null || actor.animator == null || !TryGetGait(bot, out motion))
            {
                return;
            }

            if (motion.Velocity.sqrMagnitude < MovingAnimationSpeed * MovingAnimationSpeed)
            {
                actor.animator.SetBool(Actor.ANIM_PAR_MOVING, false);
            }
            actor.animator.SetBool(Actor.ANIM_PAR_SPRINTING,
                motion.SprintGait && actor.stance == Actor.Stance.Stand);
        }

        internal static bool UseSprintPose(AiActorController bot, bool vanilla)
        {
            Motion motion;
            return TryGetGait(bot, out motion) ?
                motion.SprintGait && bot.actor.stance == Actor.Stance.Stand : vanilla;
        }

        private static bool TryGetGait(AiActorController bot, out Motion motion)
        {
            State state;
            if (SmoothMovement && States.TryGetValue(Key(bot), out state) &&
                state.Motion.Frame == Time.frameCount && !BotDirector.NativeTraversal(bot))
            {
                motion = state.Motion;
                return true;
            }

            motion = default(Motion);
            return false;
        }
    }
}
