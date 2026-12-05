using System.Collections.Generic;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>Shares confirmed sightings within the observer's team while the visor is active.</summary>
    internal static class SquadPerception
    {
        internal const float ContactSeconds = 2.5f;
        internal const float NearbyRangeSquared = 350f * 350f;
        private const float BotCueSeconds = 1f;

        internal sealed class Contact
        {
            internal Actor Target;
            internal Vector3 Position;
            internal float Seen;
            internal float BotSeen = float.NegativeInfinity;

            internal bool FreshFor(int team, float now)
            {
                return Target != null && !Target.dead && Target.team != team && now - Seen < ContactSeconds;
            }
        }

        private static readonly Dictionary<Actor, Contact>[] TeamReports =
        {
            new Dictionary<Actor, Contact>(),
            new Dictionary<Actor, Contact>()
        };
        private static readonly Dictionary<Squad, Contact> SquadReports = new Dictionary<Squad, Contact>();
        private static readonly Dictionary<AiActorController, Contact> LookCues = new Dictionary<AiActorController, Contact>();
        private static readonly List<Actor> StaleContacts = new List<Actor>();
        private static readonly List<Squad> StaleSquads = new List<Squad>();
        private static float _nextTick;

        internal static void Reset()
        {
            foreach (var reports in TeamReports) { reports.Clear(); }
            SquadReports.Clear();
            LookCues.Clear();
            _nextTick = 0f;
        }

        internal static void Forget(Actor target)
        {
            foreach (var reports in TeamReports)
            {
                Contact report;
                if (!reports.TryGetValue(target, out report)) { continue; }
                report.Seen = float.NegativeInfinity;
                reports.Remove(target);
            }
            var ai = target.controller as AiActorController;
            if (ai != null) { LookCues.Remove(ai); }
            StaleSquads.Clear();
            foreach (var pair in SquadReports)
            {
                if (pair.Value.Target == target) { StaleSquads.Add(pair.Key); }
            }
            foreach (var squad in StaleSquads) { SquadReports.Remove(squad); }
        }

        internal static Dictionary<Actor, Contact>.ValueCollection Contacts(int team)
        {
            return TeamReports[team].Values;
        }

        internal static void Observe(Actor observer, Actor target, bool fromBot = false)
        {
            var reports = TeamReports[observer.team];
            Contact report;
            if (!reports.TryGetValue(target, out report))
            {
                report = new Contact { Target = target };
                reports.Add(target, report);
            }
            report.Position = target.CenterPosition();
            report.Seen = Time.time;
            if (fromBot) { report.BotSeen = report.Seen; }
        }

        internal static bool HasFreshBotContact(int team, Actor target)
        {
            Contact report;
            return TeamReports[team].TryGetValue(target, out report) &&
                Time.time - report.BotSeen <= BotCueSeconds;
        }

        // Tactics keeps its own squad-local look cues when the visor is disabled.
        internal static void ObserveSquad(Squad squad, Actor target)
        {
            if (!Tactics.On || Visor.Available || squad == null || target == null ||
                target.dead || target.team == squad.team) { return; }
            Contact report;
            if (!SquadReports.TryGetValue(squad, out report))
            {
                report = new Contact();
                SquadReports.Add(squad, report);
            }
            report.Target = target;
            report.Position = target.CenterPosition();
            report.Seen = Time.time;
        }

        internal static bool Sees(AiActorController ai, Actor target)
        {
            return ai != null && ai.actor != null && !ai.actor.dead && target != null && !target.dead &&
                ai.actor.team != target.team && ai.HasSpottedTarget() && target.CanBeSeen(ai.IsAlert()) &&
                ai.CanSeeActorFOV(target) && ActorManager.ActorsCanSeeEachOther(ai.actor, target) &&
                SightRules.Visible(ai.actor, target, Concealment.EyePosition(ai.actor));
        }

        internal static void Tick()
        {
            var manager = ActorManager.instance;
            if (manager == null || manager.actors == null || Time.time < _nextTick) { return; }
            _nextTick = Time.time + 0.25f;
            if (Visor.Available)
            {
                SquadReports.Clear();
                TickTeamContacts(manager.actors);
                return;
            }

            foreach (var reports in TeamReports) { reports.Clear(); }
            LookCues.Clear();
            if (Tactics.On) { TickSquadContacts(); }
            else { SquadReports.Clear(); }
        }

        private static void TickTeamContacts(List<Actor> actors)
        {
            LookCues.Clear();
            foreach (var actor in actors)
            {
                if (actor == null || actor.dead || actor.team < 0 || actor.team >= TeamReports.Length) { continue; }
                var ai = actor.controller as AiActorController;
                if (ai == null) { continue; }
                var target = ai.GetTarget();
                if (Sees(ai, target)) { Observe(actor, target, true); }
            }

            float now = Time.time;
            for (int team = 0; team < TeamReports.Length; team++)
            {
                var reports = TeamReports[team];
                StaleContacts.Clear();
                foreach (var pair in reports)
                {
                    if (!pair.Value.FreshFor(team, now)) { StaleContacts.Add(pair.Key); }
                }
                foreach (var target in StaleContacts) { reports.Remove(target); }
            }

            foreach (var actor in actors)
            {
                if (actor == null || actor.dead || actor.team < 0 || actor.team >= TeamReports.Length) { continue; }
                var ai = actor.controller as AiActorController;
                if (!CanLook(ai)) { continue; }

                var origin = actor.Position();
                Contact nearest = null;
                float nearestDistance = NearbyRangeSquared;
                foreach (var report in Contacts(actor.team))
                {
                    if (now - report.Seen > BotCueSeconds) { continue; }
                    float distance = (report.Position - origin).sqrMagnitude;
                    if (distance > nearestDistance || (ai.squad != null && !ai.squad.MayEngageTarget(report.Target)))
                    {
                        continue;
                    }
                    nearest = report;
                    nearestDistance = distance;
                }

                if (nearest != null) { LookCues.Add(ai, nearest); }
            }
        }

        internal static bool TryGetLookCue(AiActorController ai, out Vector3 position)
        {
            position = Vector3.zero;
            Contact report;
            if (!LookCues.TryGetValue(ai, out report) || !Visor.Available || !CanLook(ai) ||
                ai.IsDeployingSmoke() || ai.IsRepairing() || ai.RecentlyFired(1f)) { return false; }

            float now = Time.time;
            if (!report.FreshFor(ai.actor.team, now) || now - report.Seen > BotCueSeconds) { return false; }
            position = report.Position;
            return true;
        }

        private static bool CanLook(AiActorController ai)
        {
            return ai != null && ai.actor != null && !ai.actor.dead && !ai.HasSpottedTarget() &&
                !ai.slowTargetDetection && !ai.IsTakingFire() && !ai.actor.IsSeated() &&
                !ai.IsFollowingScriptedPath();
        }

        private static void TickSquadContacts()
        {
            float now = Time.time;
            for (int team = 0; team < TeamReports.Length; team++)
            {
                var squads = ActorManager.GetSquadsOnTeam(team);
                if (squads == null) { continue; }
                foreach (var squad in squads)
                {
                    if (squad == null || squad.disbanded || squad.aiMembers == null) { continue; }
                    foreach (var ai in squad.aiMembers)
                    {
                        var target = ai != null ? ai.GetTarget() : null;
                        if (!Sees(ai, target)) { continue; }
                        ObserveSquad(squad, target);
                        break;
                    }

                    Contact report;
                    if (!SquadReports.TryGetValue(squad, out report) || !report.FreshFor(team, now) ||
                        now - report.Seen > BotCueSeconds) { continue; }
                    foreach (var ai in squad.aiMembers)
                    {
                        if (CanLook(ai) && squad.MayEngageTarget(report.Target) &&
                            (ai.actor.Position() - report.Position).sqrMagnitude <= NearbyRangeSquared)
                        {
                            ai.LookAt(report.Position);
                        }
                    }
                }
            }
            StaleSquads.Clear();
            foreach (var pair in SquadReports)
            {
                if (pair.Key.disbanded || !pair.Value.FreshFor(pair.Key.team, now)) { StaleSquads.Add(pair.Key); }
            }
            foreach (var squad in StaleSquads) { SquadReports.Remove(squad); }
        }
    }
}
