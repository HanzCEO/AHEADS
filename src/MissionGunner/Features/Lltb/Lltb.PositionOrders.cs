using System.Collections.Generic;
using Pathfinding;
using UnityEngine;

namespace MissionGunner
{
    internal static partial class Lltb
    {
        private const float PostSnapDistance = 2.5f;
        private const float PositionSnapDistance = 6f;
        private const float PositionArrival = 2f;
        private const float PositionCoverReach = 5f;
        private const float PositionRetryGap = 2f;
        private const float PositionStallTime = 8f;
        private const int MaxPositionAttempts = 3;

        private static Vector3 _positionObjective;
        private static string _positionLabel;

        internal static bool CanOrderPosition()
        {
            if (!On || !CommandsEnabled.Value || GameManager.instance == null || GameManager.IsPaused() ||
                GameManager.gameplayIsFrozen || PlayerView.Spectating()) { return false; }

            var squad = PlayerSquad();
            var player = LocalPlayer.actor;
            return player != null && !player.dead && !player.IsSeated() && squad != null &&
                !squad.disbanded && squad.HasPlayerLeader() && !squad.HasSquadVehicle() &&
                squad.aiMembers.Exists(CanAdjustHold);
        }

        internal static bool AssignMapPosition(Vector3 point)
        {
            return (SquadMap.CommanderMapOpen || FieldMap.Open) && AssignPosition(point, null, false);
        }

        internal static bool AssignDefense(SpawnPoint objective)
        {
            return objective != null && AssignPosition(objective.transform.position, objective, false);
        }

        internal static bool SnapPositionOrder(ref Vector3 point)
        {
            Vector3 requested = point;
            return Tactics.SnapToNavmesh(ref point) && (point - requested).sqrMagnitude <=
                PositionSnapDistance * PositionSnapDistance;
        }

        private static bool AssignPosition(Vector3 point, SpawnPoint objective, bool stayHere)
        {
            if (!CanOrderPosition() || (!stayHere && !SnapPositionOrder(ref point))) { return false; }

            var squad = PlayerSquad();
            var members = squad.aiMembers.FindAll(CanAdjustHold);
            var posts = new List<Vector3>(members.Count);
            Vector3 front = Forward();
            float radius = members.Count == 1 ? 0f : Mathf.Clamp(members.Count, 3f, 8f);
            for (int i = 0; i < members.Count; i++)
            {
                if (stayHere)
                {
                    posts.Add(members[i].actor.Position());
                    continue;
                }

                Vector3 post = point + Quaternion.AngleAxis(360f * i / members.Count, Vector3.up) * front * radius;
                Vector3 snapped = post;
                if (!Tactics.SnapToNavmesh(ref snapped) || (snapped - post).sqrMagnitude > PostSnapDistance * PostSnapDistance)
                {
                    snapped = point;
                }
                posts.Add(snapped);
            }

            ReleaseRally();
            if (_drill != Drill.None) { EndDrill(DrillLine.None); }
            if (StrategyUi.instance != null) { StrategyUi.HideSquadOrderMarker(); }
            _drill = Drill.Position;
            _drillSquad = squad;
            _drillSerial++;
            _drillUntil = float.PositiveInfinity;
            _positionObjective = point;
            _positionLabel = objective != null ? "DEFEND " + (PlaceNames.Of(objective) ?? "OBJECTIVE") : "HOLD POSITION";

            for (int i = 0; i < members.Count; i++)
            {
                var ai = members[i];
                ai.isCompletingPlayerMoveOrder = false;
                Vector3 direction = stayHere ? front : (posts[i] - point).ToGround();
                if (direction.sqrMagnitude < 0.01f) { direction = front; }
                if ((ai.actor.Position() - posts[i]).sqrMagnitude <= PositionArrival * PositionArrival)
                {
                    HoldAtCover(ai, direction, _drillUntil, PositionCoverReach);
                    continue;
                }

                Bound(ai, posts[i], _drillUntil);
                var command = CommandFor(ai);
                command.Lane = direction;
                command.NextMoveCheck = Time.time + PositionRetryGap;
                command.MoveAttempts = 1;
                command.LastProgress = Time.time;
                command.ProgressPosition = ai.actor.Position();
            }
            UpdatePositionStatus();
            string destination = objective != null ? PlaceNames.Of(objective) ?? "the marked objective" : WhereWords(point);
            PlayerChat(stayHere ? "Squad, hold here!" : objective != null ? "Squad, defend " + destination + "!" :
                "Squad, move to " + destination + " and hold!", true);
            return true;
        }

        private static void TickPositionOrders()
        {
            float now = Time.time;
            for (int i = Commands.Count - 1; i >= 0; i--)
            {
                var command = Commands[i];
                var ai = command.Ai;
                if (ai.IsEnteringVehicle() || ai.IsFollowingScriptedPath())
                {
                    Release(ai);
                    Commands.RemoveAt(i);
                    continue;
                }
                if (!command.Moving || now < command.NextMoveCheck || !CanAdjustHold(ai)) { continue; }
                command.NextMoveCheck = now + PositionRetryGap;
                Vector3 position = ai.actor.Position();
                if ((position - command.Point).sqrMagnitude <= PositionArrival * PositionArrival)
                {
                    HoldAtCover(ai, command.Lane, command.Until, PositionCoverReach);
                    continue;
                }
                if ((position - command.ProgressPosition).sqrMagnitude >= 1f)
                {
                    command.ProgressPosition = position;
                    command.LastProgress = now;
                }

                var seeker = ai.GetComponent<Seeker>();
                if (now - command.LastProgress < PositionStallTime &&
                    (ai.HasPath() || (seeker != null && !seeker.IsDone()))) { continue; }

                if (command.MoveAttempts >= MaxPositionAttempts)
                {
                    command.FellShort = true;
                    HoldAtCover(ai, command.Lane, command.Until, PositionCoverReach);
                    continue;
                }

                Bound(ai, command.Point, command.Until);
                command.MoveAttempts++;
                command.LastProgress = now;
            }

            if (Commands.Count == 0) { EndDrill(DrillLine.None); }
            else { UpdatePositionStatus(); }
        }

        private static void UpdatePositionStatus()
        {
            int moving = 0;
            int shortOfPost = 0;
            foreach (var command in Commands)
            {
                if (command.Moving) { moving++; }
                if (command.FellShort) { shortOfPost++; }
            }
            _drillStatus = moving > 0 ? "DEPLOYING " + moving + "/" + Commands.Count :
                shortOfPost == Commands.Count ? "HOLDING SHORT" : "HOLDING";
            if (shortOfPost > 0 && shortOfPost < Commands.Count)
            {
                _drillStatus += " · " + shortOfPost + " SHORT";
            }
        }

        internal static bool TryGetPositionOrder(Squad squad, out Vector3 point, out string label)
        {
            point = _positionObjective;
            label = _positionLabel;
            return On && CommandsEnabled.Value && squad != null && _drill == Drill.Position && _drillSquad == squad;
        }
    }
}
