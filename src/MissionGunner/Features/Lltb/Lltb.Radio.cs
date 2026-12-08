using System;
using UnityEngine;

namespace MissionGunner
{
    internal static partial class Lltb
    {
        // Orders and the answers to them, each in several wordings so the leader does not say the
        // same sentence every time. Placeholders are filled in by PhraseSet.Format.
        private static readonly PhraseSet AttackOrder = new PhraseSet(
            "Move out! We're taking {0}",
            "Let's go, we're on {0}",
            "Push to {0}, on me",
            "We're taking {0}, move out",
            "We're on {0}, move!",
            "Take {0}, on me!",
            "Go, {0}, move out!",
            "Pushing to {0} now",
            "Let's take {0}!",
            "On me, we're going to {0}!");

        private static readonly PhraseSet AttackNoTarget = new PhraseSet(
            "Move out! We're going in",
            "Let's go, we're pushing in",
            "On me, we're taking it to them",
            "Move out, we're going in!",
            "Pushing in, on me!",
            "Let's go, take it to them!",
            "We're going in, stay tight!",
            "On me, we're in",
            "Everybody up, we're moving!");

        private static readonly PhraseSet DefendOrder = new PhraseSet(
            "Dig in, we're holding {0}",
            "Set up on {0}, this is our line",
            "Take cover, we're holding {0}",
            "We hold {0}, dig in",
            "Hold {0}, set up!",
            "We've got {0}, dig in!",
            "Set up at {0}, we hold!",
            "Take {0}, hold it!",
            "Good ground at {0}, we stay",
            "Dig in on {0}, this is our line");

        private static readonly PhraseSet DefendNoTarget = new PhraseSet(
            "Dig in, we hold here",
            "Set up here, this is our line",
            "We hold this ground, dig in",
            "Dig in here, we hold",
            "Set up, this ground is ours",
            "We're holding here, dig in!",
            "Take cover, this is our line",
            "Nobody moves, we hold here",
            "This is the line, dig in!");

        private static readonly PhraseSet MoveOrder = new PhraseSet(
            "On me, moving to {0}",
            "Follow me, we're going to {0}",
            "We're moving out to {0}",
            "On me, we push to {0}",
            "Move out to {0}!",
            "We're going to {0}, on me",
            "Follow me to {0}!",
            "Heading for {0}!",
            "On me, {0}, move!",
            "Everyone on me, we're off to {0}");

        private static readonly PhraseSet MoveNoTarget = new PhraseSet(
            "On me, we're moving",
            "Follow me, we're moving out",
            "Let's go, on me",
            "On me, moving out!",
            "Let's move, on me",
            "Follow me, let's go",
            "We're moving out, on me",
            "Come on, on me!",
            "On me, we're going");

        private static readonly PhraseSet PatrolBaseOrder = new PhraseSet(
            "Patrolling around {0}",
            "We'll walk a loop around {0}",
            "Patrol pattern around {0}",
            "Eyes open, patrolling {0}",
            "We're on patrol around {0}",
            "Walking the ground at {0}",
            "Loop around {0}, eyes open",
            "We patrol {0}, keep interval");

        private static readonly PhraseSet PatrolBaseNoTarget = new PhraseSet(
            "Patrolling the area",
            "We'll walk a loop here",
            "Patrol pattern, eyes open",
            "We're on patrol here",
            "Walking the ground here",
            "Loop here, eyes open",
            "Patrol pattern, keep interval");

        private static readonly PhraseSet RoamOrder = new PhraseSet(
            "We're roaming. Eyes open",
            "No fixed position, stay sharp",
            "We're on patrol, watch your sectors",
            "Free to roam, keep your eyes up",
            "Roaming, eyes open",
            "No position, we're moving",
            "We're roving, keep your heads up",
            "Free move, watch your sectors",
            "No ground to hold, stay sharp");

        private static readonly PhraseSet RepairOrder = new PhraseSet(
            "Moving to patch up our vehicles",
            "Let's get the vehicles fixed",
            "Back to the vehicles, they need repairs",
            "We're on vehicle repairs, cover us",
            "To the vehicles, we patch them up",
            "We're fixing the vehicles, cover us",
            "Vehicle repairs, on me",
            "Back to the vehicles, they're hurt",
            "The vehicles need work, on me");

        private static readonly PhraseSet PatrolRouteOrder = new PhraseSet(
            "Patrolling the route. Stay tight",
            "On the route, keep interval",
            "Walking the patrol route, stay sharp",
            "Patrol route, watch the flanks",
            "On the route, stay tight",
            "We're on the patrol route",
            "Patrol route, keep your spacing",
            "Along the route, eyes open",
            "The route, keep it tight");

        // Two callsigns in every line, speaker first and the squad being helped second. "We're
        // flanking your left" on its own does not say who is talking or who "your" is, and on a net
        // with four squads on it that is a call nobody can act on.
        private static readonly PhraseSet FlankIncoming = new PhraseSet(
            "{0}, {1}: we're flanking your {2}!",
            "{0} to {1}: we're flanking your {2}!",
            "{0}, {1}, we're flanking your {2}, coming in!",
            "{1}, {0}: we're flanking your {2}!",
            "{0}, {1}: coming round your {2}!",
            "{0} to {1}: we're on your {2}, coming in!",
            "{0}, {1}, we're hitting them from your {2}!",
            "{1}, {0}: we're coming in on your {2}!",
            "{0}, {1}: we've got the {2}, coming in!");

        private static readonly PhraseSet FlankAway = new PhraseSet(
            "{0}, {1}: we're flanking your {2}, on me!",
            "{0} to {1}: we're flanking your {2}, on me!",
            "{1}, {0}: we're flanking your {2}, moving on it!",
            "{0}, {1}, we're flanking your {2}, follow me!",
            "{0}, {1}: taking the {2}, on me!",
            "{0} to {1}: going round your {2}, follow me!",
            "{0}, {1}, up the {2}, on me!",
            "{1}, {0}: we're on their {2}, moving!",
            "{0}, {1}: round the {2} now, on me!");

        /// <summary>Polled from <see cref="HudRunner.Update"/>; callouts and chat expiry live here.</summary>
        internal static void Tick()
        {
            // Before anything else, and before the "is the mutator on" check: a bot left holding the
            // movement override is frozen, and it must be released whether or not the feature is
            // still running this frame.
            EnforceRally();

            // The drills poll their keys on every frame, so a tap cannot fall between two of the
            // 0.2 s passes below.
            TickCommands();

            if (!On || GameManager.instance == null || Time.time < _nextTick)
            {
                return;
            }

            _nextTick = Time.time + 0.2f;
            ExpireChat();

            var player = LocalPlayer.actor;
            if (player == null)
            {
                _active = false;
                return;
            }

            // A dead player still hears the radio, for as long as they are dead. The squad is still
            // out there and the net is still live: the fire team keeps calling contacts and casualties
            // over it, deafened or not - NerveSystem takes the world down, never the radio. Only a new
            // deployment clears the net.
            if (player.dead)
            {
                if (!_playerWasDead)
                {
                    _playerWasDead = true;
                    ResetThreats();
                    ResetVehicles();
                    Status.Clear();
                    ReleaseRally();

                    // Command is a property of this life: the squad the player took over is not the
                    // squad they deploy with next, and the next team has its own leader's kit.
                    _playerInCommand = false;

                    // A new life picks a new spawn transform; the squad must not keep using the
                    // one the previous deployment landed on.
                    _spawnGeneration++;
                }

                // The fire team of the life that just ended: the game drops the player from it on
                // death and hands them a fresh squad only at the next spawn, so until then this is
                // still the squad that is out there fighting.
                var oldTeam = LocalPlayer.controller != null ? LocalPlayer.controller.playerSquad : null;
                if (oldTeam != null && oldTeam.aiMembers != null && oldTeam.aiMembers.Count > 0)
                {
                    ObserveSquad(oldTeam, player);
                    ReportThreats();
                    TickStatus();
                }

                return;
            }

            if (_playerWasDead)
            {
                // Back in the world: the previous life's traffic belongs to the previous life.
                _playerWasDead = false;
                Lines.Clear();
                ClearVoice();
            }

            DropDeadSquadmates();

            var fps = LocalPlayer.controller;
            if (fps == null)
            {
                _active = false;
                return;
            }

            var squad = fps.playerSquad;
            if (squad == null)
            {
                ResetStatus();
                _active = false;
                return;
            }

            // Pick up reserved squadmates that spawned with the player but did not make it into the
            // squad on the first try. Dead squadmates are already off the roster, so a squad that
            // loses people stays short for the rest of this life.
            if (Time.time >= _nextFormAttempt && !SquadIsFull())
            {
                _nextFormAttempt = Time.time + 2f;

                _playerRole = DetectRole(player);

                bool forming = !_announced;
                if (FormSquad(player, _playerRole, true, false, false, !forming, forming))
                {
                    squad = fps.playerSquad;
                }
            }

            _active = squad != null && squad.members.Count > 1;
            UpdateSquadVehicle(squad);

            ObserveSquad(squad, player);
            ReportThreats();
            TickStatus();
        }

        /// <summary>What each living squadmate can see or is being shot by goes on the squad's picture.</summary>
        private static void ObserveSquad(Squad squad, Actor player)
        {
            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai == null || ai.actor == null || ai.actor.dead)
                {
                    continue;
                }

                bool locatedContact = false;
                if (ai.HasSpottedTarget())
                {
                    var target = ai.GetTarget();
                    if (target != null && !target.dead && target.team != player.team &&
                        CalloutContext.Relevant(ai, target) && SquadPerception.Sees(ai, target))
                    {
                        // A teammate who is looking at the report's position but has not acquired the
                        // target yet is why ObserveContact is still called: its own sight test
                        // (CanSee) is what decides whether this man is placed or only a direction.
                        ObserveContact(ai, target);
                        locatedContact = true;
                        SquadPerception.ObserveSquad(squad, target);
                    }
                }
                // An irrelevant sighting must not hide real incoming fire, but an identified air
                // attack should not also queue a second, generic "taking fire" report.
                if (!locatedContact && ai.IsTakingFire())
                {
                    ObserveFire(ai, ai.takingFireDirection);
                }
            }
        }

        /// <summary>Called from the <c>Actor.Damage</c> postfix, so a hit from a known shooter puts
        /// them on the squad's picture even when the AI has not turned to face them yet.</summary>
        internal static void OnActorDamaged(Actor actor, DamageInfo info)
        {
            if (!On || actor == null || !actor.aiControlled)
            {
                return;
            }

            var ai = actor.controller as AiActorController;
            if (ai == null || info.sourceActor == null || info.sourceActor.team == actor.team)
            {
                return;
            }

            var fps = LocalPlayer.controller;
            if (fps == null)
            {
                return;
            }

            var squad = fps.playerSquad;
            if (squad == null || !squad.aiMembers.Contains(ai))
            {
                return;
            }

            ObserveContact(ai, info.sourceActor);
        }

        private static string GroupKey(Actor target)
        {
            if (target == null)
            {
                return "none";
            }

            if (target.IsSeated() && target.seat != null && target.seat.vehicle != null)
            {
                return "vehicle:" + target.seat.vehicle.GetInstanceID();
            }

            var ai = target.controller as AiActorController;
            if (ai != null && ai.squad != null)
            {
                return "squad:" + ai.squad.number;
            }

            return "actor:" + target.actorIndex;
        }

        private static string DescribeTarget(Actor target)
        {
            if (target.IsSeated() && target.seat != null && target.seat.vehicle != null)
            {
                return "Enemy " + target.seat.vehicle.name;
            }

            var ai = target.controller as AiActorController;
            if (ai != null && ai.squad != null)
            {
                int count = 0;
                for (int i = 0; i < ai.squad.members.Count; i++)
                {
                    var member = ai.squad.members[i];
                    if (member != null && member.actor != null && !member.actor.dead)
                    {
                        count++;
                    }
                }

                if (count > 1)
                {
                    return "Enemy squad of " + count;
                }
            }

            return "Enemy infantry";
        }

        private static string FormatDistance(float metres)
        {
            if (metres < 10f)
            {
                return Mathf.RoundToInt(metres) + " meters";
            }

            return (Mathf.RoundToInt(metres / 10f) * 10) + " meters";
        }

        private static string SpeakerTag(AiActorController speaker)
        {
            SquadRole role;
            if (speaker.actor == null || !Roles.TryGetValue(speaker.actor.actorIndex, out role))
            {
                role = DetectRole(speaker.actor);
            }

            string name = speaker.actor != null && !string.IsNullOrEmpty(speaker.actor.name)
                ? speaker.actor.name
                : "Squadmate";

            return name + " (" + RoleName(role) + ")";
        }

        private static string RoleName(SquadRole role)
        {
            switch (role)
            {
                case SquadRole.TeamLeader:
                    return "Team Leader";
                case SquadRole.Grenadier:
                    return "Grenadier";
                case SquadRole.AutomaticRifleman:
                    return "Automatic Rifleman";
                case SquadRole.Assault:
                    return "Assault";
                default:
                    return "Rifleman";
            }
        }

        private static string LeaderName(Squad squad)
        {
            if (squad == null || squad.Leader() == null || squad.Leader().actor == null)
            {
                return "?";
            }

            return squad.Leader().actor == LocalPlayer.actor ? "you" : squad.Leader().actor.name;
        }

        /// <summary>
        /// The AI leader of the player's squad, or null when the player leads, there is no squad,
        /// or the given squad is not the player's.
        /// </summary>
        private static AiActorController SpeakingLeader(Squad squad)
        {
            var fps = LocalPlayer.controller;
            if (!On || squad == null || fps == null || squad != fps.playerSquad)
            {
                return null;
            }

            if (LocalPlayer.actor == null || LocalPlayer.actor.dead)
            {
                return null;
            }

            var leader = squad.Leader() as AiActorController;
            return leader != null && leader.actor != null && !leader.actor.dead ? leader : null;
        }

        /// <summary>
        /// Called from the <c>Squad.AssignOrder</c> postfix. When an AI leads the player's squad it
        /// says the new order out loud, the way it would on the radio. Re-assigning the order the
        /// squad already has is not a new command and stays quiet.
        /// </summary>
        internal static void OnSquadOrder(Squad squad, Order order)
        {
            var leader = SpeakingLeader(squad);
            if (leader == null || order == null)
            {
                return;
            }

            string key = order.uniqueID + ":" + order.type;
            if (key == _lastOrderKey)
            {
                return;
            }

            // The game re-plans squad orders often; a leader who announced each one would never stop
            // talking. A new order is only said once the last one has had time to be carried out.
            // The squad still follows every order; only the announcement is skipped.
            _lastOrderKey = key;
            if (Time.time - _lastOrderSpoken < OrderGap)
            {
                return;
            }

            _lastOrderSpoken = Time.time;

            var target = order.target != null ? order.target : order.source;
            string where = target != null && !string.IsNullOrEmpty(target.shortName) ? PlaceNames.Of(target) : null;
            string message;

            switch (order.type)
            {
                case Order.OrderType.Attack:
                    message = where != null ? AttackOrder.Format(where) : AttackNoTarget.Pick();
                    break;
                case Order.OrderType.Defend:
                    message = where != null ? DefendOrder.Format(where) : DefendNoTarget.Pick();
                    break;
                case Order.OrderType.Roam:
                    message = RoamOrder.Pick();
                    break;
                case Order.OrderType.Repair:
                    message = RepairOrder.Pick();
                    break;
                case Order.OrderType.Move:
                    message = where != null ? MoveOrder.Format(where) : MoveNoTarget.Pick();
                    break;
                case Order.OrderType.PatrolBase:
                    message = where != null ? PatrolBaseOrder.Format(where) : PatrolBaseNoTarget.Pick();
                    break;
                case Order.OrderType.PatrolWaypoints:
                    message = PatrolRouteOrder.Pick();
                    break;
                default:
                    return;
            }

            // The current objective defines squad front, so announce its actual compass bearing.
            if (order.type != Order.OrderType.Roam && order.type != Order.OrderType.PatrolWaypoints &&
                (order.target != null || order.targetSquad != null || order.hasOverrideTargetPosition))
            {
                Vector3 objective = order.ResolveCurrentTargetPosition();
                Vector3 from = SquadCalloutOrigin(squad, leader.actor.Position());
                float distance = Flat(objective - from).magnitude;

                if (distance >= 30f)
                {
                    message += ", " + BearingWords(Compass.BearingOf(from, objective)) +
                               ", about " + FormatDistance(distance);
                }
            }

            SayAsLeader(leader, "order:" + key, message + "!");
        }

        private static Vector3 SquadCalloutOrigin(Squad squad, Vector3 fallback)
        {
            if (squad == null || squad.members == null) { return fallback; }

            Vector3 sum = Vector3.zero;
            int living = 0;
            foreach (var member in squad.members)
            {
                var actor = member != null ? member.actor : null;
                if (actor == null || actor.dead) { continue; }
                sum += actor.Position();
                living++;
            }
            return living > 0 ? sum / living : fallback;
        }

        private static string SquadDirectionWords(Squad squad, Vector3 center, float bearing)
        {
            Vector3 objective;
            string label;
            if (SquadObjective.TryGet(squad, out objective, out label) &&
                Flat(objective - center).sqrMagnitude > 0.0001f)
            {
                return PerceptionMath.RelativeDirection(Compass.BearingOf(center, objective), bearing);
            }
            return BearingWords(bearing);
        }

        private static string BearingWords(float bearing)
        {
            return "bearing " + (Mathf.RoundToInt(bearing) % 360).ToString("000");
        }

        /// <summary>Called from the <c>Squad.ExitVehicle</c> postfix.</summary>
        internal static void OnSquadExitVehicle(Squad squad)
        {
            var leader = SpeakingLeader(squad);

            // Harmony runs a postfix even when the prefix skipped the original, and a squad that is
            // still holding a vehicle never got as far as dropping the claim - that is an exit the
            // mod refused, and nobody left the vehicle, so there is nothing to announce.
            if (leader == null || _quietExit || squad.HasSquadVehicle())
            {
                return;
            }

            _mountVehicle = null;
            _playerWasAboard = false;
            SayAsLeader(leader, "exit:" + squad.number, ExitVehicle.Pick());
        }

        /// <summary>
        /// Called by <see cref="Tactics"/> when a squad is sent round the flank of another squad's
        /// contact. Only news for the player's squad is said: who is coming to help it, or, when its
        /// AI leader is the one helping, where it is going.
        /// </summary>
        internal static void OnFlank(Squad helper, Squad pinned, Vector3 enemy, bool fromLeft)
        {
            var fps = LocalPlayer.controller;
            if (!On || fps == null || fps.playerSquad == null || LocalPlayer.actor == null ||
                LocalPlayer.actor.dead)
            {
                return;
            }

            string side = fromLeft ? "left" : "right";
            string helperName = Callsigns.Of(helper);
            string pinnedName = Callsigns.Of(pinned);

            if (pinned == fps.playerSquad)
            {
                var other = helper.Leader();
                if (other == null || other.actor == null)
                {
                    return;
                }

                // Another squad's leader on the radio, in their own team colour.
                PushChat(other.actor, FlankIncoming.Format(helperName, pinnedName, side), CalmVoice, platoon: true);
                return;
            }

            var leader = SpeakingLeader(helper);
            if (leader != null)
            {
                SayAsLeader(leader, "flank:" + pinned.number,
                            FlankAway.Format(helperName, pinnedName, side));
            }
        }

        /// <summary>Platoon coordination: another squad's leader on the platoon net.</summary>
        internal static void PlatoonChat(Actor speaker, string message, bool stressed)
        {
            if (On)
            {
                PushChat(speaker, message, stressed, platoon: true);
            }
        }

        /// <summary>The player's own call. Squad commands use the player's voice.</summary>
        internal static void PlayerChat(string message, bool voiced = false)
        {
            var player = LocalPlayer.actor;
            if (On && player != null)
            {
                PushChat(!string.IsNullOrEmpty(player.name) ? player.name : "You", HudStyle.TeamColor(player.team), message);
                if (voiced) { Speak(player, message, CalmVoice); }
            }
        }

        /// <summary>Platoon coordination: a note from the net itself, such as nobody answering.</summary>
        internal static void NetChat(string message)
        {
            if (On)
            {
                PushChat("Platoon net", Color.gray, message);
            }
        }

        /// <summary>
        /// Says one line as the squad leader. <paramref name="key"/> names the event, not the wording,
        /// so a line with several possible wordings is still only said once.
        /// </summary>
        private static void SayAsLeader(AiActorController leader, string key, string message)
        {
            // The vehicle calls can fire again for the same vehicle as stragglers re-enter; one
            // line per command is enough.
            float last;
            if (LastCallout.TryGetValue(key, out last) && Time.time - last < 10f)
            {
                return;
            }

            LastCallout[key] = Time.time;
            PushChat(leader.actor, message, CalmVoice);

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo("lltb order " + SpeakerTag(leader) + ": " + message);
            }
        }

        /// <summary>
        /// Adds a line spoken by an actor. Like the game's own bot chat, only the name is coloured,
        /// in the speaker's team colour; the role stays in the diagnostics log. The line is also
        /// spoken in the speaker's voice, calm or stressed (<paramref name="stressed"/>).
        /// </summary>
        private static void PushChat(Actor speaker, string message, bool stressed, bool platoon = false,
                                     RadioLocalization.Contact contact = null)
        {
            string name = speaker != null && !string.IsNullOrEmpty(speaker.name) ? speaker.name : "Squadmate";
            int team = speaker != null ? speaker.team : -1;
            PushChat(name, HudStyle.TeamColor(team), message);
            Speak(speaker, message, stressed, platoon, contact);
        }

        private static void PushChat(string speaker, Color speakerColor, string message)
        {
            Lines.Add(new ChatLine
            {
                Speaker = speaker,
                SpeakerColor = speakerColor,
                Message = message,
                Time = Time.time
            });

            while (Lines.Count > MaxChatLines)
            {
                Lines.RemoveAt(0);
            }
        }

        private static void ExpireChat()
        {
            for (int i = Lines.Count - 1; i >= 0; i--)
            {
                if (Time.time - Lines[i].Time > ChatDuration.Value)
                {
                    Lines.RemoveAt(i);
                }
            }
        }
    }
}
