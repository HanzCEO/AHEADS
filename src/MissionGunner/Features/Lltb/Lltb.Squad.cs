using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace MissionGunner
{
    internal static partial class Lltb
    {
        private static Squad _waitingFormationSquad;
        private static float _formationWaitStarted;
        private static float _formationWaitCooldown;

        internal static bool WaitForFormation(AiActorController leader)
        {
            var squad = leader != null ? leader.squad : null;
            var player = LocalPlayer.actor;
            if (!On || squad == null || !IsAiLedPlayerSquad(squad) || squad.Leader() != leader ||
                player == null || player.dead || player.IsSeated() || squad.HasSquadVehicle() ||
                squad.IsTakingFire() || CalloutContext.HasRelevantContact(squad) || _drill != Drill.None ||
                _rallyRoutine != null)
            {
                _waitingFormationSquad = null;
                return false;
            }

            bool straggler = (leader.actor.Position() - player.Position()).sqrMagnitude > 20f * 20f;
            foreach (var member in squad.aiMembers)
            {
                if (member != null && member != leader && member.actor != null && !member.actor.dead &&
                    !member.actor.IsSeated() &&
                    (leader.actor.Position() - member.actor.Position()).sqrMagnitude > 20f * 20f)
                {
                    straggler = true;
                }
            }
            if (!straggler)
            {
                _waitingFormationSquad = null;
                return false;
            }
            if (Time.time < _formationWaitCooldown) { return false; }
            if (_waitingFormationSquad != squad)
            {
                _waitingFormationSquad = squad;
                _formationWaitStarted = Time.time;
            }
            if (Time.time - _formationWaitStarted < 8f) { return true; }
            _waitingFormationSquad = null;
            _formationWaitCooldown = Time.time + 15f;
            return false;
        }
        /// <summary>
        /// Called from the <c>Squad.AddMember</c> prefix. The player's squad may never grow past the
        /// configured fire-team size, including the player.
        /// </summary>
        internal static bool AllowSquadMember(Squad squad, ActorController member)
        {
            if (!On || squad == null || member == null || member.actor == null)
            {
                return true;
            }

            var fps = LocalPlayer.controller;
            if (fps == null || squad != fps.playerSquad)
            {
                return true;
            }

            if (member.actor == LocalPlayer.actor)
            {
                return true;
            }

            int max = SquadSizeValue;
            if (squad.members.Count >= max)
            {
                if (Diagnostic.Value)
                {
                    MissionGunnerPlugin.Log.LogInfo(
                        "lltb: refused " + member.actor.name + " - the fire team is already full");
                }

                // ChangeToSquad has already removed the bot from its old squad before calling
                // AddMember. Leaving its squad pointer aimed at that old squad would make the AI
                // believe it still belongs to a squad that no longer lists it.
                var ai = member as AiActorController;
                if (ai != null)
                {
                    ai.squad = null;
                }

                return false;
            }

            return true;
        }

        private static bool SquadIsFull()
        {
            var fps = LocalPlayer.controller;
            if (fps == null || fps.playerSquad == null)
            {
                return false;
            }

            int need = SquadSizeValue - 1;
            return fps.playerSquad.aiMembers.Count >= need;
        }

        /// <summary>
        /// Builds or tops up the fire team.
        /// </summary>
        /// <param name="rally">Hold the fresh team in a ring around its leader for a moment.</param>
        /// <param name="place">
        /// Move the chosen bots onto the player's spawn transform. Only true on the frame the
        /// player lands: the reserved bots were spawned by the wave at the AI commander's capture
        /// point, so they have to be brought over to the spot the player actually deployed at.
        /// </param>
        /// <param name="rosterOnly">
        /// Only use bots reserved out of the player's spawn wave. False is the fallback for game
        /// modes that spawn the player without that wave.
        /// </param>
        /// <param name="anywhere">
        /// Draft living bots from anywhere on the map, not only near the player. Used when the squad
        /// wait stalled and the waves could not deliver the team.
        /// </param>
        private static bool FormSquad(Actor player, SquadRole playerRole, bool allowPartial,
                                      bool rally, bool place, bool rosterOnly, bool anywhere = false)
        {
            var fps = LocalPlayer.controller;
            if (fps == null || player == null)
            {
                return false;
            }

            var squad = fps.playerSquad;
            if (squad == null)
            {
                return false;
            }

            int max = SquadSizeValue;
            int need = max - 1;

            // The player may have taken command when the team leader went down (see
            // OnMemberDropped). They are then filling the leader's slot, so the squad is laid out
            // as if they had the leader's kit: no bot may hold the leader's role and kit alongside
            // them, which is exactly what RoleSetFor does when the player's role is TeamLeader.
            if (_playerInCommand)
            {
                playerRole = SquadRole.TeamLeader;
            }

            // A game mode or a script may already have put bots in the player's squad. Drop any
            // excess before assigning roles, so the team stays exactly the configured size.
            while (squad.aiMembers.Count > need)
            {
                var extra = squad.aiMembers[need];
                squad.DropMember(extra);
                if (extra != null)
                {
                    extra.squad = null;
                }
            }

            int missing = need - squad.aiMembers.Count;
            var candidates = FindCandidates(player, player.Position(), rosterOnly, anywhere);

            // FindCandidates also returns bots that are already in this squad (the old fire team
            // survives the player's death), so filter those out before filling the empty slots.
            var fresh = new List<AiActorController>();
            for (int i = 0; i < candidates.Count; i++)
            {
                if (!squad.members.Contains(candidates[i]))
                {
                    fresh.Add(candidates[i]);
                }
            }

            if (missing > 0)
            {
                if (fresh.Count < missing && !allowPartial)
                {
                    return false;
                }

                int take = Mathf.Min(missing, fresh.Count);
                for (int i = 0; i < take; i++)
                {
                    fresh[i].ChangeToSquad(squad);
                }
            }

            // Assign a role to every AI member. The player already knows theirs from the loadout.
            // The man already in charge takes the leader's slot in that list wherever he sits in
            // aiMembers: a squad that lost its leader and elected another must not hand the leader's
            // role - and with it the next command - to whichever bot happens to be first in the list.
            var roles = RoleSetFor(playerRole, need);
            var order = RolesInOrder(squad, playerRole);

            for (int i = 0; i < order.Count && i < roles.Count; i++)
            {
                var ai = order[i];
                if (ai == null || ai.actor == null)
                {
                    continue;
                }

                SquadRole current;
                if (Roles.TryGetValue(ai.actor.actorIndex, out current) && current == roles[i])
                {
                    continue;
                }

                Roles[ai.actor.actorIndex] = roles[i];
                EquipRole(ai.actor, roles[i]);
            }

            if (place)
            {
                PlaceSquadAtSpawn(squad, player);
            }

            // Reordering the squad, picking a new formation and telling the game mode about it are
            // only worth doing when the team actually changed. Tick calls FormSquad every couple of
            // seconds while a slot is empty, and rerolling the formation each time would make the
            // followers jitter.
            string key = FormationKey(squad, playerRole);
            bool changed = key != _formationKey;
            _formationKey = key;

            if (changed)
            {
                ApplyLeadership(squad, player, playerRole);
                // Two scouts forward of the leader, with the remaining member covering the rear.
                squad.SetCustomFormation(new[]
                {
                    new Vector2(-1f, 1f),
                    new Vector2(1f, 1f),
                    new Vector2(0f, -1f)
                });

                if (GameModeBase.activeGameMode != null)
                {
                    GameModeBase.activeGameMode.OnSquadSpawned(squad);
                }
            }

            RememberRoster(squad);

            _playerRole = playerRole;
            _active = squad.members.Count > 1;

            if (_active && !_announced)
            {
                _announced = true;
                PushChat("Squad", HudStyle.TeamColor(player.team),
                         "Long Live The Brotherhood: " + squad.members.Count + "-man fire team formed. " +
                         "You are " + RoleName(playerRole) + ".");

                // The drills are keys, so the one place they are discoverable in game is here.
                if (CommandsEnabled.Value)
                {
                    PushChat("Squad", HudStyle.TeamColor(player.team),
                             "Fire team orders  " + AheadsInput.Label(AheadsInput.Action.CommandWheel) + " command menu, " +
                             AheadsInput.Label(AheadsInput.Action.Cover) + " cover me, " +
                             AheadsInput.Label(AheadsInput.Action.BreakContact) + " break contact. " + AheadsInput.Label(AheadsInput.Action.SupportGunner) +
                             " assigns the support rifleman to the aimed position.");
                }
            }

            if (rally && changed)
            {
                BeginRally(squad);
            }

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "lltb: squad formed with " + squad.members.Count + " members; player role " +
                    RoleName(playerRole) + ", leader " + LeaderName(squad));
            }

            return true;
        }

        /// <summary>
        /// Puts the whole fire team on the player's spawn transform, in a tight ring so nobody
        /// spawns inside anybody else. The wave spawns its bots at the AI commander's capture
        /// point, so this is what makes the squad actually appear with the player.
        /// </summary>
        private static void PlaceSquadAtSpawn(Squad squad, Actor player)
        {
            var spawn = ResolveSpawn(player);
            Vector3 center = spawn != null ? SquadSpawnBase(spawn) : player.Position();
            float step = 360f / Mathf.Max(1, squad.aiMembers.Count);

            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai == null || ai.actor == null || ai.actor.dead || ai.actor.IsSeated())
                {
                    continue;
                }

                // A bot that is already at the spawn location stays where the game put it.
                if (IsNearSpawn(ai.actor.Position(), center))
                {
                    continue;
                }

                float angle = step * i * Mathf.Deg2Rad;
                var offset = new Vector3(Mathf.Sin(angle), 0f, Mathf.Cos(angle)) * 1.8f;
                var target = center + offset;
                target.y = center.y;

                if (ai.HasPath())
                {
                    ai.CancelPath(false);
                }

                ai.actor.SetPositionAndRotation(target, ai.actor.transform.rotation);
            }
        }

        /// <summary>
        /// Identity of the current team shape. FormSquad runs every couple of seconds while a slot
        /// is empty; reordering the squad and rerolling its formation on every one of those calls
        /// would make the followers jitter, so the heavy steps only run when this changes.
        /// </summary>
        private static string FormationKey(Squad squad, SquadRole playerRole)
        {
            string key = ((int)playerRole).ToString();

            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                key += ":" + (ai != null && ai.actor != null ? ai.actor.actorIndex : -1);
            }

            return key;
        }

        /// <summary>
        /// Records which bots belong to the fire team. Members that died stay on the list: their
        /// actor is the same actor when it respawns, so they can be pulled back into the squad and
        /// can be redirected to the squad's capture point. The list is capped at the fire-team size
        /// so leftover reservations cannot pile up.
        /// </summary>
        private static void RememberRoster(Squad squad)
        {
            int need = SquadSizeValue - 1;
            var kept = new List<int>();

            // Squad members first, so a full team always keeps the bots that are actually in it.
            for (int i = 0; i < squad.aiMembers.Count && kept.Count < need; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai != null && ai.actor != null && !kept.Contains(ai.actor.actorIndex))
                {
                    kept.Add(ai.actor.actorIndex);
                }
            }

            // Then the rest of the roster: reservations that have not spawned yet and members that
            // died and are waiting to come back.
            for (int i = 0; i < Roster.Count && kept.Count < need; i++)
            {
                int index = Roster[i];
                if (kept.Contains(index) || FindActor(index) == null)
                {
                    continue;
                }

                kept.Add(index);
            }

            Roster.Clear();
            Roster.AddRange(kept);
        }

        private static Actor FindActor(int actorIndex)
        {
            var manager = ActorManager.instance;
            if (manager == null || manager.actors == null)
            {
                return null;
            }

            for (int i = 0; i < manager.actors.Count; i++)
            {
                var actor = manager.actors[i];
                if (actor != null && actor.actorIndex == actorIndex)
                {
                    return actor;
                }
            }

            return null;
        }

        /// <summary>
        /// While the player is alive, a squadmate that dies is released from the fire team for good.
        /// It respawns with the AI squads like any other bot instead of rejoining or being sent to
        /// the player's spawn; the player gets a new full team on their own next deployment.
        /// </summary>
        private static void DropDeadSquadmates()
        {
            for (int i = Roster.Count - 1; i >= 0; i--)
            {
                var actor = FindActor(Roster[i]);
                if (actor != null && !actor.dead)
                {
                    continue;
                }

                if (Diagnostic.Value)
                {
                    MissionGunnerPlugin.Log.LogInfo(
                        "lltb: released " + (actor != null ? actor.name : "#" + Roster[i]) +
                        " from the fire team; it respawns with the AI squads");
                }

                Roster.RemoveAt(i);
            }
        }

        /// <summary>
        /// A freshly spawned fire team forms a loose ring around its leader and holds it for a few
        /// seconds before it starts moving. The default AI movement is overridden for the duration,
        /// otherwise the follower logic would immediately walk everyone back into formation.
        /// </summary>
        private static void BeginRally(Squad squad)
        {
            if (squad == null || RallySeconds.Value <= 0f || MissionGunnerPlugin.Instance == null)
            {
                return;
            }

            if (_rallyRoutine != null)
            {
                return;
            }

            // Anything still held from an earlier rally is released first. Clearing the list without
            // releasing would strand those bots with their movement overridden for good.
            if (_drill != Drill.None)
            {
                EndDrill(DrillLine.None);
            }

            ReleaseHeld();

            _rallyDeadline = Time.time + RallySeconds.Value + 1f;
            _rallyRoutine = MissionGunnerPlugin.Instance.StartCoroutine(RallyRoutine(squad));
        }

        private static IEnumerator RallyRoutine(Squad squad)
        {
            const float radius = 4.5f;

            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai == null || ai.actor == null || ai.actor.dead || ai.actor.IsSeated())
                {
                    continue;
                }

                ai.OverrideDefaultMovement();
                RallyHeld.Add(ai);
            }

            var leader = squad.Leader();
            if (leader != null && leader.actor != null && RallyHeld.Count > 0)
            {
                Vector3 center = leader.actor.Position();
                float step = 360f / RallyHeld.Count;

                for (int i = 0; i < RallyHeld.Count; i++)
                {
                    float angle = step * i * Mathf.Deg2Rad;
                    var offset = new Vector3(Mathf.Sin(angle), 0f, Mathf.Cos(angle)) * radius;
                    RallyHeld[i].Goto(center + offset, true);
                }
            }

            if (Diagnostic.Value && RallyHeld.Count > 0)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "lltb: fire team rallying for " + RallySeconds.Value + "s");
            }

            yield return new WaitForSeconds(RallySeconds.Value);

            FinishRally();

            // Resume the squad's own movement now rather than waiting for the stand-still timeout.
            var aiLeader = squad.Leader() as AiActorController;
            if (squad.order != null && aiLeader != null)
            {
                squad.ReissueLastMoveSegment();
            }
        }

        /// <summary>
        /// Releases every bot the rally is holding and forgets them. Does not touch the coroutine:
        /// <see cref="FinishRally"/> is this plus the bookkeeping.
        /// </summary>
        private static void ReleaseHeld()
        {
            for (int i = 0; i < RallyHeld.Count; i++)
            {
                if (RallyHeld[i] != null)
                {
                    RallyHeld[i].ReleaseDefaultMovementOverride();
                }
            }

            RallyHeld.Clear();
        }

        /// <summary>Releases the held bots. Safe to call whether or not a rally is running.</summary>
        private static void FinishRally()
        {
            ReleaseHeld();
            _rallyRoutine = null;
            _rallyDeadline = 0f;
        }

        private static void ReleaseRally()
        {
            if (_rallyRoutine != null && MissionGunnerPlugin.Instance != null)
            {
                MissionGunnerPlugin.Instance.StopCoroutine(_rallyRoutine);
            }

            FinishRally();
        }

        /// <summary>
        /// Makes sure nothing is left frozen by a rally that did not finish.
        ///
        /// <c>AiActorController.isDefaultMovementOverridden</c> is a hard freeze: while it is set,
        /// <c>Goto</c>, <c>GotoCheckCachedTargetNode</c>, <c>CancelPath</c>, <c>GotoDirect</c>,
        /// <c>LeaveVehicle</c> and <c>GotoAndEnterVehicle</c> all return without doing anything. It is
        /// only ever cleared by an explicit release, and <c>Actor.SpawnAt</c> does not clear it, so a
        /// bot left holding it is frozen for the rest of the match - it will stand still through
        /// every respawn and never move again. The release used to depend entirely on the rally
        /// coroutine reaching its last line, which is not something to rely on: an exception in the
        /// coroutine, or a second rally clearing the list before the first was released, strands
        /// every bot on it.
        ///
        /// So the override is treated as a lease. It expires on its own, and any bot holding it
        /// without a live rally behind it has it taken away.
        /// </summary>
        internal static void EnforceRally()
        {
            if (_rallyRoutine != null && _rallyDeadline > 0f && Time.time > _rallyDeadline)
            {
                if (Diagnostic.Value)
                {
                    MissionGunnerPlugin.Log.LogInfo("lltb: rally ran past its deadline; releasing the team");
                }

                ReleaseRally();
            }

            // A bot on the list that is gone, dead or no longer in the fire team does not need the
            // hold, and leaving it there would keep it from ever being released.
            for (int i = RallyHeld.Count - 1; i >= 0; i--)
            {
                var ai = RallyHeld[i];
                if (ai == null || ai.actor == null || ai.actor.dead)
                {
                    if (ai != null)
                    {
                        ai.ReleaseDefaultMovementOverride();
                    }

                    RallyHeld.RemoveAt(i);
                }
            }

            // Anything overridden that is not on the list has been stranded. This is the case that
            // made the fire team stand still for the rest of a match.
            var fps = LocalPlayer.controller;
            var squad = fps != null ? fps.playerSquad : null;
            if (squad == null || squad.aiMembers == null)
            {
                return;
            }

            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai == null || !ai.isDefaultMovementOverridden || RallyHeld.Contains(ai) || Drilling(ai))
                {
                    continue;
                }

                ai.ReleaseDefaultMovementOverride();

                if (Diagnostic.Value)
                {
                    MissionGunnerPlugin.Log.LogInfo(
                        "lltb: released a squadmate that was left with its movement overridden");
                }
            }
        }

        /// <summary>
        /// A respawned bot is never legitimately mid-rally. The game's own <c>SpawnAt</c> resets a
        /// dozen fields and not this one, so without this a bot that was stranded once stays frozen
        /// across every later respawn.
        /// </summary>
        internal static void OnBotSpawned(AiActorController bot)
        {
            if (bot == null)
            {
                return;
            }

            RallyHeld.Remove(bot);
            bot.ReleaseDefaultMovementOverride();
        }

        /// <summary>
        /// The AI members of a squad in the order their roles are assigned: the man already leading
        /// first, then the rest in join order. The leader's slot is the first one in the role set, so
        /// this is what keeps command with the man the squad has it with instead of moving it to
        /// whoever happens to be first in <c>aiMembers</c>.
        /// </summary>
        private static List<AiActorController> RolesInOrder(Squad squad, SquadRole playerRole)
        {
            var order = new List<AiActorController>();

            if (playerRole != SquadRole.TeamLeader)
            {
                var leader = squad.Leader() as AiActorController;
                if (leader != null && leader.actor != null && !leader.actor.dead &&
                    squad.aiMembers.Contains(leader))
                {
                    order.Add(leader);
                }
            }

            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai != null && !order.Contains(ai))
                {
                    order.Add(ai);
                }
            }

            return order;
        }

        /// <summary>
        /// The game treats <c>squad.members[0]</c> as the leader in several places, so when the player
        /// is not the Team Leader the AI leader is moved to the front of the list as well as being
        /// installed through <see cref="Squad.MakeLeader"/>.
        /// </summary>
        private static void ApplyLeadership(Squad squad, Actor player, SquadRole playerRole)
        {
            if (playerRole == SquadRole.TeamLeader)
            {
                InstallLeader(squad, player.controller);
                return;
            }

            AiActorController leader = null;

            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai == null || ai.actor == null)
                {
                    continue;
                }

                SquadRole role;
                if (Roles.TryGetValue(ai.actor.actorIndex, out role) && role == SquadRole.TeamLeader)
                {
                    leader = ai;
                    break;
                }
            }

            if (leader == null && squad.aiMembers.Count > 0)
            {
                leader = squad.aiMembers[0];
            }

            if (leader == null)
            {
                return;
            }

            Roles[leader.actor.actorIndex] = SquadRole.TeamLeader;
            InstallLeader(squad, leader);
        }

        /// <summary>
        /// Puts <paramref name="leader"/> in charge: the game reads <c>squad.members[0]</c> as the
        /// leader in several places, so the front of the list and <see cref="Squad.MakeLeader"/> have
        /// to agree, and the bots' own leader flags follow from their index.
        /// </summary>
        private static void InstallLeader(Squad squad, ActorController leader)
        {
            squad.members.Remove(leader);
            squad.members.Insert(0, leader);

            for (int i = 0; i < squad.members.Count; i++)
            {
                var ai = squad.members[i] as AiActorController;
                if (ai != null)
                {
                    ai.squadMemberIndex = i;
                    ai.isSquadLeader = i == 0;
                }
            }

            squad.MakeLeader(leader);
        }

        /// <summary>
        /// Called from the <c>Squad.DropMember</c> postfix: the fire team's leader has been killed,
        /// and the squad elects a new one from the men still standing.
        ///
        /// The game's own rule is list order - <c>members[0]</c> takes over - and the mod puts the AI
        /// leader at the front of that list, so the man who succeeded him was always the first bot in
        /// it, and the player, who is added to their own squad last, could never be picked. That is not
        /// the squad choosing; it is a side effect of the list. A fire team works out who has it among
        /// the men who are left, so the player is a candidate like anyone else: one chance in however
        /// many are still up, and the log says what the chance was.
        /// </summary>
        internal static void OnMemberDropped(Squad squad, ActorController dropped)
        {
            if (!On || squad == null || dropped == null || dropped.actor == null)
            {
                return;
            }

            var fps = LocalPlayer.controller;
            var player = LocalPlayer.actor;
            if (fps == null || player == null || player.dead || squad != fps.playerSquad)
            {
                return;
            }

            // Only a death makes a vacancy. The same call also removes a man who is changing squad,
            // and the player being dropped is their own death - the squad then goes to a bot.
            if (!dropped.actor.dead || dropped.actor == player)
            {
                return;
            }

            SquadRole role;
            if (!Roles.TryGetValue(dropped.actor.actorIndex, out role) || role != SquadRole.TeamLeader)
            {
                return;
            }

            // Everyone still on their feet, the player included.
            var candidates = new List<ActorController>();
            for (int i = 0; i < squad.members.Count; i++)
            {
                var member = squad.members[i];
                if (member != null && member.actor != null && !member.actor.dead)
                {
                    candidates.Add(member);
                }
            }

            if (candidates.Count == 0)
            {
                return;
            }

            var elected = ElectLeader(squad, candidates, player);
            bool playerWins = elected != null && elected.actor == player;

            Roles.Remove(dropped.actor.actorIndex);

            _playerInCommand = playerWins;
            _playerRole = playerWins ? SquadRole.TeamLeader : DetectRole(player);

            if (!playerWins)
            {
                Roles[elected.actor.actorIndex] = SquadRole.TeamLeader;
            }

            InstallLeader(squad, elected);

            // A leader who has just taken over walks his squad on with the order it already has,
            // rather than standing still until the game re-issues it.
            if (squad.order != null)
            {
                squad.ReissueLastMoveSegment();
            }

            string name = string.IsNullOrEmpty(elected.actor.name) ? "a rifleman" : elected.actor.name;

            PushChat("Squad", HudStyle.TeamColor(player.team),
                     playerWins
                         ? "The team leader is down. You have command."
                         : name + " has command.");

            MissionGunnerPlugin.Log.LogInfo(
                "lltb: the team leader is down - command goes to " +
                (playerWins ? "the player" : name) + ", one chance in " + candidates.Count + ".");
        }

        /// <summary>
        /// Who takes over a fire team whose leader has been killed. The player is a candidate like
        /// anyone else, and a *heavy* one: a fire team that has lost its leader turns to the man
        /// who is actually playing this game, not to whichever bot stood first in a list. The
        /// player carries half the surviving team's weight in the draw, so with two men left the
        /// player takes it every other time rather than one draw in three, and with a full team
        /// the player is still likely but not certain. A bot that wins does so on merit drawn
        /// from the same hat, and the odds are logged.
        /// </summary>
        private static ActorController ElectLeader(Squad squad, List<ActorController> candidates,
                                                   Actor player)
        {
            // The player's weight: as many tickets as half the men still standing, so the player
            // is the favourite in a small team and one strong voice in a big one.
            int botTickets = 1;
            int playerTickets = Mathf.Max(2, candidates.Count / 2);

            int total = 0;
            for (int i = 0; i < candidates.Count; i++)
            {
                total += candidates[i].actor == player ? playerTickets : botTickets;
            }

            if (total <= 0)
            {
                return candidates[0];
            }

            int draw = UnityEngine.Random.Range(0, total);
            for (int i = 0; i < candidates.Count; i++)
            {
                int weight = candidates[i].actor == player ? playerTickets : botTickets;
                if (draw < weight)
                {
                    return candidates[i];
                }

                draw -= weight;
            }

            return candidates[candidates.Count - 1];
        }

        /// <summary>
        /// Bots the fire team may be built from.
        ///
        /// With <paramref name="rosterOnly"/> the team can only be filled with bots reserved out of
        /// the player's own spawn wave. That is what keeps a dead squadmate from being replaced by
        /// an unrelated bot a second later: the squad is allowed to run out of people.
        ///
        /// Without it (the fallback for game modes that never hand the player a spawn wave) a bot
        /// also has to be standing near <paramref name="around"/>, so nothing is pulled in from the
        /// other side of the map.
        /// </summary>
        private static List<AiActorController> FindCandidates(Actor player, Vector3 around,
                                                             bool rosterOnly, bool anywhere = false)
        {
            var result = new List<AiActorController>();

            if (player == null || ActorManager.instance == null)
            {
                return result;
            }

            var alive = ActorManager.AliveActorsOnTeam(player.team);
            if (alive == null)
            {
                return result;
            }

            for (int i = 0; i < alive.Count; i++)
            {
                var actor = alive[i];
                if (actor == null || actor == player || actor.dead || actor.isDeactivated || !actor.aiControlled)
                {
                    continue;
                }

                if (actor.IsSeated() || actor.isScheduledToSpawn || actor.isInvisibleFollower)
                {
                    continue;
                }

                bool reserved = Roster.Contains(actor.actorIndex);

                if (rosterOnly && !reserved)
                {
                    continue;
                }

                if (!reserved && !anywhere && !IsNearSpawn(actor.Position(), around))
                {
                    continue;
                }

                var ai = actor.controller as AiActorController;
                if (ai == null || ai.actor == null || !ai.modifier.canJoinPlayerSquad)
                {
                    continue;
                }

                result.Add(ai);
            }

            // Former members of the fire team first, so a respawn keeps the same squad. Then
            // non-leaders, then whoever is closest. Pulling a leader out of another squad is legal
            // but it forces that squad to elect a new leader, so it is the last resort.
            result.Sort(delegate(AiActorController a, AiActorController b)
            {
                int rosterOrder = (Roster.Contains(a.actor.actorIndex) ? 0 : 1) -
                                  (Roster.Contains(b.actor.actorIndex) ? 0 : 1);
                if (rosterOrder != 0)
                {
                    return rosterOrder;
                }

                int leaderOrder = (a.isSquadLeader ? 1 : 0) - (b.isSquadLeader ? 1 : 0);
                if (leaderOrder != 0)
                {
                    return leaderOrder;
                }

                float da = (a.actor.Position() - around).sqrMagnitude;
                float db = (b.actor.Position() - around).sqrMagnitude;
                return da.CompareTo(db);
            });

            return result;
        }
    }
}
