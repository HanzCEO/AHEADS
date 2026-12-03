using System.Collections.Generic;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>Short-lived, squad-local observation sharing for BOTH teams. No forced targets or alerts.</summary>
    internal static class SquadPerception
    {
        private sealed class Sighting
        {
            internal Actor Target;
            internal Vector3 Position;
            internal float Seen;
            internal float BotSeen = -999f;
        }
        private static readonly Dictionary<Squad, Sighting> Reports = new Dictionary<Squad, Sighting>();
        private static readonly List<Squad> Stale = new List<Squad>();
        private static float _nextTick;

        internal static void Reset() { Reports.Clear(); _nextTick = 0f; }

        internal static void Observe(Squad squad, Actor target, bool fromBot = false)
        {
            if (squad == null || target == null || target.dead || target.team == squad.team) { return; }
            Sighting report;
            if (!Reports.TryGetValue(squad, out report))
            {
                report = new Sighting();
                Reports[squad] = report;
            }
            if (report.Target != target) { report.BotSeen = -999f; }
            report.Target = target;
            report.Position = target.CenterPosition();
            report.Seen = Time.time;
            if (fromBot) { report.BotSeen = Time.time; }
        }

        internal static bool HasFresh(Squad squad, Actor target)
        {
            Sighting report;
            return squad != null && Reports.TryGetValue(squad, out report) && report.Target == target &&
                   Time.time - report.BotSeen <= 1f;
        }

        /// <summary>
        /// The squad's freshest sighting, for the visor's contact ping: the enemy a squadmate has
        /// just seen, where he saw it, and when. Null when no bot sighting is fresh enough to
        /// point at - a stale position behind a wall is not a contact, it is a memory, and the
        /// visor does not draw memories.
        /// </summary>
        internal static bool FreshestSighting(Squad squad, out Actor target, out Vector3 position,
                                               out float seen)
        {
            target = null;
            position = Vector3.zero;
            seen = -999f;
            Sighting report;
            if (squad == null || !Reports.TryGetValue(squad, out report) || report.Target == null ||
                report.Target.dead)
            {
                return false;
            }

            // Fresh enough to act on: a bot had eyes on the target within the last second and a
            // half. The position is the fixed snapshot taken at the sighting, never the hidden
            // actor's live position.
            if (Time.time - report.BotSeen > 1.5f)
            {
                return false;
            }

            target = report.Target;
            position = report.Position;
            seen = report.BotSeen;
            return true;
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
            if ((!Tactics.On && !Visor.Available) || ActorManager.instance == null || Time.time < _nextTick) { return; }
            _nextTick = Time.time + 0.25f;
            for (int team = 0; team < 2; team++)
            {
                var squads = ActorManager.GetSquadsOnTeam(team);
                if (squads == null) { continue; }
                for (int s = 0; s < squads.Count; s++)
                {
                    var squad = squads[s];
                    if (squad == null || squad.disbanded || squad.aiMembers == null) { continue; }
                    for (int i = 0; i < squad.aiMembers.Count; i++)
                    {
                        var ai = squad.aiMembers[i];
                        var target = ai != null ? ai.GetTarget() : null;
                        if (Sees(ai, target)) { Observe(squad, target, true); break; }
                    }

                    Sighting report;
                    if (!Reports.TryGetValue(squad, out report) || Time.time - report.Seen > 1f || report.Target == null) { continue; }
                    for (int i = 0; i < squad.aiMembers.Count; i++)
                    {
                        var ai = squad.aiMembers[i];
                        if (ai == null || ai.actor == null || ai.actor.dead || ai.HasSpottedTarget() ||
                            ai.slowTargetDetection || ai.IsTakingFire() || ai.actor.IsSeated() ||
                            ai.IsFollowingScriptedPath() || !squad.MayEngageTarget(report.Target) ||
                            (ai.actor.Position() - report.Position).sqrMagnitude > 350f * 350f) { continue; }
                        // Look at the report's fixed position, not the hidden actor's live position.
                        // Native FOV/fog/detection/skill-based acquisition still decides if it can shoot.
                        ai.LookAt(report.Position);
                    }
                }
            }
            Stale.Clear();
            foreach (var pair in Reports)
            {
                if (pair.Key.disbanded || pair.Value.Target == null || pair.Value.Target.dead ||
                    Time.time - pair.Value.Seen > 2f) { Stale.Add(pair.Key); }
            }
            for (int i = 0; i < Stale.Count; i++) { Reports.Remove(Stale[i]); }
        }
    }
}
