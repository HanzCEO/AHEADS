using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Feature 13: movement doctrine.
    ///
    /// Vanilla infantry move as individuals: each one runs at its own waypoint at its own speed, so a
    /// squad arrives as a scattered crowd, sprints straight through a firefight, and rounds every
    /// corner at full tilt. This feature puts a small, deliberate set of habits on top of that, the
    /// way a trained section moves:
    ///
    ///   * Bounding. Under contact a squad is split in two. One half moves while the other holds and
    ///     covers, then they swap. Nothing is teleported or re-ordered - the covering half simply
    ///     does not walk while it is covering.
    ///   * Walk, do not run. Bots stop sprinting once the enemy is close, and while they are taking
    ///     fire. Sprinting is for moving across ground nobody is shooting at.
    ///   * Corners. A sharp turn in a route is taken as a stop, not as a swing. The bot pauses at the
    ///     corner before it rounds it.
    ///   * Spacing. A bot that is about to walk into the back of a squadmate slows down instead of
    ///     crowding through it.
    ///   * Going to ground under fire is feature 11's job, and this defers to it.
    ///
    /// All of it is expressed at the one place infantry movement is decided -
    /// <c>AiActorController.Velocity()</c> - so it applies to every bot without touching any of the
    /// game's own order, cover or vehicle logic. Everything one-shot is exempt: cover moves, player
    /// orders, scripted paths, vehicle entry and repair trips all have to be allowed to finish.
    /// </summary>
    internal static class Milsim
    {
        internal static ConfigEntry<bool> Enabled;

        /// <summary>Enabled, and the "AHEADS: Milsim Movement" mutator is ticked for this match.</summary>
        internal static bool On
        {
            get { return Enabled.Value && Mutators.Active(Mutators.Feature.Milsim); }
        }

        internal static ConfigEntry<bool> Bound;
        internal static ConfigEntry<float> NoSprintRange;
        internal static ConfigEntry<bool> Diagnostic;

        // Settings on the mutator itself.
        internal const string BoundSecondsId = "boundSeconds";
        internal const string SpacingId = "spacing";
        internal const string CornerPauseId = "cornerPause";

        internal const float DefaultBoundSeconds = 3.5f;
        internal const float DefaultSpacing = 3f;
        internal const float DefaultCornerPause = 0.35f;

        /// <summary>A heading change bigger than this counts as a corner worth stopping for.</summary>
        private const float CornerAngle = 40f;

        /// <summary>After a corner pause, no second one for at least this long.</summary>
        private const float CornerCooldown = 1.5f;

        private sealed class State
        {
            internal Vector3 Heading;
            internal float PauseUntil;
            internal float NextCornerTime;
        }

        private static readonly Dictionary<int, State> States = new Dictionary<int, State>();

        private static int _loggedBound;
        private static int _loggedCorner;

        internal static float BoundSeconds
        {
            get { return Mutators.Range(Mutators.Feature.Milsim, BoundSecondsId, DefaultBoundSeconds); }
        }

        internal static float SpacingValue
        {
            get { return Mutators.Range(Mutators.Feature.Milsim, SpacingId, DefaultSpacing); }
        }

        internal static float CornerPauseSeconds
        {
            get { return Mutators.Range(Mutators.Feature.Milsim, CornerPauseId, DefaultCornerPause); }
        }

        internal static void Reset()
        {
            States.Clear();
            _loggedBound = 0;
            _loggedCorner = 0;
        }

        internal static void OnSpawn(AiActorController bot)
        {
            if (bot != null)
            {
                States.Remove(Key(bot));
            }
        }

        /// <summary>
        /// Called from the <c>Velocity()</c> postfix, before the navigation smoothing. Returns the
        /// velocity the bot should actually move at, which is zero when it is holding.
        /// </summary>
        internal static Vector3 Govern(AiActorController bot, Vector3 velocity)
        {
            if (!On || bot == null || bot.actor == null || velocity.sqrMagnitude < 0.0001f)
            {
                return velocity;
            }

            if (Exempt(bot))
            {
                return velocity;
            }

            // Feature 11 first: a bot with rounds cracking past it goes to ground wherever it is.
            if (Suppression.BotSuppressed(bot))
            {
                return Vector3.zero;
            }

            if (Bound.Value && IsCovering(bot))
            {
                return Vector3.zero;
            }

            if (CornerPauseHolds(bot, velocity))
            {
                return Vector3.zero;
            }

            return Spaced(bot, velocity);
        }

        /// <summary>
        /// Everything that must be allowed to run its course. A hold on any of these strands the
        /// squad, the vehicle, or the player's order.
        /// </summary>
        private static bool Exempt(AiActorController bot)
        {
            var actor = bot.actor;
            if (actor.dead || actor.fallenOver || actor.IsSeated() || actor.IsSwimming() ||
                actor.IsOnLadder() || actor.parachuteDeployed)
            {
                return true;
            }

            if (bot.IsFollowingScriptedPath() || bot.IsMovingToCover() ||
                bot.isCompletingPlayerMoveOrder || bot.IsEnteringVehicle() || bot.IsRepairing())
            {
                return true;
            }

            var squad = bot.GetSquad();
            return squad != null && squad.pickingUpPassengers;
        }

        // ------------------------------------------------------------------ bounding

        /// <summary>
        /// Whether this bot is the half of its squad that is covering rather than moving. The halves
        /// swap every <see cref="BoundSeconds"/>, so a squad advances by bounds instead of as one
        /// crowd. Only while the squad is actually fighting: on a quiet approach there is nothing to
        /// cover against and the whole squad walks.
        /// </summary>
        private static bool IsCovering(AiActorController bot)
        {
            var squad = bot.GetSquad();
            if (squad == null || squad.disbanded || squad.members == null || squad.members.Count < 2)
            {
                return false;
            }

            if (!squad.IsInCombat())
            {
                return false;
            }

            int slot = squad.aiMembers != null ? squad.aiMembers.IndexOf(bot) : -1;
            if (slot < 0)
            {
                return false;
            }

            float seconds = Mathf.Max(0.75f, BoundSeconds);
            int phase = (int)(Time.time / seconds) % 2;

            // The odd slots move while the even ones cover, then the other way round.
            bool covering = slot % 2 != phase;

            if (covering && Diagnostic.Value && _loggedBound < 20 && bot.HasPath())
            {
                _loggedBound++;
                MissionGunnerPlugin.Log.LogInfo(
                    "milsim: actor " + ActorKey(bot) + " is covering while its squad bounds");
            }

            return covering;
        }

        // ------------------------------------------------------------------ corners

        /// <summary>
        /// Whether the bot has just turned a corner and is holding before it rounds it. The turn is
        /// read from the desired heading changing sharply between frames, which is what a corner is:
        /// the waypoint index alone is no good, because it advances on the frame the old heading is
        /// still in use. The pause is short and rate-limited, so it reads as checking the next leg
        /// rather than as a stutter.
        /// </summary>
        private static bool CornerPauseHolds(AiActorController bot, Vector3 velocity)
        {
            float pause = CornerPauseSeconds;
            if (pause <= 0f)
            {
                return false;
            }

            var state = GetState(bot);
            float now = Time.time;
            Vector3 heading = velocity.normalized;

            bool turned = state.Heading.sqrMagnitude > 0.1f &&
                          Vector3.Angle(state.Heading, heading) > CornerAngle;

            state.Heading = heading;

            // One pause per corner: without the cooldown a bot easing around a corner would
            // re-trigger the turn every frame and stop dead.
            if (turned && now >= state.NextCornerTime)
            {
                state.PauseUntil = now + pause;
                state.NextCornerTime = now + pause + CornerCooldown;

                if (Diagnostic.Value && _loggedCorner < 20)
                {
                    _loggedCorner++;
                    MissionGunnerPlugin.Log.LogInfo(
                        "milsim: actor " + ActorKey(bot) + " is checking a corner");
                }
            }

            return now < state.PauseUntil;
        }

        // ------------------------------------------------------------------ spacing

        /// <summary>
        /// Slows a bot that is about to walk into the back of a squadmate, so a squad moves as a
        /// spaced line rather than as a crowd. Only squadmates ahead of it count; one behind is
        /// following, not blocking.
        /// </summary>
        private static Vector3 Spaced(AiActorController bot, Vector3 velocity)
        {
            float spacing = SpacingValue;
            if (spacing <= 0f)
            {
                return velocity;
            }

            var squad = bot.GetSquad();
            if (squad == null || squad.members == null || squad.members.Count < 2)
            {
                return velocity;
            }

            Vector3 position = bot.actor.Position();
            Vector3 heading = velocity.normalized;
            float closest = spacing;

            for (int i = 0; i < squad.members.Count; i++)
            {
                var member = squad.members[i];
                var other = member != null ? member.actor : null;
                if (other == null || other == bot.actor || other.dead)
                {
                    continue;
                }

                Vector3 delta = other.Position() - position;
                delta.y = 0f;

                float distance = delta.magnitude;
                if (distance > spacing || distance < 0.01f)
                {
                    continue;
                }

                // Ahead of us, not behind: the one we are catching up to.
                if (Vector3.Dot(delta / distance, heading) < 0.35f)
                {
                    continue;
                }

                if (distance < closest)
                {
                    closest = distance;
                }
            }

            if (closest >= spacing)
            {
                return velocity;
            }

            // Ease off to nothing at contact distance, so the bot closes and then holds station.
            float t = Mathf.Clamp01(closest / spacing);
            return velocity * Mathf.Lerp(0.15f, 1f, t * t);
        }

        // ------------------------------------------------------------------ sprinting

        /// <summary>
        /// Called from the <c>UpdateSprintFlag</c> postfix. Sprinting is for crossing ground nobody is
        /// shooting at; once the enemy is close, or the bot is being shot at, it walks.
        /// </summary>
        internal static bool AllowSprint(AiActorController bot, bool current)
        {
            if (!On || !current || bot == null || bot.actor == null)
            {
                return current;
            }

            float range = NoSprintRange.Value;
            if (range <= 0f)
            {
                return current;
            }

            if (bot.IsTakingFire())
            {
                return false;
            }

            if (Suppression.BotSuppressed(bot))
            {
                return false;
            }

            if (!bot.HasSpottedTarget() || bot.target == null)
            {
                return current;
            }

            return Vector3.Distance(bot.actor.Position(), bot.target.Position()) > range;
        }

        // ------------------------------------------------------------------ helpers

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
            return bot.actor != null ? bot.actor.actorIndex : -1;
        }
    }
}
