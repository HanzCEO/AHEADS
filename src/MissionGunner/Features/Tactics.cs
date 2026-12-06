using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using Pathfinding;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Feature 8: squad and team tactics.
    ///
    /// Ravenfield's infantry AI fights as individuals walking an order. Five gaps make it look like a
    /// team without a plan:
    ///
    ///   1. Temporary cover is only taken inside close-quarters cells (<c>isInCqcZone</c>), and only
    ///      with a spotted target. In the open a squad under fire keeps walking its path, and fire
    ///      from a shooter nobody has seen yet gets no reaction at all.
    ///   2. The leader only waits for lagging followers on Attack orders; on every other order it
    ///      sprints 5-12 s at a time and strings the squad out.
    ///   3. A bot that has no target of its own looks at random spawn points, even when the
    ///      squadmate next to it is shooting at an enemy 80 m away.
    ///   4. Squads never help each other. A squad pinned by an enemy keeps trading fire while a
    ///      squad passing 150 m away walks on to its own objective.
    ///   5. The AI commander picks orders from fixed priorities. It does not see a point that is
    ///      about to be attacked, does not try to retake a point it just lost, and keeps sending
    ///      squads one after another into a point it knows is held in strength.
    ///   6. A squad that has had no leader path for three seconds is treated as stuck and re-tasked,
    ///      so a squad that is only waiting - for the player, for a lift, to mount up - throws its
    ///      objective away and is handed a new one, over and over. A squad in a boat is worse off:
    ///      the point's vehicle filter says a watercraft cannot get there, and "cannot get there"
    ///      makes the squad step out where it is, in open water.
    ///
    /// This class adds those decisions on top of the vanilla AI rather than replacing it:
    /// fire from cover when engaged anywhere on the map, keep the squad together, watch the squad's
    /// contact, send a nearby squad round the flank of a squad in contact, adjust the commander's
    /// order priorities from what the team has actually seen, and keep a squad on the objective it
    /// was given until it has had a fair go at it. Everything it uses is what the team's bots know:
    /// an enemy counts only once a bot on that team has spotted it.
    /// </summary>
    internal static partial class Tactics
    {
        internal static ConfigEntry<bool> Enabled;

        /// <summary>Enabled, and the "Squad Tactics" box on the "AHEADS: The Brotherhood" mutator is ticked.</summary>
        internal static bool On
        {
            get { return Enabled.Value && Mutators.Active(Mutators.Feature.Tactics); }
        }

        internal static Mutators.Setting<bool> CoverWhenEngaged;
        internal static Mutators.Setting<bool> KeepSquadTogether;
        internal static Mutators.Setting<bool> WatchContact;
        internal static Mutators.Setting<bool> FlankSupport;
        internal static Mutators.Setting<float> FlankRange;
        internal static Mutators.Setting<bool> CommanderAwareness;
        internal static Mutators.Setting<bool> HoldOrders;
        internal static Mutators.Setting<bool> Diagnostic;

        // Squad knowledge.
        private const float ContactFresh = 8f;          // a contact this old still pins the squad
        private const float WatchMemory = 20f;          // how long idle members keep watching it
        private const float UnlocatedRange = 60f;       // where a heard shooter is assumed to be
        private const float WatchSpread = 12f;          // degrees between members' watch lines

        // Flanking.
        private const float FlankMinRange = 50f;
        private const float FlankMinOffset = 80f;       // sideways from the enemy, along the front
        private const float FlankMaxOffset = 200f;
        private const float FlankSetBackMin = 20f;      // short of the enemy, on our side
        private const float FlankSetBackMax = 70f;
        private const float FlankTimeout = 60f;
        private const float FlankArrived = 12f;
        private const float FlankHold = 30f;            // set and suppress before going back to its own order
        private const float FlankBoggedDown = 20f;      // engaged this long without reaching the point: give up
        private const float FlankCooldown = 45f;        // per supported squad

        // Intel. A sighting is remembered for this long, not for one 3 s pass: a real picture decays
        // over minutes, and a commander that forgets where it saw three enemies the moment nobody
        // is looking at them cannot reinforce anything.
        private const float IntelMemory = 40f;
        private const int VehicleWeight = 4;            // a crewed vehicle is worth several riflemen

        // Commander.
        private const float CommanderInterval = 3f;
        private const float ThreatRadius = 80f;         // beyond a point's capture range
        private const float CounterattackWindow = 90f;

        // Holding an objective. Vanilla re-tasks a squad that has had no leader path for 3 s, so
        // the hold has to be long enough to cover waiting for the player, a lift or a landing.
        private const float HoldSeconds = 120f;
        private const float ReissueGap = 8f;            // between route re-issues while held
        private const int MaxReissues = 12;             // per order, so a stuck squad is not hammered

        /// <summary>One squad's current objective, and since when it has had it.</summary>
        private sealed class Hold
        {
            internal Order Order;
            internal float Since;
            internal float Reissued;
            internal int Reissuing;
        }

        private sealed class Intel
        {
            internal Vector3 Contact;
            internal bool Located;
            internal float Seen = -999f;
            internal float LastSupported = -999f;
            internal float NextManeuver;

            /// <summary>
            /// The enemy the contact is, when the squad is fighting a man rather than hearing a
            /// shot. Suppressive fire needs the actor itself: <see cref="Squad.MayEngageTarget"/>
            /// decides by actor, and a stale position alone is a rumour, not a target.
            /// </summary>
            internal Actor Target;
        }

        private sealed class Flank
        {
            internal Squad Helper;
            internal Squad Supported;
            internal Order Order;
            internal Vector3 Point;
            internal float Until;
            internal bool Arrived;
            internal float EngagedSince;
        }

        private static readonly Dictionary<Squad, Intel> Squads = new Dictionary<Squad, Intel>();
        private static readonly Dictionary<Squad, Hold> Holds = new Dictionary<Squad, Hold>();
        private static readonly List<Flank> Flanks = new List<Flank>();
        private static readonly Dictionary<Order, int> OrderBonus = new Dictionary<Order, int>();
        private static readonly Dictionary<SpawnPoint, int> LastOwner = new Dictionary<SpawnPoint, int>();
        private static readonly Dictionary<SpawnPoint, float> LostAt = new Dictionary<SpawnPoint, float>();
        private static readonly List<Squad> Scratch = new List<Squad>();
        private static readonly List<Actor> ScratchActors = new List<Actor>();

        /// <summary>
        /// What each team has seen, and when: enemy -> the last time a bot on that team had eyes on
        /// it. Cleared only by death or by age (<see cref="IntelMemory"/>), so the commander keeps a
        /// picture across passes instead of starting from nothing every three seconds.
        /// </summary>
        private static readonly Dictionary<Actor, float>[] SeenAt =
        {
            new Dictionary<Actor, float>(),
            new Dictionary<Actor, float>()
        };

        private static MethodInfo _coverTowardsPosition;
        private static MethodInfo _coverTowardsDirection;
        private static MethodInfo _issueMovement;
        private static FieldInfo _lookDirection;
        private static FieldInfo _scriptedConsumer;
        private static readonly object[] OneArg = new object[1];
        private static NNConstraint _navmesh;

        private static float _nextTick;
        private static float _nextSquadPass;
        private static float _nextCommander;
        private static int _logged;
        private static int _loggedHolds;
        private static int _loggedDefend;

        /// <summary>
        /// <c>TriggerOnSquadRequestsNewOrder.activeConsumer</c>: a map script that decides what a
        /// squad does when it asks for a new order. Per-assembly access, because the field is in a
        /// namespace of its own.
        /// </summary>
        private static FieldInfo ScriptedConsumer
        {
            get
            {
                if (_scriptedConsumer == null)
                {
                    _scriptedConsumer = AccessTools.Field(
                        typeof(Ravenfield.Trigger.TriggerOnSquadRequestsNewOrder), "activeConsumer");
                }

                return _scriptedConsumer;
            }
        }

        internal static void Reset()
        {
            while (Maneuvers.Count > 0) { ReleaseManeuver(Maneuvers.Count - 1, false); }
            Squads.Clear();
            Holds.Clear();
            Flanks.Clear();
            OrderBonus.Clear();
            LastOwner.Clear();
            LostAt.Clear();
            SeenAt[0].Clear();
            SeenAt[1].Clear();
            ResetCombat();
            _nextTick = 0f;
            _nextSquadPass = 0f;
            _nextCommander = 0f;
            _logged = 0;
            _loggedHolds = 0;
            _loggedDefend = 0;
        }

        /// <summary>Polled from <see cref="HudRunner.Update"/>.</summary>
        internal static void Tick()
        {
            // Platoon coordination sends squads to support through the same flanks, so they are
            // looked after whenever either feature is on.
            bool on = On;
            bool infantry = on && InfantryManeuvers.Value;
            if (!infantry && Maneuvers.Count > 0) { TickInfantryManeuvers(Time.time, false); }
            if ((!on && !Platoon.On) || GameManager.instance == null || ActorManager.instance == null ||
                Time.time < _nextTick)
            {
                return;
            }

            _nextTick = Time.time + 0.2f;

            try
            {
                if (!on)
                {
                    if (Time.time >= _nextSquadPass)
                    {
                        _nextSquadPass = Time.time + 2f;
                        UpdateFlanks();
                    }

                    return;
                }

                UpdateSquads();
                if (infantry) { TickInfantryManeuvers(Time.time, true); }

                if (Time.time >= _nextSquadPass)
                {
                    _nextSquadPass = Time.time + 2f;
                    UpdateFlanks();
                    if (FlankSupport.Value)
                    {
                        StartFlanks(0);
                        StartFlanks(1);
                    }
                    if (infantry)
                    {
                        StartInfantryManeuvers(0, Time.time);
                        StartInfantryManeuvers(1, Time.time);
                    }
                }

                if (Time.time >= _nextCommander)
                {
                    _nextCommander = Time.time + CommanderInterval;
                    UpdateCommander();
                }
            }
            catch (Exception e)
            {
                // A squad disbanding mid-pass must not take the mod's HUD loop down with it.
                if (_logged++ < 5)
                {
                    MissionGunnerPlugin.Log.LogWarning("tactics: " + e);
                }
            }
        }

        // ------------------------------------------------------------------ squad level

        private static void UpdateSquads()
        {
            float now = Time.time;
            for (int team = 0; team < 2; team++)
            {
                var squads = ActorManager.GetSquadsOnTeam(team);
                if (squads == null)
                {
                    continue;
                }

                for (int s = 0; s < squads.Count; s++)
                {
                    var squad = squads[s];
                    if (squad == null || squad.disbanded || squad.aiMembers.Count == 0)
                    {
                        continue;
                    }

                    var intel = GetIntel(squad);
                    Observe(squad, intel, now);

                    for (int i = 0; i < squad.aiMembers.Count; i++)
                    {
                        var ai = squad.aiMembers[i];
                        if (ai == null || ai.actor == null || ai.actor.dead)
                        {
                            continue;
                        }

                        if (CoverWhenEngaged.Value && MayTakeCover(squad, ai))
                        {
                            if (BetterCover.Value)
                            {
                                EngageCover(ai, intel);
                            }
                            else
                            {
                                TakeCoverWhenEngaged(ai);
                            }
                        }

                        if (WatchContact.Value)
                        {
                            Watch(squad, intel, ai, i, now);
                        }

                        if (SupportPositions.Value && intel.Located && now - intel.Seen <= ContactFresh)
                        {
                            PositionSupport(squad, intel, ai, now);
                        }

                        if (SuppressFire.Value)
                        {
                            SuppressingFire(squad, intel, ai, now);
                        }
                    }

                    if (SuppressFire.Value)
                    {
                        PickSuppressor(squad, intel, now);
                    }
                }
            }
        }

        /// <summary>Updates what the squad knows: the enemy a member is fighting, or where fire comes from.</summary>
        private static void Observe(Squad squad, Intel intel, float now)
        {
            float best = float.MaxValue;
            bool located = false;
            Vector3 contact = Vector3.zero;

            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai == null || ai.actor == null || ai.actor.dead)
                {
                    continue;
                }

                // Air fire is a reason to seek cover, not a ground position to flank. Do not
                // project the aircraft's bearing onto the ground as an imaginary infantry contact.
                if (ai.HasSpottedTarget() && CalloutContext.IsAircraft(ai.target))
                {
                    continue;
                }

                if (ai.HasSpottedTarget() && CalloutContext.GroundCombatTarget(ai, ai.target))
                {
                    float distance = (ai.target.Position() - ai.actor.Position()).sqrMagnitude;
                    if (!located || distance < best)
                    {
                        located = true;
                        best = distance;
                        contact = ai.target.Position();
                        intel.Target = ai.target;
                    }

                    if (ai.target.team >= 0 && ai.target.team < 2 && ai.target.team != squad.team)
                    {
                        SeenAt[squad.team][ai.target] = now;
                    }
                }
                else if (!located && ai.IsTakingFire())
                {
                    Vector3 direction = ai.takingFireDirection;
                    direction.y = 0f;
                    if (direction.sqrMagnitude > 0.0001f)
                    {
                        contact = ai.actor.Position() + direction.normalized * UnlocatedRange;
                        best = float.MaxValue;
                    }
                }
            }

            if (located)
            {
                intel.Contact = contact;
                intel.Located = true;
                intel.Seen = now;
            }
            else
            {
                if (intel.Located || now - intel.Seen > ContactFresh)
                {
                    intel.Target = null; // a guess is not this man any more
                }

                if (best == float.MaxValue && contact != Vector3.zero &&
                     (!intel.Located || now - intel.Seen > ContactFresh))
                {
                    // Only heard: do not overwrite a recent real sighting with a guess.
                    intel.Contact = contact;
                    intel.Located = false;
                    intel.Seen = now;
                }
            }
        }

        /// <summary>
        /// Vanilla takes temporary cover only inside close-quarters cells. Anywhere else a bot under
        /// fire now does the same: cover facing the enemy it is fighting, or facing the direction the
        /// fire comes from. The squad's own temporary-cover timer (16 s, then a 12 s cooldown) still
        /// decides when it gets up and moves on, so a squad cannot be pinned forever.
        ///
        /// When better cover is disabled, use the game's own directional search.
        /// </summary>
        private static void TakeCoverWhenEngaged(AiActorController ai)
        {
            if (_coverTowardsPosition == null)
            {
                _coverTowardsPosition = AccessTools.Method(typeof(AiActorController), "FindTemporaryCoverTowardsPosition");
                _coverTowardsDirection = AccessTools.Method(typeof(AiActorController), "FindTemporaryCoverTowardsDirection");
            }

            if (ai.HasSpottedTarget() && ai.target != null)
            {
                OneArg[0] = ai.target.CenterPosition();
                if (_coverTowardsPosition != null)
                {
                    _coverTowardsPosition.Invoke(ai, OneArg);
                }
            }
            else
            {
                OneArg[0] = ai.takingFireDirection;
                if (_coverTowardsDirection != null)
                {
                    _coverTowardsDirection.Invoke(ai, OneArg);
                }
            }
        }

        /// <summary>
        /// Whether this bot may be sent to temporary cover right now: the vanilla state checks
        /// both cover searches share. One-shot orders (drills, player moves, vehicles) are never
        /// overridden, close quarters keep the game's own behaviour, and the squad's timer still
        /// decides when cover may be taken at all.
        /// </summary>
        private static bool MayTakeCover(Squad squad, AiActorController ai)
        {
            if (!ai.IsTakingFire() || !squad.AllowTakeTemporaryCover())
            {
                return false;
            }

            var actor = ai.actor;
            if (actor.IsSeated() || actor.IsSwimming() || actor.IsOnLadder() || actor.parachuteDeployed ||
                actor.fallenOver || ai.IsEnteringVehicle() || ai.isCompletingPlayerMoveOrder ||
                ai.IsFollowingScriptedPath() || ai.isDefaultMovementOverridden || ai.IsDeployingSmoke() ||
                ai.IsRepairing() || BotDirector.Traversing(actor))
            {
                return false;
            }

            // A drill has put this bot on a cover of its own; sending it to a temporary one would
            // walk it out of the bound the player ordered.
            if (Lltb.Drilling(ai))
            {
                return false;
            }

            if (actor.activeWeapon == null || actor.activeWeapon.IsMeleeWeapon())
            {
                return false;
            }

            // Vanilla already handles close quarters; a bot holding a real cover point (defending)
            // stays on it.
            if (CoverManager.instance == null || CoverManager.instance.IsInCqcCell(actor.Position()))
            {
                return false;
            }

            if (ai.HasCover() && !ai.IsInTemporaryCover())
            {
                return false;
            }

            // A follower that has fallen behind catches up first, the same rule vanilla uses for
            // combat movement.
            var leader = squad.Leader();
            if (!ai.isSquadLeader && leader != null && leader.actor != null &&
                Vector3.Distance(actor.Position(), leader.actor.Position()) > squad.acceptedFollowerLagDistance)
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// A member with nothing to shoot at, standing still, watches the squad's contact instead of
        /// a random spawn point. Members fan out a few degrees either side so the squad covers a
        /// sector rather than one line. Looking that way is also what lets them spot the enemy.
        /// </summary>
        private static void Watch(Squad squad, Intel intel, AiActorController ai, int index, float now)
        {
            if (now - intel.Seen > WatchMemory)
            {
                return;
            }

            var actor = ai.actor;
            if (ai.HasSpottedTarget() || ai.IsTakingFire() || ai.HasPath() || ai.RecentlyFired(1f) ||
                !ai.IsAlert() || actor.IsSeated() || actor.fallenOver)
            {
                return;
            }

            Vector3 eye = actor.CenterPosition();
            Vector3 look = intel.Contact - eye;
            if (look.sqrMagnitude < 4f)
            {
                return;
            }

            int count = Mathf.Max(1, squad.aiMembers.Count);
            float spread = (index - (count - 1) * 0.5f) * WatchSpread;
            look = Quaternion.Euler(0f, spread, 0f) * look;

            if (_lookDirection == null)
            {
                _lookDirection = AccessTools.Field(typeof(AiActorController), "targetLookDirection");
            }

            if (_lookDirection == null)
            {
                return;
            }

            _lookDirection.SetValue(ai, look);
            ai.DisableAutoLookAround(1f);
        }

        /// <summary>
        /// Called from the <c>UpdateSprintFlag</c> postfix. Vanilla stops the leader sprinting away
        /// from lagging followers only on Attack orders; the same is now true of every order.
        /// </summary>
        internal static bool AllowLeaderSprint(AiActorController ai, bool sprint)
        {
            if (!sprint || !On || !KeepSquadTogether.Value || ai == null || !ai.isSquadLeader)
            {
                return sprint;
            }

            var squad = ai.squad;
            if (squad == null || squad.HasPlayerLeader() || squad.HasSquadVehicle() || squad.members.Count < 2 ||
                ai.IsMovingToCover())
            {
                return sprint;
            }

            // A drill may deliberately leave half the team behind while the other half runs back;
            // keeping the squad together must not turn its bound into a walk.
            if (Lltb.Drilling(ai))
            {
                return sprint;
            }

            return squad.meanFollowerDistance <= squad.acceptedFollowerLagDistance;
        }

        // ------------------------------------------------------------------ flanking

        /// <summary>
        /// A squad in a firefight gets help from one nearby squad that is not fighting: it is sent to a
        /// point beside the enemy, along the front, on the side it is already on. When it gets there
        /// (or finds the enemy on the way) it goes back to its own order.
        /// </summary>
        private static void StartFlanks(int team)
        {
            var squads = ActorManager.GetSquadsOnTeam(team);
            if (squads == null)
            {
                return;
            }

            float now = Time.time;
            for (int s = 0; s < squads.Count; s++)
            {
                var pinned = squads[s];
                Intel intel;
                if (pinned == null || pinned.disbanded || !Squads.TryGetValue(pinned, out intel))
                {
                    continue;
                }

                if (!intel.Located || now - intel.Seen > ContactFresh || !pinned.IsTakingFire() ||
                    now - intel.LastSupported < FlankCooldown || IsHelping(pinned) || Maneuvering(pinned))
                {
                    continue;
                }

                var pinnedLeader = pinned.Leader();
                if (pinnedLeader == null || pinnedLeader.actor == null)
                {
                    continue;
                }

                Squad helper = FindHelper(squads, pinned, intel.Contact, now, FlankRange.Value, null);
                bool fromLeft;
                if (helper == null || !Send(helper, pinned, pinnedLeader.actor.Position(), intel.Contact, out fromLeft))
                {
                    continue;
                }

                intel.LastSupported = now;
                Lltb.OnFlank(helper, pinned, intel.Contact, fromLeft);
                Platoon.OnFlank(helper, pinned, intel.Contact, fromLeft);
            }
        }

        /// <summary>
        /// Platoon coordination: the player called for support at <paramref name="contact"/>. The
        /// nearest free squad that <paramref name="eligible"/> allows flanks it, as for a pinned squad.
        /// </summary>
        internal static Squad SendSupport(Squad supported, Vector3 contact, float range, out bool fromLeft,
                                          Func<Squad, bool> eligible)
        {
            fromLeft = false;
            var leader = supported != null ? supported.Leader() : null;
            var squads = leader != null && leader.actor != null ? ActorManager.GetSquadsOnTeam(supported.team) : null;
            if (squads == null)
            {
                return null;
            }

            var helper = FindHelper(squads, supported, contact, Time.time, range, eligible);
            return helper != null && Send(helper, supported, leader.actor.Position(), contact, out fromLeft) ? helper : null;
        }

        /// <summary>Sends the helper to a point beside the enemy, along the front, on its own side.</summary>
        private static bool Send(Squad helper, Squad pinned, Vector3 from, Vector3 contact, out bool fromLeft)
        {
            fromLeft = false;
            Vector3 front = contact - from;
            front.y = 0f;
            if (front.sqrMagnitude < 1f)
            {
                return false;
            }

            front.Normalize();
            var left = new Vector3(-front.z, 0f, front.x);
            Vector3 helperPosition = helper.Leader().actor.Position();
            fromLeft = Vector3.Dot(helperPosition - from, left) >= 0f;

            // A flank has to actually be one. Forty-five metres sideways is inside the enemy's own
            // fight: the helper walked into the same firefight from a slightly different angle and
            // stopped being a supporting element. The hook now scales with the range - about a third
            // of the distance to the contact, never less than eighty metres - and is set back from
            // the enemy line so the squad is not walking past it to get there.
            float distance = Vector3.Distance(from, contact);
            float offset = Mathf.Clamp(distance * 0.35f, FlankMinOffset, FlankMaxOffset);
            float setback = Mathf.Clamp(distance * 0.15f, FlankSetBackMin, FlankSetBackMax);

            Vector3 point = contact - front * setback + left * (fromLeft ? offset : -offset);
            if (!SnapToNavmesh(ref point))
            {
                return false;
            }

            float now = Time.time;
            helper.MoveTo(point);
            Flanks.Add(new Flank
            {
                Helper = helper,
                Supported = pinned,
                Order = helper.order,
                Point = point,
                Until = now + FlankTimeout
            });

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "tactics: team " + helper.team + " squad " + helper.number + " flanks " +
                    (fromLeft ? "left" : "right") + " of squad " + pinned.number + "'s contact, " +
                    Mathf.RoundToInt(Vector3.Distance(helperPosition, point)) + " m to go");
            }

            return true;
        }

        private static Squad FindHelper(List<Squad> squads, Squad pinned, Vector3 contact, float now, float range,
                                        Func<Squad, bool> eligible)
        {
            Squad best = null;
            float bestDistance = range;

            for (int i = 0; i < squads.Count; i++)
            {
                var squad = squads[i];
                if (squad == null || squad == pinned || squad.disbanded || squad.HasPlayerLeader() ||
                    squad.HasSquadVehicle() || squad.members.Count < 2 || IsFlanking(squad) || Maneuvering(squad) ||
                    (eligible != null && !eligible(squad)))
                {
                    continue;
                }

                // Only a squad on the move is free to help. Defenders hold their point, and an order
                // that follows another squad re-plans its movement every few seconds by itself.
                if (squad.order == null || squad.order.isIssuedByPlayer || squad.order.targetSquad != null ||
                    (squad.order.type != Order.OrderType.Attack && squad.order.type != Order.OrderType.Move))
                {
                    continue;
                }

                var leader = squad.Leader() as AiActorController;
                if (leader == null || leader.actor == null || leader.actor.dead || leader.actor.IsSeated())
                {
                    continue;
                }

                Intel intel;
                if ((Squads.TryGetValue(squad, out intel) && now - intel.Seen < ContactFresh * 2f) ||
                    CalloutContext.HasGroundCombatContact(squad))
                {
                    continue; // fighting its own fight
                }

                float distance = Vector3.Distance(leader.actor.Position(), contact);
                if (distance < FlankMinRange || distance >= bestDistance)
                {
                    continue;
                }

                best = squad;
                bestDistance = distance;
            }

            return best;
        }

        private static void UpdateFlanks()
        {
            float now = Time.time;
            for (int i = Flanks.Count - 1; i >= 0; i--)
            {
                var flank = Flanks[i];
                var helper = flank.Helper;
                var leader = helper != null && !helper.disbanded ? helper.Leader() as AiActorController : null;

                // The squad's own life moved on: it died, or it was given a different order. Seeing
                // the enemy is not a reason to abandon a flank any more - that is what the flank is
                // for - but being pinned short of the point for too long is.
                if (leader == null || leader.actor == null || leader.actor.dead || helper.order != flank.Order)
                {
                    Flanks.RemoveAt(i);
                    continue;
                }

                Vector3 delta = leader.actor.Position() - flank.Point;
                delta.y = 0f;

                if (!flank.Arrived && delta.magnitude <= FlankArrived)
                {
                    // On the flank: hold and suppress for a while instead of turning straight round
                    // and walking back. A supporting element that arrives and leaves immediately
                    // gave the pinned squad nothing.
                    flank.Arrived = true;
                    flank.Until = now + FlankHold;

                    if (Diagnostic.Value)
                    {
                        MissionGunnerPlugin.Log.LogInfo(
                            "tactics: squad " + helper.number + " is set on the flank of squad " +
                            flank.Supported.number + ", holding " + FlankHold + " s");
                    }
                }

                if (!flank.Arrived)
                {
                    if (helper.IsTakingFire() || CalloutContext.HasGroundCombatContact(helper))
                    {
                        if (flank.EngagedSince <= 0f)
                        {
                            flank.EngagedSince = now;
                        }
                        else if (now - flank.EngagedSince >= FlankBoggedDown)
                        {
                            // It has been fighting its way there for twenty seconds and is still
                            // not on the flank: it has become part of the problem, not the answer.
                            Flanks.RemoveAt(i);
                            Resume(helper);
                            continue;
                        }
                    }
                    else
                    {
                        flank.EngagedSince = 0f;
                    }
                }

                if (now < flank.Until)
                {
                    continue;
                }

                Flanks.RemoveAt(i);
                Resume(helper);
            }
        }

        /// <summary>Back to the squad's own order, without spending one of its movement re-issues.</summary>
        private static void Resume(Squad squad)
        {
            if (squad.order == null)
            {
                return;
            }

            if (_issueMovement == null)
            {
                _issueMovement = AccessTools.Method(typeof(Squad), "IssueMovement");
            }

            if (_issueMovement != null)
            {
                _issueMovement.Invoke(squad, null);
            }
        }

        private static bool IsFlanking(Squad squad)
        {
            for (int i = 0; i < Flanks.Count; i++)
            {
                if (Flanks[i].Helper == squad)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsHelping(Squad supported)
        {
            for (int i = 0; i < Flanks.Count; i++)
            {
                if (Flanks[i].Supported == supported)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Moves a point onto walkable ground, or refuses it. Shared with the fire team drills
        /// (<see cref="Lltb"/>), which bound backwards from the contact and must not aim a squadmate
        /// into a wall or off the map.
        /// </summary>
        internal static bool SnapToNavmesh(ref Vector3 point)
        {
            var astar = AstarPath.active;
            if (astar == null)
            {
                return false;
            }

            if (_navmesh == null)
            {
                _navmesh = NNConstraint.Default;
            }

            int mask = PathfindingManager.infantryGraphMask;
            _navmesh.graphMask = mask != 0 ? mask : -1;

            NNInfo info = astar.GetNearest(point, _navmesh);
            if (info.node == null || (info.position - point).ToGround().magnitude > 15f)
            {
                return false;
            }

            point = info.position;
            return true;
        }

        // ------------------------------------------------------------------ commander

        /// <summary>
        /// Called from the <c>Order.GetPriority</c> postfix: the commander's adjustment for this
        /// order, recomputed every few seconds from what the team has seen.
        /// </summary>
        internal static int PriorityBonus(Order order)
        {
            if (!On || !CommanderAwareness.Value || order == null)
            {
                return 0;
            }

            int bonus;
            return OrderBonus.TryGetValue(order, out bonus) ? bonus : 0;
        }

        /// <summary>
        /// Called from the <c>Squad.AssignOrder</c> postfix: starts the squad's commitment to the
        /// order it has just been given. See <see cref="AllowRequestNewOrder"/>.
        /// </summary>
        internal static void OnSquadOrder(Squad squad, Order order)
        {
            if (squad == null)
            {
                return;
            }

            for (int i = Maneuvers.Count - 1; i >= 0; i--)
            {
                if (Maneuvers[i].Squad == squad && Maneuvers[i].Order != order) { ReleaseManeuver(i, false); }
            }

            if (!On || !HoldOrders.Value || order == null || order.isIssuedByPlayer)
            {
                Holds.Remove(squad);
                return;
            }

            Hold hold;
            if (!Holds.TryGetValue(squad, out hold))
            {
                hold = new Hold();
                Holds[squad] = hold;
            }

            hold.Order = order;
            hold.Since = Time.time;
            hold.Reissued = Time.time;
            hold.Reissuing = 0;
        }

        /// <summary>
        /// Called from the <c>Squad.RequestNewOrder</c> prefix. False keeps the squad on the
        /// objective it already has.
        ///
        /// <see cref="Squad.UpdateOrders"/> treats three seconds with no path on the leader - after
        /// two movement re-issues - as "this squad is stuck, give it another job". Nothing checks
        /// whether the squad is simply *waiting*: for the player to mount up, for the lift, for a
        /// door. So a squad that pauses throws its objective away and asks the commander for a new
        /// one, which can be anywhere on the map, and it can do that again three seconds later.
        ///
        /// The boot-and-boat case is the one that shows: the fire team waits at the boat for the
        /// player, the commander re-tasks it, its new order names another point, the watercraft
        /// route takes the squad ashore at whatever landing zone is nearest, and the new order -
        /// with no vehicle claimed now - has the squad hunting a ground vehicle inland. It reads as
        /// the commander changing his mind every few seconds.
        ///
        /// A squad therefore keeps an order for <see cref="HoldSeconds"/> before the commander may
        /// re-task it, and while it waits its route is re-issued along the same segment so a squad
        /// that is not waiting for anything still gets unstuck. A finished order is not affected:
        /// asking for the next one is exactly what <c>RequestNewOrder</c> is for.
        /// </summary>
        internal static bool AllowRequestNewOrder(Squad squad)
        {
            try
            {
                return HoldsOrder(squad);
            }
            catch (Exception e)
            {
                // A prefix that throws would break the squad's own update. Failing to hold only
                // means the commander re-tasks the squad, which is what vanilla does.
                if (_logged++ < 5)
                {
                    MissionGunnerPlugin.Log.LogWarning("tactics: hold: " + e);
                }

                return true;
            }
        }

        private static bool HoldsOrder(Squad squad)
        {
            if (!On || !HoldOrders.Value || squad == null)
            {
                return true;
            }

            var order = squad.order;
            if (order == null || order.isIssuedByPlayer || squad.HasPlayerLeader())
            {
                return true;
            }

            // A finished order is the one thing this call is meant for.
            if (squad.OrderIsDone())
            {
                return true;
            }

            // A scripted mode may be the one deciding what a squad does next. Its trigger is
            // called from this method, so blocking the call would block the trigger too.
            if (ScriptedConsumer != null && ScriptedConsumer.GetValue(null) != null)
            {
                return true;
            }

            if (Maneuvering(squad)) { return false; }

            Hold hold;
            if (!Holds.TryGetValue(squad, out hold) || hold.Order != order)
            {
                // Given before the feature was on, or by something that did not go through
                // AssignOrder: count from now.
                hold = new Hold { Order = order, Since = Time.time, Reissued = Time.time };
                Holds[squad] = hold;
            }

            if (Time.time - hold.Since >= HoldSeconds)
            {
                return true;
            }

            // Still committed: give the route another go, along the segment it already had, so a
            // squad that is not waiting for anything is not left standing. A squad in a fight is
            // left alone - it is standing still on purpose, and re-issuing a segment takes it out
            // of cover. The segment is re-used rather than re-planned because a re-plan picks a
            // fresh landing zone for a watercraft and walks the boat up and down the shore.
            if (Time.time - hold.Reissued >= ReissueGap && hold.Reissuing++ < MaxReissues &&
                !squad.IsInCombat())
            {
                hold.Reissued = Time.time;
                squad.ReissueLastMoveSegment();
            }

            if (Diagnostic.Value && _loggedHolds < 12)
            {
                _loggedHolds++;
                MissionGunnerPlugin.Log.LogInfo(
                    "tactics: held " + Callsigns.Of(squad) + " on its " + order.type + " order (" +
                    (Time.time - hold.Since).ToString("0") + " of " + HoldSeconds.ToString("0") + " s)");
            }

            return false;
        }

        /// <summary>Drops holds for squads that have gone, or changed order since.</summary>
        private static void PruneHolds()
        {
            if (Holds.Count == 0)
            {
                return;
            }

            Scratch.Clear();
            foreach (var pair in Holds)
            {
                if (pair.Key == null || pair.Key.disbanded || pair.Key.order != pair.Value.Order)
                {
                    Scratch.Add(pair.Key);
                }
            }

            for (int i = 0; i < Scratch.Count; i++)
            {
                Holds.Remove(Scratch[i]);
            }
        }

        // ------------------------------------------------------------------ transport

        /// <summary>
        /// Called from the <c>Squad.CanReachSpawnPoint</c> postfix. False leaves the game's answer
        /// alone; true says a squad in a boat can reach a point it can land near.
        ///
        /// <see cref="Squad.CanReachSpawnPoint"/> asks the *point's own vehicle filter* whether the
        /// squad's vehicle belongs there, which a watercraft fails for anything inland - even a beach
        /// the boat can sail right up to. <see cref="Squad.CarryOutOrder"/> reads "cannot reach" as a
        /// reason to get out: with no vehicle it takes a Roam order from where it last reached, and
        /// with one it simply calls <c>ExitVehicle</c> - which, for a boat in open water, means the
        /// squad steps out into the sea, abandons the boat, and then picks up whatever ground
        /// vehicle is at that spawn point. That is the squad "exiting a boat in the middle of
        /// nowhere".
        ///
        /// The game already has the right answer for a boat: <see cref="Squad.MoveToSpawnPoint"/>
        /// sails a watercraft to one of the point's landing zones, marks that segment
        /// <c>exitVehicleOnComplete</c>, and only then puts the squad ashore to walk the rest. So a
        /// point with a landing zone is reachable by boat, and the squad gets to sail it.
        /// </summary>
        internal static bool ReachesByBoat(Squad squad, SpawnPoint target)
        {
            if (!On || squad == null || target == null)
            {
                return false;
            }

            var vehicle = squad.squadVehicle;
            if (vehicle == null || vehicle.dead || !vehicle.IsWatercraft())
            {
                return false;
            }

            // MoveToSpawnPoint's boat branch is what needs the landing zone; without one it would
            // just re-plan a route the boat cannot walk and the squad would be stuck ashore.
            return target.landingZones != null && target.landingZones.Count > 0;
        }

        private static void UpdateCommander()
        {
            PruneHolds();

            float now = Time.time;
            var points = ActorManager.instance.spawnPoints;
            if (points == null || OrderManager.instance == null)
            {
                return;
            }

            for (int i = 0; i < points.Length; i++)
            {
                var point = points[i];
                if (point == null)
                {
                    continue;
                }

                int last;
                if (LastOwner.TryGetValue(point, out last) && last != point.owner && last >= 0 && last < 2)
                {
                    LostAt[point] = now;
                    if (Diagnostic.Value)
                    {
                        MissionGunnerPlugin.Log.LogInfo("tactics: team " + last + " lost " + point.shortName);
                    }
                }

                LastOwner[point] = point.owner;
            }

            // Intel outlives the pass that collected it: an enemy counts for as long as a bot has
            // seen it recently, not for one three-second window.
            PruneIntel(now);

            OrderBonus.Clear();
            if (!CommanderAwareness.Value)
            {
                return;
            }

            for (int i = 0; i < points.Length; i++)
            {
                var point = points[i];
                if (point == null)
                {
                    continue;
                }

                List<Order> orders;
                try
                {
                    orders = OrderManager.GetOrdersOfSpawnPoint(point);
                }
                catch (KeyNotFoundException)
                {
                    continue;
                }

                for (int o = 0; o < orders.Count; o++)
                {
                    int bonus = Evaluate(orders[o], now);
                    if (bonus != 0)
                    {
                        OrderBonus[orders[o]] = bonus;
                    }
                }
            }
        }

        /// <summary>Forgets enemies nobody has seen for <see cref="IntelMemory"/>, and the dead.</summary>
        private static void PruneIntel(float now)
        {
            for (int team = 0; team < 2; team++)
            {
                var seen = SeenAt[team];
                if (seen.Count == 0)
                {
                    continue;
                }

                ScratchActors.Clear();
                foreach (var pair in seen)
                {
                    if (pair.Key == null || pair.Key.dead || now - pair.Value > IntelMemory)
                    {
                        ScratchActors.Add(pair.Key);
                    }
                }

                for (int i = 0; i < ScratchActors.Count; i++)
                {
                    seen.Remove(ScratchActors[i]);
                }
            }
        }

        private static int Evaluate(Order order, float now)
        {
            if (order == null || order.isIssuedByPlayer || order.source == null || order.target == null)
            {
                return 0;
            }

            int team = order.source.owner;
            if (team < 0 || team > 1)
            {
                return 0;
            }

            var target = order.target;
            int enemies = KnownEnemiesNear(team, target, now);

            if (order.type == Order.OrderType.Defend)
            {
                // Early warning: reinforce a point the enemy is seen closing on, before vanilla's
                // under-attack bonus kicks in once the capture has already started.
                //
                // The bonus has to be able to actually win. A defend order's base priority is 0
                // next to an attack order's 4 (6 for an unsafe target), so returning Mathf.Min(
                // enemies, 3) here could never outrank even one attack order: the branch was dead
                // code. A known enemy on ground we hold is now worth more than taking more ground.
                if (enemies <= 0)
                {
                    return 0;
                }

                int defend = 3 + Mathf.Min(enemies, 3) * 2; // 5, 7, 9
                if (target.owner == team)
                {
                    defend += 2;                            // it is ours: losing it is the alarm
                }

                if (Diagnostic.Value && _loggedDefend < 8)
                {
                    _loggedDefend++;
                    MissionGunnerPlugin.Log.LogInfo(
                        "tactics: defend " + target.shortName + " worth " + defend + " (" + enemies +
                        " enemies known" + (target.owner == team ? ", ours" : "") + ")");
                }

                return defend;
            }

            if (order.type != Order.OrderType.Attack)
            {
                return 0;
            }

            int bonus = 0;

            // Counter-attack a point lost a moment ago, while its new owners are few and not dug in.
            float lost;
            if (LostAt.TryGetValue(target, out lost) && now - lost < CounterattackWindow &&
                LastOwner.ContainsKey(target) && target.owner != team)
            {
                bonus += 2;
            }

            // Do not feed squads one at a time into a point known to be held in strength; once
            // enough of the team is already going there, the next squad is welcome to join.
            int committed = CommittedTo(team, target);
            if (enemies > committed + 2)
            {
                bonus -= 2;
            }
            else if (enemies == 0 && target.owner < 0)
            {
                bonus += 1; // nobody seen near a neutral point: take it
            }

            return bonus;
        }

        /// <summary>
        /// How much enemy strength the team knows is on or near a point.
        ///
        /// An enemy counts while it has been seen within <see cref="IntelMemory"/>, so the picture
        /// survives the pass that took it. A crewed vehicle counts once, at
        /// <see cref="VehicleWeight"/>, rather than as one rifleman per man inside it: an APC with
        /// three men in it is not three riflemen, and counting it as such is what let the commander
        /// feed a squad into armour on the arithmetic that it was only slightly outnumbered.
        /// </summary>
        private static int KnownEnemiesNear(int team, SpawnPoint point, float now)
        {
            float radius = point.GetCaptureRange() + ThreatRadius;
            float radiusSqr = radius * radius;
            Vector3 center = point.transform.position;
            int count = 0;

            HashSet<Vehicle> vehicles = null;

            foreach (var pair in SeenAt[team])
            {
                var enemy = pair.Key;
                if (enemy == null || enemy.dead || now - pair.Value > IntelMemory)
                {
                    continue;
                }

                if ((enemy.Position() - center).ToGround().sqrMagnitude > radiusSqr)
                {
                    continue;
                }

                var vehicle = enemy.IsSeated() && enemy.seat != null ? enemy.seat.vehicle : null;
                if (vehicle != null)
                {
                    if (vehicles == null)
                    {
                        vehicles = new HashSet<Vehicle>();
                    }

                    if (!vehicles.Add(vehicle))
                    {
                        continue; // already counted for this vehicle
                    }

                    count += VehicleWeight;
                    continue;
                }

                count++;
            }

            return count;
        }

        private static int CommittedTo(int team, SpawnPoint point)
        {
            var squads = ActorManager.GetSquadsOnTeam(team);
            if (squads == null)
            {
                return 0;
            }

            int members = 0;
            for (int i = 0; i < squads.Count; i++)
            {
                var squad = squads[i];
                if (squad != null && !squad.disbanded && squad.order != null &&
                    squad.order.type == Order.OrderType.Attack && squad.order.target == point)
                {
                    members += squad.members.Count;
                }
            }

            return members;
        }

        private static Intel GetIntel(Squad squad)
        {
            Intel intel;
            if (!Squads.TryGetValue(squad, out intel))
            {
                // Squads come and go all game; drop the disbanded ones before the table grows.
                if (Squads.Count > 256)
                {
                    Scratch.Clear();
                    foreach (var key in Squads.Keys)
                    {
                        if (key == null || key.disbanded)
                        {
                            Scratch.Add(key);
                        }
                    }

                    for (int i = 0; i < Scratch.Count; i++)
                    {
                        Squads.Remove(Scratch[i]);
                    }
                }

                intel = new Intel();
                Squads[squad] = intel;
            }

            return intel;
        }
    }
}
