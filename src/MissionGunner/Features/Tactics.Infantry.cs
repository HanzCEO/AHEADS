using System.Collections.Generic;
using Pathfinding;
using UnityEngine;

namespace MissionGunner
{
    internal static partial class Tactics
    {
        internal static Mutators.Setting<bool> InfantryManeuvers;

        private enum ManeuverKind { HammerAndAnvil, Bounds, Withdrawal }
        private enum ManeuverPhase { Set, FirstMove, Handoff, SecondMove, Hold }

        private const float ManeuverCooldown = 32f;
        private const float ManeuverSetTime = 1.4f;
        private const float ManeuverMoveTime = 12f;
        private const float ManeuverHoldTime = 3f;
        private const float ManeuverArrival = 3f;
        private const int MaxManeuversPerTeam = 3;

        private sealed class ManeuverMember
        {
            internal AiActorController Bot;
            internal bool Anvil;
            internal bool Moving;
            internal bool Leased;
            internal CoverPoint Cover;
            internal Vector3 Destination;
            internal float RetryAt;
            internal int Attempts;
        }

        private sealed class Maneuver
        {
            internal Squad Squad;
            internal Order Order;
            internal AiActorController Leader;
            internal ManeuverKind Kind;
            internal ManeuverPhase Phase;
            internal Actor Target;
            internal Vector3 Contact;
            internal Vector3 FirstPoint;
            internal Vector3 SecondPoint;
            internal Vector3 Across;
            internal uint Area;
            internal float Until;
            internal readonly List<ManeuverMember> Members = new List<ManeuverMember>();
        }

        private static readonly List<Maneuver> Maneuvers = new List<Maneuver>();

        internal static bool Maneuvering(Squad squad)
        {
            foreach (var plan in Maneuvers)
            {
                if (plan.Squad == squad && plan.Order == squad.order) { return true; }
            }
            return false;
        }

        private static void StartInfantryManeuvers(int team, float now)
        {
            if (AstarPath.active == null || PathfindingManager.instance == null ||
                (ScriptedConsumer != null && ScriptedConsumer.GetValue(null) != null)) { return; }
            int active = 0;
            foreach (var plan in Maneuvers)
            {
                if (plan.Squad.team == team) { active++; }
            }
            var squads = ActorManager.GetSquadsOnTeam(team);
            if (squads == null) { return; }
            foreach (var squad in squads)
            {
                if (active >= MaxManeuversPerTeam) { break; }
                if (!IsInfantryOrder(squad) || Maneuvering(squad) || IsFlanking(squad) || IsHelping(squad)) { continue; }
                Intel intel;
                if (!Squads.TryGetValue(squad, out intel) || now - intel.Seen > 2.5f ||
                    now < intel.NextManeuver) { continue; }

                intel.NextManeuver = now + 5f;
                var plan = PlanManeuver(squad, intel);
                if (plan == null) { continue; }

                intel.NextManeuver = now + ManeuverCooldown;
                Maneuvers.Add(plan);
                active++;
                plan.Until = now + ManeuverSetTime;
                try
                {
                    foreach (var member in plan.Members) { SetManeuverHold(plan, member, member.Anvil); }
                }
                catch
                {
                    ReleaseManeuver(Maneuvers.Count - 1, true);
                    throw;
                }
                if (Diagnostic.Value)
                {
                    MissionGunnerPlugin.Log.LogInfo("tactics: squad " + squad.number + " starts " + plan.Kind);
                }
            }
        }

        private static bool IsInfantryOrder(Squad squad)
        {
            if (squad == null || squad.disbanded || !squad.autoAssignNewOrders || !squad.allowRequestNewOrders ||
                squad.aiMembers.Count < 3 ||
                squad.members.Count != squad.aiMembers.Count || squad.HasSquadVehicle() || squad.pickingUpPassengers)
            {
                return false;
            }
            var order = squad.order;
            return order != null && !order.isIssuedByPlayer && order.targetSquad == null &&
                ((order.type == Order.OrderType.Attack && order.target != null) ||
                    (order.type == Order.OrderType.Move && (order.target != null || order.hasOverrideTargetPosition))) &&
                !squad.OrderIsDone();
        }

        private static Maneuver PlanManeuver(Squad squad, Intel intel)
        {
            var leader = squad.Leader() as AiActorController;
            if (leader == null || leader.actor == null || leader.actor.dead) { return null; }
            Vector3 origin = leader.actor.Position();
            Vector3 front = (intel.Contact - origin).ToGround();
            float range = front.magnitude;
            if (range < 16f || range > 85f) { return null; }
            front /= range;
            Vector3 across = Vector3.Cross(Vector3.up, front);

            var available = new List<AiActorController>();
            int pressured = 0;
            foreach (var bot in squad.aiMembers)
            {
                if (bot == null || bot.actor == null || bot.actor.dead) { continue; }
                if (bot.IsFollowingScriptedPath() || Lltb.Drilling(bot)) { return null; }
                if (BotDirector.Exempt(bot) || (bot.actor.Position() - origin).sqrMagnitude > 25f * 25f) { continue; }
                available.Add(bot);
                if (bot.IsTakingFire() || Suppression.BotSuppressed(bot)) { pressured++; }
            }
            if (available.Count < 3 || !available.Contains(leader)) { return null; }
            bool withdraw = pressured * 3 >= available.Count * 2;
            if (!withdraw && (!intel.Located || intel.Target == null || intel.Target.dead || intel.Target.IsSeated()))
            {
                return null;
            }

            var node = PathfindingManager.instance.FindClosestNode(origin, PathfindingBox.Type.Infantry);
            if (node == null) { return null; }
            var plan = new Maneuver
            {
                Squad = squad, Order = squad.order, Leader = leader, Contact = intel.Contact,
                Target = withdraw ? null : intel.Target, Across = across, Area = node.Area
            };
            if (withdraw)
            {
                plan.Kind = ManeuverKind.Withdrawal;
                if (!SetManeuverPoints(plan, origin - front * 13f, origin - front * 17f)) { return null; }
            }
            else if (available.Count >= 4 && TryHook(plan, origin, front, range))
            {
                plan.Kind = ManeuverKind.HammerAndAnvil;
            }
            else
            {
                plan.Kind = ManeuverKind.Bounds;
                if (!SetManeuverPoints(plan, origin + front * 8f, origin + front * 12f)) { return null; }
            }

            // Keep the leader and automatic weapons in the first covering element when available.
            available.Remove(leader);
            available.Sort((a, b) => IsSupportWeapon(b.actor.activeWeapon).CompareTo(IsSupportWeapon(a.actor.activeWeapon)));
            available.Insert(0, leader);
            int holding = (available.Count + 1) / 2;
            for (int i = 0; i < available.Count; i++)
            {
                plan.Members.Add(new ManeuverMember { Bot = available[i], Anvil = i < holding });
            }
            return plan;
        }

        private static bool TryHook(Maneuver plan, Vector3 origin, Vector3 front, float range)
        {
            float width = Mathf.Clamp(range * 0.45f, 11f, 26f);
            for (int i = 0; i < 2; i++)
            {
                float side = (plan.Squad.number + i) % 2 == 0 ? 1f : -1f;
                Vector3 wing = plan.Across * side;
                if (SetManeuverPoints(plan, origin + front * (range * 0.35f) + wing * width,
                    origin + front * (range * 0.65f) + wing * (width * 0.8f))) { return true; }
            }
            return false;
        }

        private static bool SetManeuverPoints(Maneuver plan, Vector3 first, Vector3 second)
        {
            if (!SnapManeuverPoint(ref first, plan.Area) || !SnapManeuverPoint(ref second, plan.Area) ||
                (first - second).sqrMagnitude < 9f) { return false; }
            plan.FirstPoint = first;
            plan.SecondPoint = second;
            return true;
        }

        private static bool SnapManeuverPoint(ref Vector3 point, uint area)
        {
            Vector3 requested = point;
            if (!SnapToNavmesh(ref point) || (point - requested).sqrMagnitude > 36f) { return false; }
            var node = PathfindingManager.instance.FindClosestNode(point, PathfindingBox.Type.Infantry);
            return node != null && node.Area == area;
        }

        private static void SetManeuverHold(Maneuver plan, ManeuverMember member, bool seekCover)
        {
            var bot = member.Bot;
            member.Moving = false;
            member.Leased = true;
            BotNav.StopMovement(bot);
            var current = CurrentCover(bot);
            if (seekCover && bot.IsInCover() && ProtectsFrom(current, plan.Contact))
            {
                member.Cover = current;
            }
            else
            {
                if (bot.HasCover()) { bot.LeaveCover(); }
                member.Cover = seekCover ? PickCover(bot.actor.Position(), plan.Contact, 8f, false) : null;
                if (member.Cover != null)
                {
                    bot.ReleaseDefaultMovementOverride();
                    if (!bot.EnterCover(member.Cover)) { member.Cover = null; }
                }
            }
            bot.OverrideDefaultMovement();
            if (!bot.HasSpottedTarget()) { bot.LookAt(plan.Contact); }
        }

        private static void MoveManeuverElement(Maneuver plan, bool anvil, Vector3 point, float now)
        {
            int slot = 0;
            foreach (var member in plan.Members)
            {
                if (!member.Leased || member.Anvil != anvil || !ManeuverMemberAvailable(plan, member)) { continue; }
                float spread = (slot % 2 == 0 ? 1f : -1f) * ((slot + 1) / 2) * 1.7f;
                slot++;
                Vector3 destination = point + plan.Across * spread;
                member.Destination = SnapManeuverPoint(ref destination, plan.Area) ? destination : point;
                member.Moving = true;
                member.Attempts = 0;
                if (member.Bot.HasCover()) { member.Bot.LeaveCover(); }
                member.Cover = null;
                IssueManeuverPath(member, now);
            }
            plan.Until = now + ManeuverMoveTime;
        }

        private static void IssueManeuverPath(ManeuverMember member, float now)
        {
            BotNav.StopMovement(member.Bot);
            member.Bot.Goto(member.Destination, true);
            member.Attempts++;
            member.RetryAt = now + 1.25f;
        }

        private static bool ManeuverMemberAvailable(Maneuver plan, ManeuverMember member)
        {
            var bot = member.Bot;
            return bot != null && bot.actor != null && !bot.actor.dead && bot.GetSquad() == plan.Squad &&
                !bot.actor.IsSeated() && !bot.IsEnteringVehicle() && !bot.IsFollowingScriptedPath();
        }

        private static bool UpdateManeuver(Maneuver plan, float now)
        {
            if (!IsInfantryOrder(plan.Squad) || plan.Squad.order != plan.Order || plan.Squad.Leader() != plan.Leader ||
                (plan.Kind != ManeuverKind.Withdrawal && (plan.Target == null || plan.Target.dead))) { return false; }

            int anvil = 0;
            int wing = 0;
            bool anvilReady = false;
            bool moving = false;
            foreach (var member in plan.Members)
            {
                if (!member.Leased) { continue; }
                if (!ManeuverMemberAvailable(plan, member))
                {
                    ReleaseMember(plan, member);
                    continue;
                }
                if (member.Anvil)
                {
                    anvil++;
                    if (plan.Phase == ManeuverPhase.Set && !anvilReady) { anvilReady = CanCoverAdvance(plan, member.Bot); }
                }
                else { wing++; }
                if (!member.Moving) { continue; }
                var bot = member.Bot;
                if ((bot.actor.Position() - member.Destination).sqrMagnitude <= ManeuverArrival * ManeuverArrival)
                {
                    SetManeuverHold(plan, member, true);
                    continue;
                }
                moving = true;
                if (member.Attempts >= 3 || now < member.RetryAt || bot.HasPath() || bot.actor.fallenOver) { continue; }
                var seeker = bot.GetComponent<Seeker>();
                if (seeker == null || seeker.IsDone()) { IssueManeuverPath(member, now); }
            }
            if (anvil == 0 || wing == 0) { return false; }

            switch (plan.Phase)
            {
                case ManeuverPhase.Set:
                    if (now < plan.Until) { return true; }
                    if (plan.Kind == ManeuverKind.HammerAndAnvil && !anvilReady) { return now < plan.Until + 2.4f; }
                    plan.Phase = ManeuverPhase.FirstMove;
                    MoveManeuverElement(plan, false, plan.FirstPoint, now);
                    return true;
                case ManeuverPhase.FirstMove:
                    if (moving) { return now < plan.Until; }
                    plan.Phase = ManeuverPhase.Handoff;
                    plan.Until = now + ManeuverSetTime;
                    return true;
                case ManeuverPhase.Handoff:
                    if (now < plan.Until) { return true; }
                    plan.Phase = ManeuverPhase.SecondMove;
                    MoveManeuverElement(plan, plan.Kind != ManeuverKind.HammerAndAnvil, plan.SecondPoint, now);
                    return true;
                case ManeuverPhase.SecondMove:
                    if (moving) { return now < plan.Until; }
                    plan.Phase = ManeuverPhase.Hold;
                    plan.Until = now + ManeuverHoldTime;
                    return true;
                default:
                    return now < plan.Until;
            }
        }

        private static bool CanCoverAdvance(Maneuver plan, AiActorController bot)
        {
            var weapon = bot.actor.activeWeapon;
            return !bot.HasPath() && !bot.actor.fallenOver && weapon != null && !weapon.IsMeleeWeapon() &&
                weapon.HasAnyAmmo() && (bot.HasSpottedTarget() ||
                    !Physics.Linecast(Concealment.EyePosition(bot.actor), plan.Contact + Vector3.up,
                        CoverBlockingMask, QueryTriggerInteraction.Ignore));
        }

        internal static bool ShouldCrouchForManeuver(AiActorController bot)
        {
            if (bot == null || !bot.isDefaultMovementOverridden || bot.HasPath() || bot.IsInCover() ||
                !bot.IsTakingFire()) { return false; }
            foreach (var plan in Maneuvers)
            {
                if (plan.Squad != bot.GetSquad()) { continue; }
                foreach (var member in plan.Members)
                {
                    if (member.Bot == bot && member.Leased && !member.Moving) { return true; }
                }
            }
            return false;
        }

        private static void TickInfantryManeuvers(float now, bool active)
        {
            for (int i = Maneuvers.Count - 1; i >= 0; i--)
            {
                var plan = Maneuvers[i];
                try
                {
                    if (active && UpdateManeuver(plan, now)) { continue; }
                }
                catch
                {
                    ReleaseManeuver(i, true);
                    throw;
                }
                ReleaseManeuver(i, true);
            }
        }

        private static void ReleaseManeuver(int index, bool resume)
        {
            var plan = Maneuvers[index];
            Maneuvers.RemoveAt(index);
            foreach (var member in plan.Members) { ReleaseMember(plan, member); }
            if (resume && plan.Squad.order == plan.Order && IsInfantryOrder(plan.Squad)) { Resume(plan.Squad); }
        }

        private static void ReleaseMember(Maneuver plan, ManeuverMember member)
        {
            var bot = member.Bot;
            if (!member.Leased || bot == null) { return; }
            member.Leased = false;
            if (ManeuverMemberAvailable(plan, member))
            {
                BotNav.StopMovement(bot);
                if (member.Cover != null && CurrentCover(bot) == member.Cover) { bot.LeaveCover(); }
            }
            bot.ReleaseDefaultMovementOverride();
        }
    }
}
