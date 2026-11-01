using System;
using System.Collections.Generic;
using System.Reflection;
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
    ///   * Bounding. Under contact a squad is split into two elements. One element bounds forward
    ///     while the other holds, then the leader halts and the other element closes up to the line.
    ///     Nothing is teleported or re-ordered - a held element simply does not walk.
    ///   * Walk, do not run. Bots stop sprinting once the enemy is close, and while they are taking
    ///     fire. Sprinting is for moving across ground nobody is shooting at.
    ///   * Corners. A bend in a route is taken as a stop, not as a swing. The bot pauses at the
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

        /// <summary>A turn bigger than this counts as a corner worth stopping for.</summary>
        private const float CornerAngle = 40f;

        /// <summary>A leg has to be walked this long before its end is a corner and not a repath.</summary>
        private const float LegSeconds = 0.6f;

        /// <summary>After a corner pause, no second one for at least this long.</summary>
        private const float CornerCooldown = 1.5f;

        /// <summary>An element this far behind its leader is catching up, not bounding.</summary>
        private const float HoldRange = 20f;

        /// <summary>A follower this far behind its leader may run to catch up, even in contact.</summary>
        private const float CatchUpRange = 12f;

        /// <summary>Bounding only applies to a squad this close to something it has actually seen.</summary>
        private const float BoundContactRange = 100f;

        private sealed class State
        {
            internal Vector3 Waypoint;
            internal Vector3 Heading;
            internal float HeadingSince;
            internal float PauseUntil;
            internal float NextCornerTime;
        }

        private static readonly Dictionary<int, State> States = new Dictionary<int, State>();

        private static int _settingsFrame = -1;
        private static float _boundSeconds;
        private static float _spacing;
        private static float _cornerPause;

        private static FieldInfo _fleeingField;

        private static int _loggedBound;
        private static int _loggedCorner;

        internal static void Reset()
        {
            States.Clear();
            _settingsFrame = -1;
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

            RefreshSettings();

            // Feature 11 first: a bot with rounds cracking past it goes to ground wherever it is.
            if (Suppression.BotSuppressed(bot))
            {
                return Vector3.zero;
            }

            if (Bound.Value && IsCovering(bot))
            {
                return Vector3.zero;
            }

            if (CornerPauseHolds(bot))
            {
                return Vector3.zero;
            }

            return Spaced(bot, velocity);
        }

        /// <summary>
        /// The mutator sliders are read once a frame, not once a bot: this runs for every moving bot
        /// in the match and the values cannot change mid-frame.
        /// </summary>
        private static void RefreshSettings()
        {
            if (_settingsFrame == Time.frameCount)
            {
                return;
            }

            _settingsFrame = Time.frameCount;
            _boundSeconds = Mutators.Range(Mutators.Feature.Milsim, BoundSecondsId, DefaultBoundSeconds);
            _spacing = Mutators.Range(Mutators.Feature.Milsim, SpacingId, DefaultSpacing);
            _cornerPause = Mutators.Range(Mutators.Feature.Milsim, CornerPauseId, DefaultCornerPause);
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
                bot.isCompletingPlayerMoveOrder || bot.IsEnteringVehicle() || bot.IsRepairing() ||
                bot.IsDeployingSmoke())
            {
                return true;
            }

            var squad = bot.GetSquad();
            return squad != null && squad.pickingUpPassengers;
        }

        // ------------------------------------------------------------------ bounding

        /// <summary>
        /// Whether this bot belongs to the element of its squad that is holding while the other one
        /// bounds.
        ///
        /// The squad is split into two contiguous halves by formation slot and the halves swap every
        /// <see cref="DefaultBoundSeconds"/>, staggered per squad so the whole battlefield does not
        /// move in lockstep.
        ///
        /// The leader has to hold with its own half, because the rest of the squad does not have
        /// destinations of its own - it paths to formation slots around the leader
        /// (<c>Squad.GetFollowerPosition</c>). Holding a follower while the leader keeps walking does
        /// not make it cover anything: it is simply left behind, and since a follower walks at most
        /// as fast as its leader it can never close the gap again. Holding the leader stops the
        /// slots, which is what lets the bounding half close up. That is the second half of a bound,
        /// and without it the squad just strings out and never re-forms.
        ///
        /// The player's own fire team is left alone. The player sets the pace, and half of it
        /// stopping while the player walks reads as the squad being broken rather than as doctrine.
        /// </summary>
        private static bool IsCovering(AiActorController bot)
        {
            var squad = bot.GetSquad();
            if (squad == null || squad.disbanded || squad.aiMembers == null || squad.aiMembers.Count < 3)
            {
                return false;
            }

            if (squad.HasPlayerLeader())
            {
                return false;
            }

            if (!Advancing(squad))
            {
                return false;
            }

            int slot = squad.aiMembers.IndexOf(bot);
            if (slot < 0)
            {
                return false;
            }

            int half = (squad.aiMembers.Count + 1) / 2;
            int element = slot < half ? 0 : 1;

            float seconds = Mathf.Max(1f, _boundSeconds);
            float phase = Mathf.Repeat(Time.time / seconds + Offset(squad), 2f);
            bool moving = (phase < 1f) == (element == 0);

            if (moving)
            {
                return false;
            }

            var leader = squad.Leader();
            if (leader != null && leader.actor != null &&
                Vector3.Distance(bot.actor.Position(), leader.actor.Position()) > HoldRange)
            {
                return false;
            }

            if (Diagnostic.Value && _loggedBound < 20 && bot.HasPath())
            {
                _loggedBound++;
                MissionGunnerPlugin.Log.LogInfo(
                    "milsim: actor " + ActorKey(bot) + " is holding (element " + element +
                    ") while its squad bounds");
            }

            return true;
        }

        /// <summary>
        /// A squad is advancing when it is on an attack or move order and is actually in the fight.
        /// Bounding a squad that is walking across open ground, or holding a defensive position,
        /// would just make it slower for no reason.
        /// </summary>
        private static bool Advancing(Squad squad)
        {
            var order = squad.order;
            if (order == null ||
                (order.type != Order.OrderType.Attack && order.type != Order.OrderType.Move))
            {
                return false;
            }

            if (!squad.IsInCombat())
            {
                return false;
            }

            if (squad.IsTakingFire())
            {
                return true;
            }

            var leader = squad.Leader() as AiActorController;
            if (leader == null || leader.target == null || !leader.HasSpottedTarget())
            {
                return false;
            }

            return Vector3.Distance(leader.actor.Position(), leader.target.Position()) <= BoundContactRange;
        }

        /// <summary>
        /// A different point in the bound cycle per squad. Squad numbers are spread by the golden
        /// ratio so that consecutive squads are as far apart in the cycle as possible.
        /// </summary>
        private static float Offset(Squad squad)
        {
            return Mathf.Repeat(squad.number * 0.6180339887f, 1f);
        }

        // ------------------------------------------------------------------ corners

        /// <summary>
        /// Whether the bot has just reached a bend in its path and is holding before it rounds it.
        ///
        /// The corner is read from the path, not from the movement direction: a bot that reaches a
        /// waypoint and whose next leg leaves at an angle is at a corner. Reading the velocity
        /// instead - which is what this used to do - made every strafe, chase and repath look like a
        /// corner, so bots froze in the middle of firefights. The leg also has to have been walked
        /// for a moment, so a repath that happens to point somewhere else is not mistaken for one.
        /// </summary>
        private static bool CornerPauseHolds(AiActorController bot)
        {
            float pause = _cornerPause;
            if (pause <= 0f)
            {
                return false;
            }

            var state = GetState(bot);
            float now = Time.time;

            if (now < state.PauseUntil)
            {
                return true;
            }

            if (!bot.HasPath())
            {
                return false;
            }

            Vector3 waypoint = bot.currentWaypoint;
            Vector3 position = bot.actor.Position();
            Vector3 leg = (waypoint - position).ToGround();
            float distance = leg.magnitude;

            // The waypoint only changes when the bot has reached it, which is exactly the corner.
            if ((state.Waypoint - waypoint).sqrMagnitude > 0.04f)
            {
                state.Waypoint = waypoint;

                bool corner = state.Heading.sqrMagnitude > 0.1f && distance > 0.4f &&
                              now - state.HeadingSince >= LegSeconds &&
                              now >= state.NextCornerTime &&
                              Vector3.Angle(state.Heading, leg / distance) > CornerAngle;

                if (corner)
                {
                    state.PauseUntil = now + pause;
                    state.NextCornerTime = now + pause + CornerCooldown;
                    state.HeadingSince = now;

                    if (Diagnostic.Value && _loggedCorner < 20)
                    {
                        _loggedCorner++;
                        MissionGunnerPlugin.Log.LogInfo(
                            "milsim: actor " + ActorKey(bot) + " is checking a corner");
                    }

                    return true;
                }

                state.HeadingSince = now;
            }

            if (distance > 0.3f)
            {
                state.Heading = leg / distance;
            }

            return false;
        }

        // ------------------------------------------------------------------ spacing

        /// <summary>
        /// Slows a bot that is about to walk into the back of a squadmate, so a squad moves as a
        /// spaced line rather than as a crowd. Only squadmates ahead of it count; one behind is
        /// following, not blocking.
        /// </summary>
        private static Vector3 Spaced(AiActorController bot, Vector3 velocity)
        {
            float spacing = _spacing;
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
                if (other == null || other == bot.actor || other.dead || other.IsSeated())
                {
                    continue;
                }

                Vector3 delta = other.Position() - position;
                delta.y = 0f;

                float distance = delta.magnitude;
                if (distance >= closest || distance < 0.01f)
                {
                    continue;
                }

                // Ahead of us, not behind: the one we are catching up to.
                if (Vector3.Dot(delta / distance, heading) < 0.35f)
                {
                    continue;
                }

                closest = distance;
            }

            if (closest >= spacing)
            {
                return velocity;
            }

            // Ease off, but never to a crawl. A squad that shuffles is as wrong as one that
            // crowds: the old curve reached 15% speed at contact distance and made every squad on
            // the map look like it was wading.
            float t = Mathf.Clamp01(closest / spacing);
            return velocity * Mathf.Lerp(0.4f, 1f, t);
        }

        // ------------------------------------------------------------------ sprinting

        /// <summary>
        /// Called from the <c>UpdateSprintFlag</c> postfix. Sprinting is for crossing ground nobody
        /// is shooting at; once the squad is in a fight, or the bot is being shot at, it walks.
        /// </summary>
        internal static bool AllowSprint(AiActorController bot, bool current)
        {
            if (!On || !current || bot == null || bot.actor == null)
            {
                return current;
            }

            // Never touch a bot running for its life or charging with a blade: those are the game's
            // own decisions and slowing them down is worse than anything this feature fixes.
            if (Fleeing(bot) || IsMeleeArmed(bot))
            {
                return current;
            }

            var squad = bot.GetSquad();

            // A follower that has fallen out of the squad runs to catch up, even under fire. This is
            // also what lets a bounding element rejoin after its half of the bound.
            if (squad != null && !bot.isSquadLeader)
            {
                var leader = squad.Leader();
                if (leader != null && leader.actor != null &&
                    Vector3.Distance(bot.actor.Position(), leader.actor.Position()) > CatchUpRange)
                {
                    return current;
                }
            }

            float range = NoSprintRange.Value;
            if (range <= 0f)
            {
                return current;
            }

            if (bot.IsTakingFire() || Suppression.BotSuppressed(bot))
            {
                return false;
            }

            if (squad != null && squad.IsInCombat())
            {
                return false;
            }

            if (bot.target != null && bot.HasSpottedTarget() &&
                Vector3.Distance(bot.actor.Position(), bot.target.Position()) <= range)
            {
                return false;
            }

            return current;
        }

        private static bool Fleeing(AiActorController bot)
        {
            if (_fleeingField == null)
            {
                _fleeingField = typeof(AiActorController).GetField(
                    "isFleeing",
                    BindingFlags.Instance | BindingFlags.NonPublic);
            }

            return _fleeingField != null && (bool)_fleeingField.GetValue(bot);
        }

        private static bool IsMeleeArmed(AiActorController bot)
        {
            return bot.actor.activeWeapon != null && bot.actor.activeWeapon.IsMeleeWeapon();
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
