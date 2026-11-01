using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Feature 10: platoon coordination. The friendly squads near the player form a platoon with
    /// the player's own squad, and their leaders talk on the platoon net - the second radio of a
    /// dual-net headset, heard in the Platoon comms ear (<see cref="Mutators.PlatoonCommsField"/>).
    ///
    ///   * Contact. A platoon squad that comes into contact after a quiet spell reports it, placed
    ///     against the nearest objective ("contact, east of Harbor") the way a platoon uses known
    ///     reference points, or by bearing and range from the reporting squad when none is near.
    ///   * Support. When <see cref="Tactics"/> sends one squad round the flank of another's contact,
    ///     the pinned squad asks for help and the helper answers. The player can ask too: the
    ///     <see cref="SupportKey"/> marks the spot under the crosshair, and the nearest free platoon
    ///     squad answers and moves to flank it, or says it cannot.
    ///   * Objectives. A platoon squad near an objective says when the team takes it or loses it.
    ///   * Movement. A platoon squad given a new attack or defend order says where it is going.
    ///
    /// One leader talks at a time on the net, with <see cref="NetGap"/> between transmissions; a
    /// line that waits longer than <see cref="NetStale"/> is dropped. Lines go through the squad
    /// chat box and voices of feature 7, so this needs Long Live The Brotherhood.
    /// </summary>
    internal static class Platoon
    {
        internal static ConfigEntry<bool> Enabled;

        /// <summary>Enabled, and the "AHEADS: Platoon Coordination" mutator is ticked for this match.</summary>
        internal static bool On
        {
            get { return Enabled.Value && Mutators.Active(Mutators.Feature.Platoon); }
        }

        internal static ConfigEntry<float> Range;
        internal static ConfigEntry<KeyboardShortcut> SupportKey;
        internal static ConfigEntry<bool> Diagnostic;

        private const float NetGap = 3f;
        private const float NetStale = 8f;
        private const float ContactQuiet = 20f;     // no contact this long makes the next one news
        private const float ContactCooldown = 45f;  // per squad
        private const float OrderCooldown = 60f;    // per squad
        private const float LandmarkRange = 250f;
        private const float AtLandmark = 40f;
        private const float ObjectiveRange = 150f;  // a squad this close to a point reports it
        private const float SupportCooldown = 10f;
        private const float MarkRange = 1000f;

        private sealed class Transmission
        {
            internal Squad Squad;
            internal string Text;
            internal bool Stressed;
            internal float At;
        }

        private static readonly List<Transmission> Net = new List<Transmission>();
        private static readonly Dictionary<Squad, float> InContact = new Dictionary<Squad, float>();
        private static readonly Dictionary<Squad, float> ContactReported = new Dictionary<Squad, float>();
        private static readonly Dictionary<Squad, float> OrderReported = new Dictionary<Squad, float>();
        private static readonly Dictionary<Squad, string> OrderKey = new Dictionary<Squad, string>();
        private static readonly Dictionary<SpawnPoint, int> Owner = new Dictionary<SpawnPoint, int>();
        private static readonly string[] Directions =
        {
            "north", "northeast", "east", "southeast", "south", "southwest", "west", "northwest"
        };

        private static float _nextTick;
        private static float _netFree;
        private static float _supportReady;

        internal static void Reset()
        {
            Net.Clear();
            InContact.Clear();
            ContactReported.Clear();
            OrderReported.Clear();
            OrderKey.Clear();
            Owner.Clear();
            _nextTick = 0f;
            _netFree = 0f;
            _supportReady = 0f;
        }

        /// <summary>Every frame, from <see cref="HudRunner.Update"/>.</summary>
        internal static void Tick()
        {
            var player = LocalPlayer.actor;
            if (!On || GameManager.instance == null || ActorManager.instance == null || player == null || player.dead)
            {
                Net.Clear();
                return;
            }

            if (SupportKey.Value.IsDown())
            {
                RequestSupport();
            }

            if (Time.time < _nextTick)
            {
                return;
            }

            _nextTick = Time.time + 1f;
            try
            {
                UpdateContacts(player);
                UpdateObjectives(player);
            }
            catch (Exception e)
            {
                MissionGunnerPlugin.Log.LogWarning("platoon: " + e.Message);
            }

            Transmit();
        }

        // ------------------------------------------------------------------ who is in the platoon

        /// <summary>A friendly AI-led squad, not the player's, whose leader is within <see cref="Range"/>.</summary>
        private static bool InPlatoon(Squad squad)
        {
            var player = LocalPlayer.actor;
            var fps = LocalPlayer.controller;
            if (squad == null || squad.disbanded || player == null || fps == null || squad == fps.playerSquad ||
                squad.team != player.team || squad.HasPlayerLeader())
            {
                return false;
            }

            var leader = squad.Leader();
            return leader != null && leader.actor != null && !leader.actor.dead &&
                   Vector3.Distance(leader.actor.Position(), player.Position()) <= Range.Value;
        }

        // ------------------------------------------------------------------ reports

        private static void UpdateContacts(Actor player)
        {
            float now = Time.time;
            var squads = ActorManager.GetSquadsOnTeam(player.team);
            if (squads == null)
            {
                return;
            }

            for (int s = 0; s < squads.Count; s++)
            {
                var squad = squads[s];
                if (!InPlatoon(squad))
                {
                    continue;
                }

                Actor enemy = null;
                for (int i = 0; i < squad.aiMembers.Count && enemy == null; i++)
                {
                    var ai = squad.aiMembers[i];
                    if (ai != null && ai.actor != null && !ai.actor.dead && ai.HasSpottedTarget())
                    {
                        var target = ai.GetTarget();
                        if (target != null && !target.dead && target.team != squad.team)
                        {
                            enemy = target;
                        }
                    }
                }

                if (enemy == null)
                {
                    continue;
                }

                float last, reported;
                bool news = !InContact.TryGetValue(squad, out last) || now - last > ContactQuiet;
                InContact[squad] = now;
                if (!news || (ContactReported.TryGetValue(squad, out reported) && now - reported < ContactCooldown))
                {
                    continue;
                }

                ContactReported[squad] = now;
                string what = enemy.IsSeated() ? "enemy vehicle" : "contact";
                string text = squad.IsTakingFire()
                    ? "Squad " + squad.number + ", taking fire, " + what + " " + Where(enemy.Position(), squad) + "!"
                    : "Squad " + squad.number + ", " + what + " " + Where(enemy.Position(), squad) + "!";
                Queue(squad, text, true, false);
            }
        }

        private static void UpdateObjectives(Actor player)
        {
            var points = ActorManager.instance.spawnPoints;
            if (points == null)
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
                bool known = Owner.TryGetValue(point, out last);
                Owner[point] = point.owner;
                if (!known || last == point.owner || string.IsNullOrEmpty(point.shortName))
                {
                    continue;
                }

                bool taken = point.owner == player.team;
                bool lost = last == player.team;
                if (!taken && !lost)
                {
                    continue;
                }

                var squad = NearestPlatoonSquad(point.transform.position, ObjectiveRange);
                if (squad != null)
                {
                    Queue(squad, taken
                        ? "Squad " + squad.number + ", " + point.shortName + " is secure."
                        : "Squad " + squad.number + ", we've lost " + point.shortName + "!", lost, false);
                }
            }
        }

        /// <summary>Called from the <c>Squad.AssignOrder</c> postfix: a platoon squad says where it is going.</summary>
        internal static void OnSquadOrder(Squad squad, Order order)
        {
            if (!On || order == null || !InPlatoon(squad))
            {
                return;
            }

            var target = order.target;
            if (target == null || string.IsNullOrEmpty(target.shortName) ||
                (order.type != Order.OrderType.Attack && order.type != Order.OrderType.Defend))
            {
                return;
            }

            // The game re-plans orders often; the same objective again is not news.
            string key = order.type + ":" + target.shortName;
            string lastKey;
            float last;
            if ((OrderKey.TryGetValue(squad, out lastKey) && lastKey == key) ||
                (OrderReported.TryGetValue(squad, out last) && Time.time - last < OrderCooldown))
            {
                OrderKey[squad] = key;
                return;
            }

            OrderKey[squad] = key;
            OrderReported[squad] = Time.time;
            Queue(squad, order.type == Order.OrderType.Attack
                ? "Squad " + squad.number + ", moving on " + target.shortName + "."
                : "Squad " + squad.number + ", holding " + target.shortName + ".", false, false);
        }

        /// <summary>
        /// Called by <see cref="Tactics"/> when it sends a squad round the flank of another's contact.
        /// Flanks involving the player's squad are said on the squad net by feature 7 instead.
        /// </summary>
        internal static void OnFlank(Squad helper, Squad pinned, Vector3 enemy, bool fromLeft)
        {
            if (!On || !InPlatoon(helper) || !InPlatoon(pinned))
            {
                return;
            }

            Queue(pinned, "Squad " + pinned.number + ", pinned down, enemy " + Where(enemy, pinned) +
                          ", requesting support!", true, false);
            Queue(helper, "Squad " + helper.number + ", copy, flanking from the " + (fromLeft ? "left" : "right") +
                          ".", false, false);
        }

        // ------------------------------------------------------------------ the player asks for help

        /// <summary>
        /// The support key: the spot under the crosshair is called in, and the nearest free platoon
        /// squad flanks it.
        /// </summary>
        private static void RequestSupport()
        {
            var fps = LocalPlayer.controller;
            var player = LocalPlayer.actor;
            if (fps == null || fps.playerSquad == null || Time.time < _supportReady)
            {
                return;
            }

            var camera = fps.GetActiveCamera();
            RaycastHit hit;
            if (camera == null || !Physics.Raycast(camera.transform.position, camera.transform.forward, out hit, MarkRange,
                    Projectile.HIT_MASK_NO_FIRST_PERSON_MODEL_COLLISION, QueryTriggerInteraction.Ignore))
            {
                return;
            }

            _supportReady = Time.time + SupportCooldown;
            Vector3 mark = hit.point;
            float distance = Vector3.Distance(player.Position(), mark);
            int bearing = Mathf.RoundToInt(Compass.BearingOf(player.Position(), mark)) % 360;
            Lltb.PlayerChat("Platoon, Squad " + fps.playerSquad.number + ", requesting support at bearing " + bearing +
                            ", " + Mathf.RoundToInt(distance / 10f) * 10 + " meters.");

            bool fromLeft;
            var helper = Tactics.SendSupport(fps.playerSquad, mark, Range.Value, out fromLeft, InPlatoon);
            if (helper != null)
            {
                Queue(helper, "Squad " + helper.number + ", copy, moving to support, flanking from the " +
                              (fromLeft ? "left" : "right") + ".", false, true);
            }
            else
            {
                var busy = NearestPlatoonSquad(player.Position(), Range.Value);
                if (busy != null)
                {
                    Queue(busy, "Squad " + busy.number + ", negative, we're committed.", false, true);
                }
                else
                {
                    Lltb.NetChat("No platoon squads in range.");
                }
            }

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo("platoon: support requested at " + mark + ", " +
                                                (helper != null ? "squad " + helper.number + " answers" : "nobody free"));
            }

            Transmit();
        }

        // ------------------------------------------------------------------ the net

        private static void Queue(Squad squad, string text, bool stressed, bool first)
        {
            var transmission = new Transmission { Squad = squad, Text = text, Stressed = stressed, At = Time.time };
            if (first)
            {
                Net.Insert(0, transmission);
            }
            else
            {
                Net.Add(transmission);
            }
        }

        /// <summary>One transmission at a time; stale ones and those of squads gone quiet are dropped.</summary>
        private static void Transmit()
        {
            float now = Time.time;
            while (Net.Count > 0 && now >= _netFree)
            {
                var next = Net[0];
                Net.RemoveAt(0);
                var leader = next.Squad != null && !next.Squad.disbanded ? next.Squad.Leader() : null;
                if (now - next.At > NetStale || leader == null || leader.actor == null || leader.actor.dead)
                {
                    continue;
                }

                Lltb.PlatoonChat(leader.actor, next.Text, next.Stressed);
                _netFree = now + NetGap;
                if (Diagnostic.Value)
                {
                    MissionGunnerPlugin.Log.LogInfo("platoon: " + leader.actor.name + ": " + next.Text);
                }
            }
        }

        // ------------------------------------------------------------------ words

        /// <summary>
        /// "at Harbor", "east of Harbor", or, with no objective near, "bearing 120, 300 meters" from
        /// the reporting squad.
        /// </summary>
        private static string Where(Vector3 position, Squad from)
        {
            SpawnPoint landmark = null;
            float best = LandmarkRange;
            var points = ActorManager.instance.spawnPoints;
            for (int i = 0; points != null && i < points.Length; i++)
            {
                if (points[i] == null || string.IsNullOrEmpty(points[i].shortName))
                {
                    continue;
                }

                float d = Vector3.Distance(points[i].transform.position, position);
                if (d < best)
                {
                    best = d;
                    landmark = points[i];
                }
            }

            if (landmark != null)
            {
                if (best < AtLandmark)
                {
                    return "at " + landmark.shortName;
                }

                float angle = Compass.BearingOf(landmark.transform.position, position);
                return Directions[Mathf.RoundToInt(angle / 45f) % 8] + " of " + landmark.shortName;
            }

            var leader = from.Leader();
            Vector3 origin = leader != null && leader.actor != null ? leader.actor.Position() : position;
            return "bearing " + Mathf.RoundToInt(Compass.BearingOf(origin, position)) % 360 + ", " +
                   Mathf.RoundToInt(Vector3.Distance(origin, position) / 10f) * 10 + " meters";
        }

        private static Squad NearestPlatoonSquad(Vector3 position, float within)
        {
            var player = LocalPlayer.actor;
            var squads = player != null ? ActorManager.GetSquadsOnTeam(player.team) : null;
            Squad best = null;
            float bestDistance = within;
            for (int i = 0; squads != null && i < squads.Count; i++)
            {
                if (!InPlatoon(squads[i]))
                {
                    continue;
                }

                float d = Vector3.Distance(squads[i].Leader().actor.Position(), position);
                if (d < bestDistance)
                {
                    best = squads[i];
                    bestDistance = d;
                }
            }

            return best;
        }
    }
}
