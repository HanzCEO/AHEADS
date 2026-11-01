using System;
using UnityEngine;

namespace MissionGunner
{
    internal static partial class Lltb
    {
        /// <summary>Polled from <see cref="HudRunner.Update"/>; callouts and chat expiry live here.</summary>
        internal static void Tick()
        {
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

            // The radio belongs to one life. Clear it the moment the player dies so the next
            // deployment starts with an empty chat box instead of the previous squad's last words.
            if (player.dead)
            {
                if (!_playerWasDead)
                {
                    _playerWasDead = true;
                    Lines.Clear();
                    ClearVoice();
                    ResetThreats();
                    ResetVehicles();
                    ReleaseRally();

                    // A new life picks a new spawn transform; the squad must not keep using the
                    // one the previous deployment landed on.
                    _spawnGeneration++;
                }

                _active = false;
                return;
            }

            _playerWasDead = false;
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

                if (FormSquad(player, _playerRole, true, false, false, true))
                {
                    squad = fps.playerSquad;
                }
            }

            _active = squad != null && squad.members.Count > 1;
            UpdateSquadVehicle(squad);

            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai == null || ai.actor == null || ai.actor.dead)
                {
                    continue;
                }

                if (ai.HasSpottedTarget())
                {
                    var target = ai.GetTarget();
                    if (target != null && !target.dead && target.team != player.team)
                    {
                        ObserveContact(ai, target);
                    }
                }
                else if (ai.IsTakingFire())
                {
                    ObserveFire(ai, ai.takingFireDirection);
                }
            }

            ReportThreats();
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
            string where = target != null && !string.IsNullOrEmpty(target.shortName) ? target.shortName : null;
            string message;

            switch (order.type)
            {
                case Order.OrderType.Attack:
                    message = where != null ? "Move out! We're taking " + where : "Move out! We're going in";
                    break;
                case Order.OrderType.Defend:
                    message = where != null ? "Dig in, we're holding " + where : "Dig in, we hold here";
                    break;
                case Order.OrderType.Roam:
                    message = "We're roaming. Eyes open";
                    break;
                case Order.OrderType.Repair:
                    message = "Moving to patch up our vehicles";
                    break;
                case Order.OrderType.Move:
                    message = where != null ? "On me, moving to " + where : "On me, we're moving";
                    break;
                case Order.OrderType.PatrolBase:
                    message = where != null ? "Patrolling around " + where : "Patrolling the area";
                    break;
                case Order.OrderType.PatrolWaypoints:
                    message = "Patrolling the route. Stay tight";
                    break;
                default:
                    return;
            }

            // Bearing and range to the objective, in the same words the callouts use.
            if (order.type != Order.OrderType.Roam && order.type != Order.OrderType.PatrolWaypoints &&
                (order.target != null || order.targetSquad != null || order.hasOverrideTargetPosition))
            {
                Vector3 objective = order.ResolveCurrentTargetPosition();
                Vector3 from = leader.actor.Position();
                var flat = objective - from;
                flat.y = 0f;

                if (flat.magnitude >= 30f)
                {
                    message += ", bearing " + (Mathf.RoundToInt(Compass.BearingOf(from, objective)) % 360) +
                               " about " + FormatDistance(flat.magnitude);
                }
            }

            SayAsLeader(leader, message + "!");
        }

        /// <summary>Called from the <c>Squad.ExitVehicle</c> postfix.</summary>
        internal static void OnSquadExitVehicle(Squad squad)
        {
            var leader = SpeakingLeader(squad);
            if (leader == null || _quietExit)
            {
                return;
            }

            _mountVehicle = null;
            _playerWasAboard = false;
            SayAsLeader(leader, "Dismount! Everybody out!");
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
            int bearing = Mathf.RoundToInt(Compass.BearingOf(LocalPlayer.actor.Position(), enemy)) % 360;

            if (pinned == fps.playerSquad)
            {
                var other = helper.Leader();
                if (other == null || other.actor == null)
                {
                    return;
                }

                // Another squad's leader on the radio, in their own team colour.
                PushChat(other.actor, "Squad " + helper.number + " here, flanking your contact from the " +
                                      side + "!", CalmVoice);
                return;
            }

            var leader = SpeakingLeader(helper);
            if (leader != null)
            {
                SayAsLeader(leader, "Squad " + pinned.number + " is pinned, enemy bearing " + bearing +
                                    ". We flank " + side + ", on me!");
            }
        }

        /// <summary>Platoon coordination: another squad's leader on the platoon net.</summary>
        internal static void PlatoonChat(Actor speaker, string message, bool stressed)
        {
            if (On)
            {
                PushChat(speaker, message, stressed);
            }
        }

        /// <summary>Platoon coordination: the player's own call on the net, shown but not voiced.</summary>
        internal static void PlayerChat(string message)
        {
            var player = LocalPlayer.actor;
            if (On && player != null)
            {
                PushChat(!string.IsNullOrEmpty(player.name) ? player.name : "You", HudStyle.TeamColor(player.team), message);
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

        private static void SayAsLeader(AiActorController leader, string message)
        {
            // The vehicle calls can fire again for the same vehicle as stragglers re-enter; one
            // line per command is enough.
            string key = "order:" + message;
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
        private static void PushChat(Actor speaker, string message, bool stressed)
        {
            string name = speaker != null && !string.IsNullOrEmpty(speaker.name) ? speaker.name : "Squadmate";
            int team = speaker != null ? speaker.team : -1;
            PushChat(name, HudStyle.TeamColor(team), message);
            Speak(speaker, message, stressed);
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
