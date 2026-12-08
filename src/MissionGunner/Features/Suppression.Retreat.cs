using System.Runtime.CompilerServices;
using UnityEngine;

namespace MissionGunner
{
    internal static partial class Suppression
    {
        internal const string RetreatId = "retreatToFriendlyObjective";

        private sealed class Retreat
        {
            internal float Until;
            internal Order Move;
        }

        private static ConditionalWeakTable<Squad, Retreat> _retreats = new ConditionalWeakTable<Squad, Retreat>();
        private static float _nextRetreat;

        private static Retreat NewRetreat(Squad squad) { return new Retreat(); }

        private static void ResetRetreats()
        {
            _retreats = new ConditionalWeakTable<Squad, Retreat>();
            _nextRetreat = 0f;
        }

        private static void CheckRetreats(float now)
        {
            if (now < _nextRetreat || !Mutators.Bool(Mutators.Feature.Suppression, RetreatId, false) ||
                ActorManager.instance == null || ActorManager.instance.spawnPoints == null ||
                GameManager.instance == null || GameManager.gameOver || GameManager.gameplayIsFrozen) { return; }
            _nextRetreat = now + 0.6f;
            for (int team = 0; team < 2; team++)
            {
                var squads = ActorManager.GetSquadsOnTeam(team);
                if (squads == null) { continue; }
                foreach (var squad in squads)
                {
                    if (squad == null || squad.disbanded || squad.order == null || squad.order.isIssuedByPlayer ||
                        !squad.autoAssignNewOrders || !squad.allowRequestNewOrders ||
                        squad.members.Count != squad.aiMembers.Count || squad.HasSquadVehicle() ||
                        squad.order.type == Order.OrderType.Defend && squad.order.target != null &&
                        squad.order.target.owner == team) { continue; }
                    var leader = squad.Leader() as AiActorController;
                    if (leader == null || leader.actor == null || leader.actor.dead || BotDirector.Exempt(leader)) { continue; }

                    var retreat = _retreats.GetValue(squad, NewRetreat);
                    if (retreat.Move != null && squad.order == retreat.Move)
                    {
                        var destination = retreat.Move.target;
                        if (destination != null && destination.owner == team &&
                            destination.IsInsideCaptureVolume(leader.actor.Position()))
                        {
                            squad.AssignOrder(new Order(Order.OrderType.Defend, destination, destination, true));
                            retreat.Move = null;
                        }
                        else if (destination == null || destination.owner != team)
                        {
                            retreat.Move = null;
                            squad.RequestNewOrder();
                        }
                        continue;
                    }
                    retreat.Move = null;
                    if (now < retreat.Until || !SquadUnderPressure(squad)) { continue; }
                    retreat.Until = now + 8f;
                    var target = NearestFriendly(squad, leader.actor.Position(), team);
                    if (target == null) { continue; }
                    retreat.Until = now + 24f;
                    retreat.Move = new Order(Order.OrderType.Move, squad.lastReachedSpawnPoint, target, true);
                    squad.AssignOrder(retreat.Move);
                }
            }
        }

        private static bool SquadUnderPressure(Squad squad)
        {
            int standing = 0;
            int suppressed = 0;
            foreach (var bot in squad.aiMembers)
            {
                if (bot == null || bot.actor == null || bot.actor.dead || Injuries.IsDowned(bot.actor)) { continue; }
                if (bot.IsFollowingScriptedPath() || Lltb.Drilling(bot)) { return false; }
                standing++;
                if (BotSuppressed(bot)) { suppressed++; }
            }
            return suppressed > 0 && suppressed * 2 >= standing;
        }

        private static SpawnPoint NearestFriendly(Squad squad, Vector3 at, int team)
        {
            SpawnPoint best = null;
            float nearest = float.PositiveInfinity;
            foreach (var point in ActorManager.instance.spawnPoints)
            {
                if (point == null || point.owner != team) { continue; }
                float distance = (point.transform.position - at).sqrMagnitude;
                if (distance >= nearest || !squad.CanReachSpawnPoint(point)) { continue; }
                nearest = distance;
                best = point;
            }
            return best;
        }
    }
}
