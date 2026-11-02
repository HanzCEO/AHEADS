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
    ///
    /// This class adds those decisions on top of the vanilla AI rather than replacing it:
    /// fire from cover when engaged anywhere on the map, keep the squad together, watch the squad's
    /// contact, send a nearby squad round the flank of a squad in contact, and adjust the
    /// commander's order priorities from what the team has actually seen. Everything it uses is
    /// what the team's bots know: an enemy counts only once a bot on that team has spotted it.
    /// </summary>
    internal static class Tactics
    {
        internal static ConfigEntry<bool> Enabled;

        /// <summary>Enabled, and the "Squad Tactics" box on the "AHEADS: The Brotherhood" mutator is ticked.</summary>
        internal static bool On
        {
            get { return Enabled.Value && Mutators.Active(Mutators.Feature.Tactics); }
        }

        internal static ConfigEntry<bool> CoverWhenEngaged;
        internal static ConfigEntry<bool> KeepSquadTogether;
        internal static ConfigEntry<bool> WatchContact;
        internal static ConfigEntry<bool> FlankSupport;
        internal static ConfigEntry<float> FlankRange;
        internal static ConfigEntry<bool> CommanderAwareness;
        internal static ConfigEntry<bool> Diagnostic;

        // Squad knowledge.
        private const float ContactFresh = 8f;          // a contact this old still pins the squad
        private const float WatchMemory = 20f;          // how long idle members keep watching it
        private const float UnlocatedRange = 60f;       // where a heard shooter is assumed to be
        private const float WatchSpread = 12f;          // degrees between members' watch lines

        // Flanking.
        private const float FlankMinRange = 50f;
        private const float FlankOffset = 45f;          // sideways from the enemy, along the front
        private const float FlankSetBack = 15f;         // short of the enemy, on our side
        private const float FlankTimeout = 60f;
        private const float FlankArrived = 12f;
        private const float FlankCooldown = 45f;        // per supported squad

        // Commander.
        private const float CommanderInterval = 3f;
        private const float ThreatRadius = 80f;         // beyond a point's capture range
        private const float CounterattackWindow = 90f;

        private sealed class Intel
        {
            internal Vector3 Contact;
            internal bool Located;
            internal float Seen = -999f;
            internal float LastSupported = -999f;
        }

        private sealed class Flank
        {
            internal Squad Helper;
            internal Squad Supported;
            internal Order Order;
            internal Vector3 Point;
            internal float Until;
        }

        private static readonly Dictionary<Squad, Intel> Squads = new Dictionary<Squad, Intel>();
        private static readonly List<Flank> Flanks = new List<Flank>();
        private static readonly Dictionary<Order, int> OrderBonus = new Dictionary<Order, int>();
        private static readonly Dictionary<SpawnPoint, int> LastOwner = new Dictionary<SpawnPoint, int>();
        private static readonly Dictionary<SpawnPoint, float> LostAt = new Dictionary<SpawnPoint, float>();
        private static readonly List<Squad> Scratch = new List<Squad>();
        private static readonly HashSet<Actor>[] Known = { new HashSet<Actor>(), new HashSet<Actor>() };

        private static MethodInfo _coverTowardsPosition;
        private static MethodInfo _coverTowardsDirection;
        private static MethodInfo _issueMovement;
        private static FieldInfo _lookDirection;
        private static readonly object[] OneArg = new object[1];
        private static NNConstraint _navmesh;

        private static float _nextTick;
        private static float _nextSquadPass;
        private static float _nextCommander;
        private static int _logged;

        internal static void Reset()
        {
            Squads.Clear();
            Flanks.Clear();
            OrderBonus.Clear();
            LastOwner.Clear();
            LostAt.Clear();
            Known[0].Clear();
            Known[1].Clear();
            _nextTick = 0f;
            _nextSquadPass = 0f;
            _nextCommander = 0f;
            _logged = 0;
        }

        /// <summary>Polled from <see cref="HudRunner.Update"/>.</summary>
        internal static void Tick()
        {
            // Platoon coordination sends squads to support through the same flanks, so they are
            // looked after whenever either feature is on.
            bool on = On;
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

                if (Time.time >= _nextSquadPass)
                {
                    _nextSquadPass = Time.time + 2f;
                    UpdateFlanks();
                    if (FlankSupport.Value)
                    {
                        StartFlanks(0);
                        StartFlanks(1);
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

                        if (CoverWhenEngaged.Value)
                        {
                            TakeCoverWhenEngaged(squad, ai);
                        }

                        if (WatchContact.Value)
                        {
                            Watch(squad, intel, ai, i, now);
                        }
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

                if (ai.HasSpottedTarget() && ai.target != null && !ai.target.dead)
                {
                    float distance = (ai.target.Position() - ai.actor.Position()).sqrMagnitude;
                    if (!located || distance < best)
                    {
                        located = true;
                        best = distance;
                        contact = ai.target.Position();
                    }

                    if (ai.target.team >= 0 && ai.target.team < 2 && ai.target.team != squad.team)
                    {
                        Known[squad.team].Add(ai.target);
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
            else if (best == float.MaxValue && contact != Vector3.zero &&
                     (!intel.Located || now - intel.Seen > ContactFresh))
            {
                // Only heard: do not overwrite a recent real sighting with a guess.
                intel.Contact = contact;
                intel.Located = false;
                intel.Seen = now;
            }
        }

        /// <summary>
        /// Vanilla takes temporary cover only inside close-quarters cells. Anywhere else a bot under
        /// fire now does the same: cover facing the enemy it is fighting, or facing the direction the
        /// fire comes from. The squad's own temporary-cover timer (16 s, then a 12 s cooldown) still
        /// decides when it gets up and moves on, so a squad cannot be pinned forever.
        /// </summary>
        private static void TakeCoverWhenEngaged(Squad squad, AiActorController ai)
        {
            if (!ai.IsTakingFire() || !squad.AllowTakeTemporaryCover())
            {
                return;
            }

            var actor = ai.actor;
            if (actor.IsSeated() || actor.IsSwimming() || actor.IsOnLadder() || actor.parachuteDeployed ||
                actor.fallenOver || ai.IsEnteringVehicle() || ai.isCompletingPlayerMoveOrder ||
                ai.IsFollowingScriptedPath())
            {
                return;
            }

            if (actor.activeWeapon == null || actor.activeWeapon.IsMeleeWeapon())
            {
                return;
            }

            // Vanilla already handles close quarters; a bot holding a real cover point (defending)
            // stays on it.
            if (CoverManager.instance == null || CoverManager.instance.IsInCqcCell(actor.Position()))
            {
                return;
            }

            if (ai.HasCover() && !ai.IsInTemporaryCover())
            {
                return;
            }

            // A follower that has fallen behind catches up first, the same rule vanilla uses for
            // combat movement.
            var leader = squad.Leader();
            if (!ai.isSquadLeader && leader != null && leader.actor != null &&
                Vector3.Distance(actor.Position(), leader.actor.Position()) > squad.acceptedFollowerLagDistance)
            {
                return;
            }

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
                    now - intel.LastSupported < FlankCooldown || IsHelping(pinned))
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

            Vector3 point = contact - front * FlankSetBack + left * (fromLeft ? FlankOffset : -FlankOffset);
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
                    squad.HasSquadVehicle() || squad.members.Count < 2 || IsFlanking(squad) ||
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
                    squad.AnyMemberHasSpottedTarget())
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

                // The squad's own life moved on: it died, got a new order, or found the enemy.
                if (leader == null || leader.actor == null || leader.actor.dead || helper.order != flank.Order ||
                    helper.AnyMemberHasSpottedTarget())
                {
                    Flanks.RemoveAt(i);
                    continue;
                }

                Vector3 delta = leader.actor.Position() - flank.Point;
                delta.y = 0f;
                if (delta.magnitude > FlankArrived && now < flank.Until)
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

        private static bool SnapToNavmesh(ref Vector3 point)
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

        private static void UpdateCommander()
        {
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

            // Known holds every enemy spotted since the last pass, so an enemy counts for one pass
            // (3 s) after it was last seen.
            OrderBonus.Clear();
            if (!CommanderAwareness.Value)
            {
                Known[0].Clear();
                Known[1].Clear();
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

            Known[0].Clear();
            Known[1].Clear();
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
            int enemies = KnownEnemiesNear(team, target);

            if (order.type == Order.OrderType.Defend)
            {
                // Early warning: reinforce a point the enemy is seen closing on, before vanilla's
                // under-attack bonus kicks in once the capture has already started.
                return Mathf.Min(enemies, 3);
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

        private static int KnownEnemiesNear(int team, SpawnPoint point)
        {
            float radius = point.GetCaptureRange() + ThreatRadius;
            float radiusSqr = radius * radius;
            Vector3 center = point.transform.position;
            int count = 0;

            foreach (var enemy in Known[team])
            {
                if (enemy == null || enemy.dead)
                {
                    continue;
                }

                if ((enemy.Position() - center).ToGround().sqrMagnitude <= radiusSqr)
                {
                    count++;
                }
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
