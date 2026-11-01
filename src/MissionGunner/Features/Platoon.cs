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
    /// A net that says everything is a net nobody listens to, so the traffic is kept to what the
    /// platoon does not already know:
    ///   * A contact another platoon squad has just called in - within <see cref="SameFight"/> of
    ///     it, and <see cref="FightMemory"/> seconds ago - is the same fight and stays unsaid. Five
    ///     squads in one firefight report it once.
    ///   * Contacts cut in; objectives and moves are chatter. They wait while a contact is queued,
    ///     are dropped when the net is full (<see cref="MaxPending"/>), and each point and each
    ///     squad is only talked about every so often.
    ///   * One leader talks at a time, <see cref="NetGap"/> apart; a line that waits longer than
    ///     <see cref="NetStale"/> is dropped as old news.
    ///
    /// Every line has several wordings (<see cref="PhraseSet"/>), so the net does not say the same
    /// sentence all match. Lines go through the squad chat box and voices of feature 7, so this
    /// needs Long Live The Brotherhood.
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

        private const float NetGap = 4f;
        private const float NetStale = 6f;
        private const int MaxPending = 3;
        private const float ContactQuiet = 20f;      // no contact this long makes the next one news
        private const float ContactCooldown = 45f;   // per squad
        private const float SameFight = 60f;         // another squad's report this close is the same fight
        private const float FightMemory = 25f;       // how long that report keeps the net quiet
        private const float OrderCooldown = 60f;     // per squad
        private const float ObjectiveCooldown = 30f; // per point
        private const float LandmarkRange = 250f;
        private const float AtLandmark = 40f;
        private const float ObjectiveRange = 150f;   // a squad this close to a point reports it
        private const float SupportCooldown = 10f;
        private const float MarkRange = 1000f;

        /// <summary>How much the net wants a line: contacts cut in, objectives and moves wait.</summary>
        private enum Urgency
        {
            Movement,
            Objective,
            Contact
        }

        private sealed class Transmission
        {
            internal Squad Squad;
            internal string Text;
            internal Urgency Urgency;
            internal bool Stressed;
            internal float At;
        }

        /// <summary>A contact a platoon squad has already called in.</summary>
        private sealed class ContactNote
        {
            internal Vector3 Position;
            internal float At;
        }

        // Several ways of saying each report, so a long fight does not repeat one sentence.
        // Placeholders: the squad's number, then where it is.
        private static readonly PhraseSet ContactLine = new PhraseSet(
            "Squad {0}, contact, {1}!",
            "Squad {0}, we have contact {1}!",
            "Squad {0}, enemy {1}, engaging!",
            "Squad {0}, targets {1}!",
            "Squad {0} in contact {1}!");

        private static readonly PhraseSet FireContactLine = new PhraseSet(
            "Squad {0}, taking fire, {1}!",
            "Squad {0}, we're taking fire {1}!",
            "Squad {0}, receiving fire {1}!",
            "Squad {0}, under fire {1}!");

        private static readonly PhraseSet VehicleContactLine = new PhraseSet(
            "Squad {0}, enemy vehicle {1}!",
            "Squad {0}, armour {1}!",
            "Squad {0}, vehicle contact {1}!",
            "Squad {0}, we've got armour {1}!");

        private static readonly PhraseSet SecureLine = new PhraseSet(
            "Squad {0}, {1} is secure.",
            "Squad {0}, we've taken {1}.",
            "Squad {0}, {1} is ours.",
            "Squad {0}, {1} secured, consolidating.");

        private static readonly PhraseSet LostLine = new PhraseSet(
            "Squad {0}, we've lost {1}!",
            "Squad {0}, {1} is gone, enemy has it!",
            "Squad {0}, falling back from {1}!",
            "Squad {0}, {1} is lost!");

        private static readonly PhraseSet AttackMove = new PhraseSet(
            "Squad {0}, moving on {1}.",
            "Squad {0}, pushing to {1}.",
            "Squad {0}, advancing on {1}.",
            "Squad {0}, we're on {1}.");

        private static readonly PhraseSet DefendMove = new PhraseSet(
            "Squad {0}, holding {1}.",
            "Squad {0}, setting up at {1}.",
            "Squad {0}, digging in at {1}.",
            "Squad {0}, we've got {1}.");

        private static readonly PhraseSet PinnedLine = new PhraseSet(
            "Squad {0}, pinned down, enemy {1}, requesting support!",
            "Squad {0}, we're pinned {1}, need support!",
            "Squad {0}, taking fire {1}, request support!",
            "Squad {0}, pinned {1}, can anyone flank?");

        private static readonly PhraseSet FlankAnswer = new PhraseSet(
            "Squad {0}, copy, flanking from the {1}.",
            "Squad {0}, wilco, going round the {1}.",
            "Squad {0}, roger, flanking {1}.",
            "Squad {0}, on it, hitting them from the {1}.");

        private static readonly PhraseSet SupportCall = new PhraseSet(
            "Platoon, Squad {0}, requesting support at bearing {1}, {2} meters.",
            "Platoon, Squad {0}, need support, bearing {1}, {2} meters.",
            "Platoon, Squad {0}, we need help at bearing {1}, {2} meters.",
            "All platoon elements, Squad {0}, support at bearing {1}, {2} meters.");

        private static readonly PhraseSet SupportAnswer = new PhraseSet(
            "Squad {0}, copy, moving to support, flanking from the {1}.",
            "Squad {0}, wilco, moving to your support, coming from the {1}.",
            "Squad {0}, roger, on the way, flanking {1}.",
            "Squad {0}, copy that, moving to support from the {1}.");

        private static readonly PhraseSet SupportRefused = new PhraseSet(
            "Squad {0}, negative, we're committed.",
            "Squad {0}, negative, we're already tasked.",
            "Squad {0}, can't, we're committed here.",
            "Squad {0}, negative, we're not free.");

        private static readonly PhraseSet NoSupport = new PhraseSet(
            "No platoon squads in range.",
            "No answer on the platoon net.",
            "Nobody free on the net.");

        private static readonly List<Transmission> Net = new List<Transmission>();
        private static readonly List<ContactNote> RecentContacts = new List<ContactNote>();
        private static readonly Dictionary<Squad, float> InContact = new Dictionary<Squad, float>();
        private static readonly Dictionary<Squad, float> ContactReported = new Dictionary<Squad, float>();
        private static readonly Dictionary<Squad, float> OrderReported = new Dictionary<Squad, float>();
        private static readonly Dictionary<Squad, string> OrderKey = new Dictionary<Squad, string>();
        private static readonly Dictionary<SpawnPoint, int> Owner = new Dictionary<SpawnPoint, int>();
        private static readonly Dictionary<SpawnPoint, float> OwnerReported = new Dictionary<SpawnPoint, float>();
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
            RecentContacts.Clear();
            InContact.Clear();
            ContactReported.Clear();
            OrderReported.Clear();
            OrderKey.Clear();
            Owner.Clear();
            OwnerReported.Clear();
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

                // Another platoon squad called in this fight a moment ago: the net does not need it
                // twice, and five squads in one firefight must not read as five separate fights.
                if (RecentlyReported(enemy.Position(), now))
                {
                    continue;
                }

                RememberContact(enemy.Position(), now);
                string where = Where(enemy.Position(), squad);
                string text = enemy.IsSeated()
                    ? VehicleContactLine.Format(squad.number, where)
                    : squad.IsTakingFire()
                        ? FireContactLine.Format(squad.number, where)
                        : ContactLine.Format(squad.number, where);
                Queue(squad, text, Urgency.Contact, true, false);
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

                // A point that changes hands twice in a minute is not news twice.
                float reported;
                if (OwnerReported.TryGetValue(point, out reported) && Time.time - reported < ObjectiveCooldown)
                {
                    continue;
                }

                var squad = NearestPlatoonSquad(point.transform.position, ObjectiveRange);
                if (squad != null)
                {
                    OwnerReported[point] = Time.time;
                    Queue(squad,
                        taken ? SecureLine.Format(squad.number, point.shortName)
                              : LostLine.Format(squad.number, point.shortName),
                        Urgency.Objective, lost, false);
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
                ? AttackMove.Format(squad.number, target.shortName)
                : DefendMove.Format(squad.number, target.shortName), Urgency.Movement, false, false);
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

            string side = fromLeft ? "left" : "right";
            Queue(pinned, PinnedLine.Format(pinned.number, Where(enemy, pinned)), Urgency.Contact, true, false);
            Queue(helper, FlankAnswer.Format(helper.number, side), Urgency.Contact, false, false);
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
            Lltb.PlayerChat(SupportCall.Format(fps.playerSquad.number, bearing,
                                               Mathf.RoundToInt(distance / 10f) * 10));

            bool fromLeft;
            var helper = Tactics.SendSupport(fps.playerSquad, mark, Range.Value, out fromLeft, InPlatoon);
            if (helper != null)
            {
                Queue(helper, SupportAnswer.Format(helper.number, fromLeft ? "left" : "right"),
                      Urgency.Contact, false, true);
            }
            else
            {
                var busy = NearestPlatoonSquad(player.Position(), Range.Value);
                if (busy != null)
                {
                    Queue(busy, SupportRefused.Format(busy.number), Urgency.Contact, false, true);
                }
                else
                {
                    Lltb.NetChat(NoSupport.Pick());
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

        /// <summary>
        /// Adds a line to the net. Contacts are the only traffic that cuts in: while one is waiting,
        /// objectives and moves are not queued at all, and they are dropped first when the net is full.
        /// </summary>
        private static void Queue(Squad squad, string text, Urgency urgency, bool stressed, bool first)
        {
            if (urgency != Urgency.Contact)
            {
                if (HasPending(Urgency.Contact))
                {
                    return; // a fight in progress is what the platoon is listening for
                }

                if (Net.Count >= MaxPending)
                {
                    return; // the net is already saying more than anyone can take in
                }
            }
            else if (Net.Count >= MaxPending)
            {
                int drop = LeastUrgent();
                if (drop < 0)
                {
                    return;
                }

                Net.RemoveAt(drop);
            }

            var transmission = new Transmission
            {
                Squad = squad,
                Text = text,
                Urgency = urgency,
                Stressed = stressed,
                At = Time.time
            };

            if (first)
            {
                Net.Insert(0, transmission);
            }
            else
            {
                Net.Add(transmission);
            }
        }

        private static bool HasPending(Urgency urgency)
        {
            for (int i = 0; i < Net.Count; i++)
            {
                if (Net[i].Urgency == urgency)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>The last queued line that is not a contact, or -1 when the net is all contacts.</summary>
        private static int LeastUrgent()
        {
            for (int i = Net.Count - 1; i >= 0; i--)
            {
                if (Net[i].Urgency != Urgency.Contact)
                {
                    return i;
                }
            }

            return -1;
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

        // ------------------------------------------------------------------ what the net already knows

        /// <summary>Whether a platoon squad has called in a contact this close recently.</summary>
        private static bool RecentlyReported(Vector3 position, float now)
        {
            for (int i = RecentContacts.Count - 1; i >= 0; i--)
            {
                if (now - RecentContacts[i].At > FightMemory)
                {
                    RecentContacts.RemoveAt(i);
                    continue;
                }

                if (Vector3.Distance(RecentContacts[i].Position, position) <= SameFight)
                {
                    return true;
                }
            }

            return false;
        }

        private static void RememberContact(Vector3 position, float now)
        {
            RecentContacts.Add(new ContactNote { Position = position, At = now });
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
