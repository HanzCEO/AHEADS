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

        /// <summary>
        /// Enabled, and the "Bot Navigation" box on the "AHEADS: Bot Mechanics" mutator is ticked.
        ///
        /// The doctrine has no switch of its own: it and the navigation smoothing are one
        /// subsystem - <see cref="BotDirector"/> resolves both in a single decision - so they share
        /// one box rather than making the player tick two for one behaviour.
        /// </summary>
        internal static bool On
        {
            get { return Enabled.Value && Mutators.Active(Mutators.Feature.BotNavigation); }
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
        private const float CatchUpRange = 8f;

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
        /// Whether this bot is the half of its squad that is covering rather than moving. A policy
        /// for <see cref="BotDirector"/>, which decides what to do with the answer.
        /// </summary>
        internal static bool HoldsForBounding(AiActorController bot)
        {
            if (!Bound.Value)
            {
                return false;
            }

            RefreshSettings();
            return IsCovering(bot);
        }

        /// <summary>
        /// Whether the bot has just reached a bend in its path and should hold before it rounds it.
        /// A policy for <see cref="BotDirector"/>.
        /// </summary>
        internal static bool HoldsForCorner(AiActorController bot)
        {
            RefreshSettings();
            return CornerPauseHolds(bot);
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
            _boundSeconds = Mutators.Range(Mutators.Feature.BotNavigation, BoundSecondsId, DefaultBoundSeconds);
            _spacing = Mutators.Range(Mutators.Feature.BotNavigation, SpacingId, DefaultSpacing);
            _cornerPause = Mutators.Range(Mutators.Feature.BotNavigation, CornerPauseId, DefaultCornerPause);
        }

        // ------------------------------------------------------------------ bounding

        /// <summary>
        /// Whether this bot belongs to the element of its squad that is holding while the other one
        /// bounds.
        ///
        /// The followers are split into two contiguous elements by formation slot and the elements
        /// swap every <see cref="DefaultBoundSeconds"/>, staggered per squad so the whole battlefield
        /// does not move in lockstep. The squad leader is never held, and that is deliberate: the
        /// rest of the squad has no destination of its own, it paths to a formation slot around the
        /// leader (<c>Squad.GetFollowerPosition</c>). Holding the leader therefore stops the slots
        /// as well, the moving element walks to its slot and stops there, and the squad comes to a
        /// complete standstill for half of every cycle. Keeping the leader walking means the squad
        /// always advances: one element halts and covers while the other bounds forward with the
        /// leader, and then they swap.
        ///
        /// The player's own fire team is included. It used to be left out on the grounds that the
        /// player sets the pace, but that made the one squad the player is actually with the only
        /// squad on the map that walks through a firefight in formation: every other squad advances
        /// by bounds and yours does not. The player is the exception, not the squad - they are not
        /// an <c>aiMember</c> and so are never held, and the follower logic keeps the rest on them,
        /// so the team still goes where the player goes, one half at a time.
        /// </summary>
        private static bool IsCovering(AiActorController bot)
        {
            var squad = bot.GetSquad();
            if (squad == null || squad.disbanded || squad.aiMembers == null || squad.aiMembers.Count < 3)
            {
                return false;
            }

            if (bot.isSquadLeader)
            {
                return false;
            }

            if (!Advancing(squad))
            {
                return false;
            }

            // Which follower this is, ignoring the leader, and how many there are.
            int index = -1;
            int followers = 0;

            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var member = squad.aiMembers[i];
                if (member == null || member.isSquadLeader)
                {
                    continue;
                }

                if (member == bot)
                {
                    index = followers;
                }

                followers++;
            }

            if (index < 0 || followers < 2)
            {
                return false;
            }

            int half = (followers + 1) / 2;
            int element = index < half ? 0 : 1;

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
            if (leader != null && leader.target != null && leader.HasSpottedTarget() &&
                CalloutContext.GroundCombatTarget(leader, leader.target) &&
                Vector3.Distance(leader.actor.Position(), leader.target.Position()) <= BoundContactRange)
            {
                return true;
            }

            // A squad the player leads has no AI leader to read a target off, so the squad's own
            // contact has to stand in for it. The player is half of the fight; without this their
            // team would only bound when it was being shot at, which is the moment it matters most
            // but not the only one.
            return squad.HasPlayerLeader() && CalloutContext.HasGroundCombatContact(squad);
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

            // Corners are a navigation habit. A bot that is fighting is not checking corners, and
            // in combat the path is re-cut every time it strafes - which is a sharp change of
            // direction by definition, so without this every strafe would begin with a freeze.
            if (bot.HasSpottedTarget())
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
        /// following, not blocking. A policy for <see cref="BotDirector"/>.
        /// </summary>
        internal static Vector3 Spaced(AiActorController bot, Vector3 velocity)
        {
            RefreshSettings();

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

            // A fire team drill owns this bot's movement. Breaking contact is the one time a squad
            // should be running, and a bound back that walks is not a bound.
            if (Lltb.Drilling(bot))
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
