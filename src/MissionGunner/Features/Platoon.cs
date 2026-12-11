using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Feature 10: platoon coordination. The friendly squads near the player form a platoon with
    /// the player's own squad - a platoon of <see cref="Squads"/> squads, never the whole team - and
    /// their leaders talk on the platoon net, the second radio of a dual-net headset, heard in the
    /// right ear. Squads are called by their
    /// phonetic callsign, "Squad Alpha" for squad 1 (<see cref="Callsigns"/>).
    ///
    ///   * Contact. A platoon squad that comes into contact after a quiet spell reports it, placed
    ///     against the nearest objective ("contact, east of Harbor") the way a platoon uses known
    ///     reference points, or by bearing and range from the reporting squad when none is near.
    ///   * Support. When <see cref="Tactics"/> sends one squad round the flank of another's contact,
    ///     the pinned squad asks for help and the helper answers. The player can ask too: the
    ///     the support shortcut marks the spot under the crosshair, and the nearest free platoon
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

        /// <summary>Enabled, and the "Platoon Coordination" box on "AHEADS: The Brotherhood" is ticked.</summary>
        internal static bool On
        {
            get { return Enabled.Value && Mutators.Active(Mutators.Feature.Platoon); }
        }

        internal static Mutators.Setting<float> Range;
        internal static Mutators.Setting<int> Squads;
        internal static Mutators.Setting<bool> Diagnostic;

        private const float NetGap = 4f;
        private const float NetStale = 6f;
        private const int MaxPending = 3;
        internal const int MinSquads = 2;           // a platoon is the player's squad and at least one other
        internal const int MaxSquads = 4;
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
        // Placeholder {0} is the squad's callsign ("Squad Alpha"), {1} where it is, {2} a bearing.
        // {1} is already a phrase of its own - "at Hilltop", "northeast of Hilltop", "bearing 270,
        // 100 meters" - so no wording puts a preposition in front of it.
        private static readonly PhraseSet ContactLine = new PhraseSet(
            "{0}, contact, {1}!",
            "{0}, we have contact {1}!",
            "{0}, enemy {1}, engaging!",
            "{0}, targets {1}!",
            "{0} in contact {1}!",
            "{0}, contact {1}, engaging!",
            "{0}, we're in contact {1}!",
            "{0}, enemy sighted {1}!",
            "{0}, we've got them {1}!",
            "{0}, contact, {1}, we're on them!",
            "{0}, tangos {1}, engaging!",
            "{0}, multiple contacts {1}!",
            "{0}, we're engaged {1}!",
            "{0}, enemy movement {1}!");

        private static readonly PhraseSet FireContactLine = new PhraseSet(
            "{0}, taking fire, {1}!",
            "{0}, we're taking fire {1}!",
            "{0}, receiving fire {1}!",
            "{0}, under fire {1}!",
            "{0}, taking fire {1}, engaging!",
            "{0}, we're under fire {1}!",
            "{0}, incoming fire {1}!",
            "{0}, they're shooting at us {1}!",
            "{0}, contact, we're taking fire {1}!",
            "{0}, rounds coming in {1}!",
            "{0}, we're being shot at {1}!",
            "{0}, under fire {1}, engaging!");

        private static readonly PhraseSet VehicleContactLine = new PhraseSet(
            "{0}, enemy vehicle {1}!",
            "{0}, armour {1}!",
            "{0}, vehicle contact {1}!",
            "{0}, we've got armour {1}!",
            "{0}, enemy armour {1}!",
            "{0}, vehicle {1}, engaging!",
            "{0}, armour sighted {1}!",
            "{0}, we've got a vehicle {1}!",
            "{0}, armour {1}, engaging!",
            "{0}, enemy vehicle {1}, engaging!",
            "{0}, vehicle {1}, watch it!",
            "{0}, vehicle moving {1}!");

        private static readonly PhraseSet SecureLine = new PhraseSet(
            "{0}, {1} is secure.",
            "{0}, we've taken {1}.",
            "{0}, {1} is ours.",
            "{0}, {1} secured, consolidating.",
            "{0}, {1} is ours, moving up.",
            "{0}, we hold {1}.",
            "{0}, {1} taken, we're set.",
            "{0}, {1} is secure, consolidating.",
            "{0}, {1} is ours, digging in.",
            "{0}, objective taken, {1} is secure.",
            "{0}, we're on {1}, it's ours.",
            "{0}, {1} secure, we're set.");

        private static readonly PhraseSet LostLine = new PhraseSet(
            "{0}, we've lost {1}!",
            "{0}, {1} is gone, enemy has it!",
            "{0}, falling back from {1}!",
            "{0}, {1} is lost!",
            "{0}, they've taken {1}!",
            "{0}, we're pushed off {1}!",
            "{0}, {1} is enemy ground now!",
            "{0}, we lost {1}!",
            "{0}, we're off {1}, they're on it!",
            "{0}, {1} is theirs, we're back!",
            "{0}, pushed back from {1}!",
            "{0}, {1} gone, falling back!");

        private static readonly PhraseSet AttackMove = new PhraseSet(
            "{0}, moving on {1}.",
            "{0}, pushing to {1}.",
            "{0}, advancing on {1}.",
            "{0}, we're on {1}.",
            "{0}, on the way to {1}.",
            "{0}, moving to take {1}.",
            "{0}, going for {1}.",
            "{0}, advancing to {1}.",
            "{0}, taking {1}.",
            "{0}, pushing up on {1}.",
            "{0}, heading for {1}.",
            "{0}, on the move to {1}.");

        private static readonly PhraseSet DefendMove = new PhraseSet(
            "{0}, holding {1}.",
            "{0}, setting up at {1}.",
            "{0}, digging in at {1}.",
            "{0}, we've got {1}.",
            "{0}, we're on {1}.",
            "{0}, taking position at {1}.",
            "{0}, we hold {1}.",
            "{0}, set at {1}.",
            "{0}, in position at {1}.",
            "{0}, digging in on {1}.",
            "{0}, we're set at {1}.",
            "{0}, holding the ground at {1}.");

        private static readonly PhraseSet PinnedLine = new PhraseSet(
            "{0}, pinned down, enemy {1}, requesting support!",
            "{0}, we're pinned {1}, need support!",
            "{0}, taking fire {1}, request support!",
            "{0}, pinned {1}, can anyone flank?",
            "{0}, we're pinned down {1}!",
            "{0}, need support, pinned {1}!",
            "{0}, we can't move, enemy {1}, support!",
            "{0}, held up {1}, send help!",
            "{0}, pinned {1}, we need a hand!",
            "{0}, under fire {1}, we can't break free!",
            "{0}, stuck {1}, requesting support!",
            "{0}, they've got us pinned {1}, support!");

        private static readonly PhraseSet FlankAnswer = new PhraseSet(
            "{0}, copy, flanking from the {1}.",
            "{0}, wilco, going round the {1}.",
            "{0}, roger, flanking {1}.",
            "{0}, on it, hitting them from the {1}.",
            "{0}, copy, taking the {1}.",
            "{0}, roger, going round your {1}.",
            "{0}, wilco, on your {1}.",
            "{0}, copy, coming round the {1}.",
            "{0}, moving, we'll take the {1}.",
            "{0}, roger, coming in from the {1}.");

        private static readonly PhraseSet SupportCall = new PhraseSet(
            "Platoon, {0}, requesting support at bearing {1}, {2} meters.",
            "Platoon, {0}, need support, bearing {1}, {2} meters.",
            "Platoon, {0}, we need help at bearing {1}, {2} meters.",
            "All platoon elements, {0}, support at bearing {1}, {2} meters.",
            "Platoon, {0}, we're pinned, bearing {1}, {2} meters, need support.",
            "Platoon, {0}, request support, bearing {1}, {2} meters.",
            "Platoon, {0}, any element free? Bearing {1}, {2} meters.",
            "Platoon, {0}, we need a flank at bearing {1}, {2} meters.",
            "{0}, requesting support at bearing {1}, {2} meters.",
            "Platoon, {0}, support needed, bearing {1}, {2} meters.",
            "Platoon, {0}, we can't move, bearing {1}, {2} meters, need support.");

        private static readonly PhraseSet SupportAnswer = new PhraseSet(
            "{0}, copy, moving to support, flanking from the {1}.",
            "{0}, wilco, moving to your support, coming from the {1}.",
            "{0}, roger, on the way, flanking {1}.",
            "{0}, copy that, moving to support from the {1}.",
            "{0}, wilco, on the way, coming from the {1}.",
            "{0}, roger, moving to you, going round the {1}.",
            "{0}, copy, en route, flanking your {1}.",
            "{0}, on the way, we'll take the {1}.",
            "{0}, copy, coming to you from the {1}.",
            "{0}, roger, moving, we'll take your {1}.");

        private static readonly PhraseSet SupportRefused = new PhraseSet(
            "{0}, negative, we're committed.",
            "{0}, negative, we're already tasked.",
            "{0}, can't, we're committed here.",
            "{0}, negative, we're not free.",
            "{0}, negative, we're in it ourselves.",
            "{0}, can't help, we're engaged.",
            "{0}, negative, find another element.",
            "{0}, no, we're holding here.",
            "{0}, negative, we've got our own fight.",
            "{0}, can't, we're pinned ourselves.");

        private static readonly PhraseSet NoSupport = new PhraseSet(
            "No platoon squads in range.",
            "No answer on the platoon net.",
            "Nobody free on the net.",
            "No platoon elements in range.",
            "The net's quiet, nobody answering.",
            "No one left on the net to ask.",
            "No answer, we're on our own.",
            "Nothing on the net, we're alone.");

        private static readonly List<Transmission> Net = new List<Transmission>();

        /// <summary>
        /// The platoon: the player's own squad plus the nearest friendly AI-led squads, up to the
        /// configured size. Membership is sticky (see <see cref="UpdateMembership"/>); a squad that is
        /// not on this list is not on the net at all - it neither talks nor answers, and the rest of
        /// the team's squads never join it.
        /// </summary>
        private static readonly List<Squad> Members = new List<Squad>();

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
            Members.Clear();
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
            if (!On || GameManager.instance == null || ActorManager.instance == null || player == null)
            {
                Net.Clear();
                return;
            }

            // The platoon net stays live while the player is dead - they hear it from where they
            // fell - but a dead man does not call for support.
            if (!player.dead && AheadsInput.Pressed(AheadsInput.Action.PlatoonSupport))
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
                UpdateMembership();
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

        /// <summary>Whether <paramref name="squad"/> is on the platoon net.</summary>
        private static bool InPlatoon(Squad squad)
        {
            return squad != null && !squad.disbanded && Members.Contains(squad);
        }

        /// <summary>
        /// A friendly AI-led squad that could be in the platoon: alive, on the player's team, not the
        /// player's own squad, and close enough.
        /// </summary>
        private static bool CanJoin(Squad squad)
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

        /// <summary>
        /// Rebuilds the platoon. It is a platoon, not the team: the player's own squad and the nearest
        /// few friendly squads, never more than <see cref="MaxSquads"/> and never fewer than
        /// <see cref="MinSquads"/> squads when that many are about.
        ///
        /// Membership is sticky. A squad already in the platoon keeps its place as long as it is still
        /// alive and in range, so squads walking past each other do not swap the net over every
        /// second; a freed slot is filled with the nearest squad that is not in it yet.
        /// </summary>
        private static void UpdateMembership()
        {
            var player = LocalPlayer.actor;
            var fps = LocalPlayer.controller;
            var own = fps != null ? fps.playerSquad : null;

            int size = Mathf.Clamp(Squads.Value, MinSquads, MaxSquads);
            int slots = Mathf.Max(1, size - (own != null ? 1 : 0));

            for (int i = Members.Count - 1; i >= 0; i--)
            {
                if (CanJoin(Members[i]))
                {
                    continue;
                }

                if (Diagnostic.Value)
                {
                    MissionGunnerPlugin.Log.LogInfo("platoon: " + Callsigns.Of(Members[i]) + " is off the net");
                }

                Members.RemoveAt(i);
            }

            while (Members.Count > slots)
            {
                if (Diagnostic.Value)
                {
                    MissionGunnerPlugin.Log.LogInfo("platoon: " + Callsigns.Of(Members[Members.Count - 1]) +
                                                    " is off the net; the platoon is full");
                }

                Members.RemoveAt(Members.Count - 1);
            }

            if (Members.Count >= slots || player == null)
            {
                return;
            }

            var squads = ActorManager.GetSquadsOnTeam(player.team);
            while (Members.Count < slots && squads != null)
            {
                Squad nearest = null;
                float best = float.MaxValue;
                for (int i = 0; i < squads.Count; i++)
                {
                    var squad = squads[i];
                    if (!CanJoin(squad) || Members.Contains(squad))
                    {
                        continue;
                    }

                    float d = Vector3.Distance(squad.Leader().actor.Position(), player.Position());
                    if (d < best)
                    {
                        best = d;
                        nearest = squad;
                    }
                }

                if (nearest == null)
                {
                    break;
                }

                Members.Add(nearest);
                if (Diagnostic.Value)
                {
                    MissionGunnerPlugin.Log.LogInfo("platoon: " + Callsigns.Of(nearest) + " joins the net (" +
                                                    Members.Count + " of " + slots + ")");
                }
            }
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
                        if (CalloutContext.Relevant(ai, target) && SquadPerception.Sees(ai, target))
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
                string callsign = Callsigns.Of(squad);
                var observer = squad.Leader() as AiActorController;
                bool observing = CalloutContext.ObservingOnly(observer, enemy);
                string text = CalloutContext.IsAircraft(enemy)
                    ? callsign + (observer != null && CalloutContext.IsAircraft(observer.actor)
                        ? ", enemy aircraft, " + where + "!"
                        : ", hostile aircraft attacking our area, " + where + ". Taking cover!")
                    : observing
                    ? callsign + ", enemy observed " + where + ". Keeping concealed."
                    : enemy.IsSeated()
                    ? VehicleContactLine.Format(callsign, where)
                    : squad.IsTakingFire()
                        ? FireContactLine.Format(callsign, where)
                        : ContactLine.Format(callsign, where);
                Queue(squad, text, Urgency.Contact, !observing, false);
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
                    string callsign = Callsigns.Of(squad);
                    Queue(squad,
                        taken ? SecureLine.Format(callsign, PlaceNames.Of(point))
                              : LostLine.Format(callsign, PlaceNames.Of(point)),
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
                ? AttackMove.Format(Callsigns.Of(squad), PlaceNames.Of(target))
                : DefendMove.Format(Callsigns.Of(squad), PlaceNames.Of(target)), Urgency.Movement, false, false);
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
            Queue(pinned, PinnedLine.Format(Callsigns.Of(pinned), Where(enemy, pinned)), Urgency.Contact, true, false);
            Queue(helper, FlankAnswer.Format(Callsigns.Of(helper), side), Urgency.Contact, false, false);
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

            var camera = PlayerView.Current();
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
            Lltb.PlayerChat(SupportCall.Format(Callsigns.Of(fps.playerSquad), bearing,
                                               Mathf.RoundToInt(distance / 10f) * 10));

            bool fromLeft;
            var helper = Tactics.SendSupport(fps.playerSquad, mark, Range.Value, out fromLeft, InPlatoon);
            if (helper != null)
            {
                Queue(helper, SupportAnswer.Format(Callsigns.Of(helper), fromLeft ? "left" : "right"),
                      Urgency.Contact, false, true);
            }
            else
            {
                var busy = NearestPlatoonSquad(player.Position(), Range.Value);
                if (busy != null)
                {
                    Queue(busy, SupportRefused.Format(Callsigns.Of(busy)), Urgency.Contact, false, true);
                }
                else
                {
                    Lltb.NetChat(NoSupport.Pick());
                }
            }

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo("platoon: support requested at " + mark + ", " +
                                                (helper != null ? Callsigns.Of(helper) + " answers" : "nobody free"));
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
                    return "at " + PlaceNames.Of(landmark);
                }

                float angle = Compass.BearingOf(landmark.transform.position, position);
                return Directions[Mathf.RoundToInt(angle / 45f) % 8] + " of " + PlaceNames.Of(landmark);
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
