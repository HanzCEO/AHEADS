using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// The one authority over what a bot is doing this frame.
    ///
    /// Every feature used to patch the same seams on its own. <c>Velocity()</c> was written by
    /// <see cref="Milsim"/> (holds and spacing) and by <see cref="BotNav"/> (direction smoothing);
    /// <c>IsMoving()</c> by <see cref="Milsim"/>; <c>UpdateSprintFlag()</c> by <see cref="Tactics"/>
    /// and <see cref="Milsim"/>; <c>Crouch()</c> by <see cref="RagdollStance"/> and
    /// <see cref="Suppression"/>. Each of those was reasonable alone. Together they arbitrated by
    /// luck, and three separate bugs came out of it:
    ///
    ///   * a bot held at zero velocity still reported <c>IsMoving() == true</c>, so it played a walk
    ///     cycle on the spot - the game drives the animation from that flag and never looks at the
    ///     velocity;
    ///   * a held element of a squad stalled the whole squad, because the followers path to
    ///     formation slots around the leader;
    ///   * a bot left holding the game's own <c>isDefaultMovementOverridden</c> was frozen for the
    ///     rest of the match.
    ///
    /// So the decision is made here, once, in a documented order, and every seam reads the answer
    /// back from here instead of computing its own. A feature is now a policy that says what it
    /// wants; it cannot contradict another one, because it no longer gets its own turn at the
    /// output.
    ///
    /// The priority order, highest first:
    ///
    ///   1. <b>Rescue</b> - a bot sent to a casualty walks to it, drags it toward cover and treats
    ///      it. This outranks a cover move: a bot breaks for a buddy and picks its cover up
    ///      afterwards.
    ///   2. <b>Exempt</b> - a scripted path, a player order, vehicle entry, a repair trip or a smoke
    ///      deployment is one-shot and has to run to its end.
    ///   3. <b>Suppressed</b> - the bot goes to ground or waits at a lane under fire.
    ///   4. <b>Bounding</b> - this element of its squad is covering while the other bounds.
    ///   5. <b>Corner</b> - a bend in the route, checked before it is rounded.
    ///   6. <b>Spacing</b> - ease off behind a squadmate. This scales the speed, it does not stop.
    ///   7. <b>Default</b> - ground locomotion follows the chosen velocity and path.
    ///
    /// Everything below the line still works when its feature is off; each policy checks its own
    /// mutator and its own config.
    /// </summary>
    internal static class BotDirector
    {
        /// <summary>What was decided for a bot, and the frame it was decided on.</summary>
        private struct Decision
        {
            internal bool Hold;
            internal int Frame;
        }

        private static readonly Dictionary<int, Decision> Decisions = new Dictionary<int, Decision>();
        private static Func<Actor, bool> _climbing;

        // The updated game added obstacle climbing (Actor.IsClimbingObstacle, private). A held or
        // smoothed velocity would fight its scripted traversal, so movement features exempt it.
        internal static bool Traversing(Actor actor)
        {
            if (actor == null) { return false; }
            if (_climbing == null)
            {
                var method = typeof(Actor).GetMethod("IsClimbingObstacle",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                if (method == null) { return false; } // older game build: nothing to exempt
                _climbing = (Func<Actor, bool>)Delegate.CreateDelegate(typeof(Func<Actor, bool>), method);
            }
            return _climbing(actor);
        }

        internal static void Reset()
        {
            Decisions.Clear();
        }

        internal static void OnSpawn(AiActorController bot)
        {
            if (bot != null)
            {
                Decisions.Remove(Key(bot));
            }
        }

        /// <summary>
        /// Called from the <c>Velocity()</c> postfix. Resolves every movement policy in priority
        /// order and returns the velocity the bot should actually move at.
        /// </summary>
        internal static Vector3 Decide(AiActorController bot, Vector3 velocity, int waypoint)
        {
            if (bot == null || bot.actor == null)
            {
                return velocity;
            }

            if (NativeTraversal(bot))
            {
                Clear(bot);
                BotNav.ResetMovement(bot);
                return velocity;
            }

            Vector3 rescue;
            if (!Committed(bot) && Injuries.RescueVelocity(bot, velocity, out rescue))
            {
                Clear(bot);
                return rescue;
            }

            if (velocity.sqrMagnitude < 0.0001f)
            {
                Clear(bot);
                return BotNav.StopGroundMovement(bot, velocity);
            }

            // One-shot orders keep control of their paths and can still ease into a ground gait.
            if (HasPriorityMovement(bot))
            {
                Clear(bot);
                return BotNav.SmoothVelocity(bot, velocity, waypoint, false, false);
            }

            // 3. Rounds cracking past or crossing the next stretch of the route. Feature 11.
            bool hold = Suppression.On &&
                        (Suppression.BotSuppressed(bot) || Suppression.HoldsCrossing(bot, velocity));

            // 4. This element is covering while the other bounds. Feature 13.
            if (!hold)
            {
                hold = Milsim.On && Milsim.HoldsForBounding(bot);
            }

            // 5. A corner to check before rounding it. Feature 13.
            if (!hold)
            {
                hold = Milsim.On && Milsim.HoldsForCorner(bot);
            }
            if (!hold)
            {
                hold = Lltb.HoldingForConsolidation(bot) || Lltb.WaitForFormation(bot);
            }

            // Recorded, not merely returned: a held bot still has a path, and the game drives the
            // walk animation from IsMoving() alone. See <see cref="Holding"/>.
            Note(bot, hold);

            if (hold)
            {
                return BotNav.StopGroundMovement(bot, Vector3.zero);
            }

            // 6. Ease off behind a squadmate, then 7. apply the ground gait.
            Vector3 result = Milsim.On ? Milsim.Spaced(bot, velocity) : velocity;
            return BotNav.SmoothVelocity(bot, result, waypoint,
                                         result.sqrMagnitude < velocity.sqrMagnitude, true);
        }

        /// <summary>
        /// Whether this bot is being held still, for the <c>IsMoving</c> postfix.
        ///
        /// This has to agree with what <see cref="Decide"/> returned, or the bot animates a walk it
        /// is not doing: <c>Actor.UpdateMovement</c> sets the walk animation from
        /// <c>controller.IsMoving()</c>, which is <c>hasPath &amp;&amp; !IsHalted()</c> and never looks
        /// at the velocity. A bot held at zero velocity keeps its path, so it keeps animating.
        /// </summary>
        internal static bool Holding(AiActorController bot)
        {
            if (bot == null || bot.actor == null)
            {
                return false;
            }

            Decision decision;
            if (!Decisions.TryGetValue(Key(bot), out decision) || !decision.Hold)
            {
                return false;
            }

            // A decision older than a couple of frames is stale: the bot's velocity stopped being
            // evaluated, so nothing here is holding it any more.
            return decision.Frame >= Time.frameCount - 2;
        }

        /// <summary>
        /// Whether this bot may sprint, for the <c>UpdateSprintFlag</c> postfix. Feature 8's leader
        /// rule runs first, then feature 13's - walk into a fight, do not sprint into one.
        /// </summary>
        internal static bool AllowsSprint(AiActorController bot, bool sprint)
        {
            if (!sprint || bot == null || bot.actor == null)
            {
                return sprint;
            }

            // A bot that is being held is standing still; it must not be flagged as sprinting either,
            // or the animator is told to sprint while the body does not move. Every seam reads the
            // same decision, which is the point of this class.
            if (Holding(bot))
            {
                return false;
            }

            sprint = Tactics.AllowLeaderSprint(bot, sprint);
            return Milsim.AllowSprint(bot, sprint);
        }

        /// <summary>
        /// Whether this bot must get low regardless of what its AI would rather do, for the
        /// <c>Crouch</c> postfix. Feature 11's going to ground.
        ///
        /// Read live rather than from the stored decision: a bot that has already stopped has no
        /// velocity, so its decision is never evaluated, and it is exactly the bot that should be
        /// keeping its head down.
        /// </summary>
        internal static bool ForcesCrouch(AiActorController bot)
        {
            return Lltb.CrouchOnHold(bot) || Tactics.ShouldCrouchForManeuver(bot) ||
                (Suppression.BotSuppressed(bot) && !Exempt(bot));
        }

        /// <summary>
        /// Whether this bot should be crouched, for the <c>Crouch</c> postfix.
        ///
        /// Vanilla asks for a crouch whenever an alert bot has no path, whenever it is taking fire,
        /// and whenever its player leader crouches. The first two are not decisions a soldier
        /// makes: a path that drops for a frame, or a bot braking at a waypoint, is enough to put
        /// it on one knee, and a bot walking across the open under fire crouches instead of
        /// running. Both read as erratic bobbing, and they fight the movement stabiliser, which
        /// deliberately holds bots at zero velocity. So the native answer is only kept where it is
        /// deliberate - hiding behind cover, mirroring a crouched player leader, and a scripted
        /// path's own stance. Everything else is the director's call: suppression, a fire team hold
        /// and a manoeuvre are the reasons left to go down.
        /// </summary>
        internal static bool WantsCrouch(AiActorController bot, bool vanilla)
        {
            if (bot == null || bot.actor == null)
            {
                return vanilla;
            }

            if (ForcesCrouch(bot))
            {
                return true;
            }

            // The stabiliser can be switched off on its own, and then the bot keeps vanilla stance.
            if (!BotNav.On || !vanilla)
            {
                return vanilla;
            }

            // A scripted path carries its own stance. Water, seats, ladders and parachutes force a
            // standing actor anyway, so there is nothing to suppress there either.
            if (NativeTraversal(bot))
            {
                return true;
            }

            return bot.InCover() || PlayerLeaderCrouched(bot);
        }

        /// <summary>
        /// Vanilla makes a squad follower crouch while the player leading it crouches. That is the
        /// player's own stance, not a bot deciding to bob, so it is kept.
        /// </summary>
        private static bool PlayerLeaderCrouched(AiActorController bot)
        {
            var controller = LocalPlayer.controller;
            return bot.InSquad() && bot.squad != null && bot.squad.HasPlayerLeader() &&
                   controller != null && controller.Crouch();
        }

        /// <summary>
        /// Everything that must be allowed to run its course. A hold on any of these strands the
        /// squad, the vehicle, or the player's order.
        /// </summary>
        internal static bool Exempt(AiActorController bot)
        {
            return NativeTraversal(bot) || HasPriorityMovement(bot);
        }

        /// <summary>
        /// A movement the bot is already committed to that a rescue must not take over: a scripted
        /// path, a player order, a vehicle, a repair, smoke, a drill, a squad picking up
        /// passengers. A cover move is not on this list - a bot breaks for a casualty and picks its
        /// cover up afterwards, and treating a cover move as a commitment left nobody to send.
        /// </summary>
        internal static bool Committed(AiActorController bot)
        {
            return NativeTraversal(bot) || Ordered(bot);
        }

        internal static bool NativeTraversal(AiActorController bot)
        {
            var actor = bot.actor;
            return actor == null || actor.dead || actor.fallenOver || actor.IsSeated() ||
                actor.immersedInWater || actor.IsSwimming() || actor.IsOnLadder() ||
                actor.parachuteDeployed || Traversing(actor) || bot.IsFollowingScriptedPath();
        }

        private static bool HasPriorityMovement(AiActorController bot)
        {
            return Ordered(bot) || bot.IsMovingToCover();
        }

        /// <summary>The one-shot orders and player instructions inside <see cref="HasPriorityMovement"/>.</summary>
        private static bool Ordered(AiActorController bot)
        {
            if (bot.isDefaultMovementOverridden || bot.isCompletingPlayerMoveOrder ||
                bot.IsEnteringVehicle() || bot.IsRepairing() || bot.IsDeployingSmoke())
            {
                return true;
            }

            // A fire team drill is the player's own order and owns this bot's movement until it
            // ends: a bound back out of contact must not be frozen by the bounding doctrine, by
            // going to ground under fire, or by a corner.
            if (Lltb.Drilling(bot))
            {
                return true;
            }

            var squad = bot.GetSquad();
            return squad != null && (squad.pickingUpPassengers ||
                (squad.order != null && squad.order.type == Order.OrderType.Repair &&
                 bot.targetRepairVehicle != null));
        }

        private static void Note(AiActorController bot, bool hold)
        {
            Decision decision;
            if (Decisions.TryGetValue(Key(bot), out decision))
            {
                decision.Hold = hold;
                decision.Frame = Time.frameCount;
                Decisions[Key(bot)] = decision;
                return;
            }

            Decisions[Key(bot)] = new Decision { Hold = hold, Frame = Time.frameCount };
        }

        /// <summary>Clears the hold without creating an entry for a bot that never had one.</summary>
        private static void Clear(AiActorController bot)
        {
            if (bot == null)
            {
                return;
            }

            Decision decision;
            if (!Decisions.TryGetValue(Key(bot), out decision) || !decision.Hold)
            {
                return;
            }

            decision.Hold = false;
            decision.Frame = Time.frameCount;
            Decisions[Key(bot)] = decision;
        }

        private static int Key(AiActorController bot)
        {
            if (bot.actor != null && bot.actor.actorIndex >= 0)
            {
                return bot.actor.actorIndex;
            }

            return bot.GetInstanceID();
        }
    }
}
