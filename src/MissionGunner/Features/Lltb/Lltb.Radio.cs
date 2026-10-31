using System;
using UnityEngine;

namespace MissionGunner
{
    internal static partial class Lltb
    {
        /// <summary>Polled from <see cref="HudRunner.Update"/>; callouts and chat expiry live here.</summary>
        internal static void Tick()
        {
            if (!Enabled.Value || GameManager.instance == null || Time.time < _nextTick)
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
                        Callout(ai, target);
                    }
                }
                else if (ai.IsTakingFire())
                {
                    Callout(ai, null);
                }
            }
        }

        /// <summary>Called from the <c>Actor.Damage</c> postfix, so a hit from a known shooter is
        /// reported with a real range even when the AI has not turned to face them yet.</summary>
        internal static void OnActorDamaged(Actor actor, DamageInfo info)
        {
            if (!Enabled.Value || actor == null || !actor.aiControlled)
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

            Callout(ai, info.sourceActor);
        }

        private static void Callout(AiActorController speaker, Actor target)
        {
            if (speaker == null || speaker.actor == null)
            {
                return;
            }

            if (target != null && target.dead)
            {
                return;
            }

            string key;
            Vector3 position;
            string what = null;
            float distance = -1f;

            if (target != null)
            {
                key = GroupKey(target);
                position = target.Position();
                what = DescribeTarget(target);
                distance = Vector3.Distance(speaker.actor.Position(), position);
            }
            else
            {
                var direction = speaker.takingFireDirection;
                direction.y = 0f;

                if (direction.sqrMagnitude < 0.0001f)
                {
                    return;
                }

                position = speaker.actor.Position() + direction.normalized * 100f;
                float fireBearing = Compass.BearingOf(speaker.actor.Position(), position);
                key = "fire:" + Mathf.RoundToInt(fireBearing / 30f);
            }

            float now = Time.time;

            float last;
            if (LastCallout.TryGetValue(key, out last))
            {
                if (now - last < CalloutCooldown.Value)
                {
                    return;
                }

                // Still looking at the same group: it has already been reported for this contact.
                if (target != null && SquadStillSees(key))
                {
                    return;
                }
            }

            LastCallout[key] = now;

            float bearing = Compass.BearingOf(speaker.actor.Position(), position);
            int bearingDegrees = Mathf.RoundToInt(bearing) % 360;

            // Spoken like a soldier would say it: "Enemy bearing 280 about 100 meters!"
            string message = target != null
                ? what + " bearing " + bearingDegrees
                : "Taking fire from bearing " + bearingDegrees;

            if (distance >= 0f)
            {
                message += " about " + FormatDistance(distance);
            }

            message += "!";

            PushChat(speaker.actor, message, CalloutSpeed);

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "lltb callout [" + key + "] " + SpeakerTag(speaker) + ": " + message);
            }
        }

        private static bool SquadStillSees(string key)
        {
            var fps = LocalPlayer.controller;
            if (fps == null)
            {
                return false;
            }

            var squad = fps.playerSquad;
            if (squad == null)
            {
                return false;
            }

            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai == null || ai.actor == null || ai.actor.dead || !ai.HasSpottedTarget())
                {
                    continue;
                }

                var target = ai.GetTarget();
                if (target != null && !target.dead && GroupKey(target) == key)
                {
                    return true;
                }
            }

            return false;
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
            if (!Enabled.Value || squad == null || fps == null || squad != fps.playerSquad)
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

            _lastOrderKey = key;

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

        /// <summary>Called from the <c>Squad.EnterVehicle</c> postfix.</summary>
        internal static void OnSquadEnterVehicle(Squad squad, Vehicle vehicle)
        {
            var leader = SpeakingLeader(squad);
            if (leader == null || vehicle == null)
            {
                return;
            }

            SayAsLeader(leader, "Mount up, get in the " + vehicle.name + "!");
        }

        /// <summary>Called from the <c>Squad.ExitVehicle</c> postfix.</summary>
        internal static void OnSquadExitVehicle(Squad squad)
        {
            var leader = SpeakingLeader(squad);
            if (leader == null)
            {
                return;
            }

            SayAsLeader(leader, "Dismount! Everybody out!");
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
            PushChat(leader.actor, message, OrderSpeed);

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo("lltb order " + SpeakerTag(leader) + ": " + message);
            }
        }

        /// <summary>
        /// Adds a line spoken by an actor. Like the game's own bot chat, only the name is coloured,
        /// in the speaker's team colour; the role stays in the diagnostics log. The line is also
        /// spoken in the speaker's voice, at <paramref name="speed"/>.
        /// </summary>
        private static void PushChat(Actor speaker, string message, float speed)
        {
            string name = speaker != null && !string.IsNullOrEmpty(speaker.name) ? speaker.name : "Squadmate";
            int team = speaker != null ? speaker.team : -1;
            PushChat(name, HudStyle.TeamColor(team), message);
            Speak(speaker, message, speed);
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
