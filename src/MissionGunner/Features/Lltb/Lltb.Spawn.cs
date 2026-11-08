using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace MissionGunner
{
    internal static partial class Lltb
    {
        /// <summary>
        /// Called from the <c>SpawnActorListDeferred</c> prefix. Removes the player from the vanilla
        /// spawn list and starts the held-deploy coroutine, so the bots in the same list still spawn
        /// normally while the player waits for them. The bots that will make up the fire team are
        /// reserved from this wave, so they are the ones spawning with the player rather than
        /// whoever happens to be alive on the other side of the map.
        /// </summary>
        internal static void HoldPlayerSpawn(GameModeBase mode, List<Actor> actorsToSpawn, int team)
        {
            if (!On || mode == null || actorsToSpawn == null)
            {
                return;
            }

            var player = LocalPlayer.actor;
            if (player == null || player.team != team || !player.dead || player.isScheduledToSpawn)
            {
                return;
            }

            if (!actorsToSpawn.Contains(player))
            {
                return;
            }

            actorsToSpawn.Remove(player);

            // The first wave the player is part of starts a fresh fire team; later waves only top
            // it up. Bots from the previous life are still alive somewhere else on the map and must
            // not be re-used, so the roster is only cleared when a new deployment begins.
            if (!_deployPending)
            {
                Roster.Clear();
                ReserveWaveSquad(player, actorsToSpawn, team);
                BeginDeploy(player);
            }
            else
            {
                ReserveWaveSquad(player, actorsToSpawn, team);
            }

            HoldUntilSquadFull(actorsToSpawn);
        }

        /// <summary>
        /// The fire team spawns as one wave or not at all. Until enough bots have been reserved to
        /// fill it, the reserved ones are taken out of the wave too, so they stay dead and ready
        /// and turn up again in the next wave's list. Once the roster is full they are moved to the
        /// front of the list, so the active-soldier cap trims other bots rather than squadmates.
        /// </summary>
        private static void HoldUntilSquadFull(List<Actor> actorsToSpawn)
        {
            bool full = Roster.Count >= _deployNeed;
            var squadmates = new List<Actor>();

            for (int i = actorsToSpawn.Count - 1; i >= 0; i--)
            {
                var actor = actorsToSpawn[i];
                if (actor != null && Roster.Contains(actor.actorIndex))
                {
                    squadmates.Insert(0, actor);
                    actorsToSpawn.RemoveAt(i);
                }
            }

            if (full)
            {
                actorsToSpawn.InsertRange(0, squadmates);
            }

            if (Diagnostic.Value && squadmates.Count > 0)
            {
                MissionGunnerPlugin.Log.LogInfo(full
                    ? "lltb: squad full; spawning " + squadmates.Count + " squadmates with this wave"
                    : "lltb: holding " + squadmates.Count + " squadmates until the squad is full (" +
                      Roster.Count + "/" + _deployNeed + ")");
            }
        }

        /// <summary>
        /// How many bots the fire team waits for: the configured size, unless the team does not
        /// have that many bots that may join the player's squad at all.
        /// </summary>
        private static int SquadTarget(Actor player)
        {
            int need = SquadSizeValue - 1;
            int eligible = 0;

            var manager = ActorManager.instance;
            if (manager == null)
            {
                return need;
            }

            foreach (var actor in manager.actors)
            {
                if (actor == null || actor == player || !actor.aiControlled || actor.team != player.team)
                {
                    continue;
                }

                var ai = actor.controller as AiActorController;
                if (ai != null && ai.modifier.canJoinPlayerSquad && ++eligible >= need)
                {
                    break;
                }
            }

            return Mathf.Min(need, eligible);
        }

        /// <summary>
        /// Claims bots out of the wave that is about to spawn and puts them on the fire-team roster.
        /// These are the bots the player deploys with: fresh spawns from the same wave, not whoever
        /// happens to be alive somewhere else on the map.
        /// </summary>
        private static void ReserveWaveSquad(Actor player, List<Actor> actorsToSpawn, int team)
        {
            int need = SquadSizeValue - 1;

            for (int i = 0; i < actorsToSpawn.Count && Roster.Count < need; i++)
            {
                var actor = actorsToSpawn[i];
                if (actor == null || actor == player || !actor.aiControlled || actor.team != team)
                {
                    continue;
                }

                var ai = actor.controller as AiActorController;
                if (ai == null || !ai.modifier.canJoinPlayerSquad)
                {
                    continue;
                }

                if (Roster.Contains(actor.actorIndex))
                {
                    continue;
                }

                Roster.Add(actor.actorIndex);

                if (Diagnostic.Value)
                {
                    MissionGunnerPlugin.Log.LogInfo(
                        "lltb: reserved " + actor.name + " from the spawn wave");
                }
            }
        }

        private static void BeginDeploy(Actor player)
        {
            if (_deployPending || MissionGunnerPlugin.Instance == null)
            {
                return;
            }

            _deployPending = true;
            _deployTimedOut = false;
            _deployDraft = false;
            _deployStarted = Time.time;
            _deployProgressAt = Time.time;
            _deployProgressKey = -1;
            _deployHave = 0;

            // Wait for a full fire team. Squadmates are held out of the waves until enough have
            // been reserved, so this can take several waves; the timeout is the only way out.
            _deployNeed = SquadTarget(player);
            _deployRoutine = MissionGunnerPlugin.Instance.StartCoroutine(DeployRoutine(player));

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "lltb: holding the player's spawn until " + _deployNeed + " squadmates are ready");
            }
        }

        private static IEnumerator DeployRoutine(Actor player)
        {
            while (true)
            {
                if (!On)
                {
                    _deployTimedOut = true;
                    break;
                }

                if (player == null || !player.dead || player.isScheduledToSpawn ||
                    GameModeBase.activeGameMode == null || ActorManager.instance == null)
                {
                    _deployPending = false;
                    _deployRoutine = null;
                    yield break;
                }

                var spawn = ResolveSpawn(player);
                if (spawn != null)
                {
                    // While the roster is still filling, the held squadmates are dead, so show how
                    // many have been gathered rather than how many are on their feet.
                    _deployHave = Roster.Count < _deployNeed ? Roster.Count : CountReservedReady(player);
                    if (Roster.Count >= _deployNeed && _deployHave >= _deployNeed)
                    {
                        break;
                    }

                    // A squadmate trimmed out of the wave by the active-soldier cap is still dead
                    // and ready, so it comes back in the next wave; keep waiting for it - but only
                    // while the wait is going somewhere. When the team's living bots already fill
                    // the active-soldier cap, no wave can spawn the squadmates at all (and a wave
                    // with fewer than two free slots spawns nobody), and a reserved bot the wave put
                    // in a vehicle never counts as ready. Without this the player waits forever.
                    int key = Roster.Count * 64 + _deployHave;
                    if (key != _deployProgressKey)
                    {
                        _deployProgressKey = key;
                        _deployProgressAt = Time.time;
                    }
                    else if (Time.time - _deployProgressAt >= StallSeconds())
                    {
                        _deployTimedOut = true;
                        _deployDraft = true;
                        if (Diagnostic.Value)
                        {
                            MissionGunnerPlugin.Log.LogInfo(
                                "lltb: squad wait stalled at " + _deployHave + "/" + _deployNeed +
                                "; deploying and drafting living bots into the fire team");
                        }
                        break;
                    }
                }
                else
                {
                    // No spawn point means the loadout or deploy screen is still open. Do not let
                    // that time count against the squad wait.
                    _deployStarted = Time.time;
                    _deployProgressAt = Time.time;
                }

                // A wiped team is no reason to deploy early: every dead bot is in the next wave,
                // so that wave fills the roster. Only an explicit give-up time ends the wait.
                if (MaxWait.Value > 0f && Time.time - _deployStarted >= MaxWait.Value)
                {
                    _deployTimedOut = true;
                    if (Diagnostic.Value)
                    {
                        MissionGunnerPlugin.Log.LogInfo(
                            "lltb: squad wait expired with " + _deployHave + "/" + _deployNeed +
                            " squadmates; deploying anyway");
                    }
                    break;
                }

                yield return new WaitForSeconds(0.5f);
            }

            var finalSpawn = ResolveSpawn(player);
            if (finalSpawn != null && player != null && player.dead && !player.isScheduledToSpawn)
            {
                // Land on the same transform the squad was spawned at, not a new random one from
                // the same capture point.
                _placeOnSpawn = true;
                player.SpawnAt(SquadSpawnPosition(finalSpawn, false), Quaternion.identity, null);
            }

            _deployPending = false;
            _deployRoutine = null;
        }

        /// <summary>
        /// How long the squad wait may go without a single squadmate being gathered or getting on
        /// his feet before it is called stalled: two respawn waves and a little, so a wave that
        /// was trimmed by the soldier cap gets a second chance before the player gives up on it.
        /// </summary>
        private static float StallSeconds()
        {
            float wave = 10f;
            try
            {
                wave = Mathf.Clamp(GameManager.GameParameters().GetRespawnTime(), 1f, 120f);
            }
            catch (Exception)
            {
                wave = 10f;
            }

            return Mathf.Max(15f, wave * 2f + 4f);
        }

        private static SpawnPoint ResolveSpawn(Actor player)
        {
            // Match vanilla exactly: the player's own SelectedSpawnPoint returns null until the
            // loadout has been accepted and a friendly spawn point has been picked. Falling back to
            // a random spawn here would deploy the player behind the loadout screen.
            if (player != null && player.controller != null)
            {
                return player.controller.SelectedSpawnPoint();
            }

            return null;
        }

        /// <summary>
        /// How many of the reserved bots are on their feet. The wave spawns them at the AI
        /// commander's capture point, not at the player's, so this counts readiness rather than
        /// distance - the squad is moved onto the player's spawn transform when the player lands.
        /// </summary>
        private static int CountReservedReady(Actor player)
        {
            int count = 0;

            for (int i = 0; i < Roster.Count; i++)
            {
                var actor = FindActor(Roster[i]);
                if (actor == null || actor.dead || actor.team != player.team || !actor.aiControlled)
                {
                    continue;
                }

                if (actor.IsSeated() || actor.isScheduledToSpawn || actor.isInvisibleFollower)
                {
                    continue;
                }

                var ai = actor.controller as AiActorController;
                if (ai != null && ai.modifier.canJoinPlayerSquad)
                {
                    count++;
                }
            }

            return count;
        }

        /// <summary>Whether a position is close enough to count as "at this spawn location".</summary>
        private static bool IsNearSpawn(Vector3 position, Vector3 spawnPosition)
        {
            var delta = position - spawnPosition;
            delta.y = 0f;
            return delta.sqrMagnitude <= SquadSpawnRadius * SquadSpawnRadius;
        }

        /// <summary>
        /// Called from the <c>Actor.SpawnAt</c> postfix. Builds the fire team as soon as the player
        /// actually appears, so it also works in game modes that do not use the deferred wave path.
        /// </summary>
        internal static void OnActorSpawned(Actor actor)
        {
            if (!On || actor == null)
            {
                return;
            }

            if (actor.aiControlled)
            {
                // Actor indices are reused by respawns; a stale role would make FormSquad skip
                // equipping the new bot because it thinks the role is already correct. Keep the
                // role if the game respawned the bot back into the player's own squad.
                var ai = actor.controller as AiActorController;
                var fps = LocalPlayer.controller;
                bool stillInPlayerSquad = fps != null && fps.playerSquad != null && ai != null &&
                                          fps.playerSquad.aiMembers.Contains(ai);

                if (!stillInPlayerSquad)
                {
                    Roles.Remove(actor.actorIndex);
                }

                // Rejoining the squad is left to the Tick refill: SpawnAt runs before the wave
                // finishes assembling its own AI squads, so a bot moved here would immediately be
                // pulled into the vanilla squad the wave is about to create.
                return;
            }

            var manager = ActorManager.instance;
            bool isPlayer = actor == LocalPlayer.actor ||
                            (manager != null && manager.player != null && actor == manager.player);

            if (!isPlayer)
            {
                return;
            }

            _announced = false;
            _playerRole = DetectRole(actor);
            Compass.Track(actor);

            bool allowPartial = _deployTimedOut;
            _deployTimedOut = false;

            // Only a real deployment moves the team onto the player's spawn transform. A bot
            // take-over also calls SpawnAt, but from wherever that bot happened to stand.
            bool place = _placeOnSpawn;
            _placeOnSpawn = false;

            // The reserved wave bots are fresh spawns, so they are the team. Fall back to nearby
            // bots only for game modes that never hand the player a spawn wave.
            // When the wait stalled, the waves could not bring the team, so it is drafted from the
            // living bots instead - the reserved ones first, then whoever is nearest, from any AI
            // squad on the map - and brought to the player's spawn. The player's fire team comes
            // before the AI's own squads: that is what the whole wait was for.
            bool draft = _deployDraft;
            _deployDraft = false;
            bool rosterOnly = Roster.Count > 0 && !draft;

            if (draft)
            {
                PushChat("Squad", HudStyle.TeamColor(actor.team),
                         "No squadmates could reach your spawn - pulling men off the line to join you.");
            }

            if (!FormSquad(actor, _playerRole, allowPartial, true, place, rosterOnly, draft))
            {
                _nextFormAttempt = Time.time + 1f;
            }
        }

        /// <summary>
        /// Called from the <c>Actor.SpawnAt</c> prefix. The fire team deploys from one spawn
        /// transform rather than from the capture point as a whole: a point owns several child
        /// spawn transforms and <see cref="SpawnPoint.GetSpawnPosition"/> picks one at random, so
        /// calling it per actor scattered the squad over the entire capture zone.
        /// </summary>
        internal static void RedirectSquadSpawn(Actor actor, ref Vector3 position)
        {
            if (!On || actor == null)
            {
                return;
            }

            if (!actor.aiControlled)
            {
                RememberPlayerSpawn(actor, ref position);
                return;
            }

            // Only the wave the player deploys with comes to the player's spot. Once the squad is
            // out, a bot respawning later goes with the AI squads like any other bot.
            if (!_deployPending || !Roster.Contains(actor.actorIndex))
            {
                return;
            }

            var spawn = ResolveSpawn(LocalPlayer.actor);
            if (spawn == null || spawn.owner != actor.team)
            {
                return;
            }

            Vector3 chosen = SquadSpawnPosition(spawn, true);

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "lltb: respawning " + actor.name + " with the squad at " + spawn.name);
            }

            position = chosen;
        }

        /// <summary>
        /// The player anchors the deployment: when no spawn transform has been picked for this
        /// deployment yet, the spot the player lands on becomes the squad's spot. When the bots got
        /// there first their pick stands - it is the same capture point, and they walk over as squad
        /// members once the player is in.
        /// </summary>
        private static void RememberPlayerSpawn(Actor player, ref Vector3 position)
        {
            // Only a deployment through the held spawn defines the squad's spot. A bot take-over
            // also calls SpawnAt, from wherever that bot stood, and must not move the squad there.
            if (!_placeOnSpawn)
            {
                return;
            }

            var manager = ActorManager.instance;
            bool isPlayer = player == LocalPlayer.actor ||
                            (manager != null && manager.player != null && player == manager.player);

            if (!isPlayer)
            {
                return;
            }

            var spawn = ResolveSpawn(player);
            if (spawn == null)
            {
                return;
            }

            if (SquadSpawnReusable(spawn))
            {
                return;
            }

            _squadSpawnPoint = spawn;
            _squadSpawnPosition = position;
            _squadSpawnCount = 0;
            _squadSpawnGeneration = _spawnGeneration;
        }

        /// <summary>
        /// Whether the committed spawn transform still applies. It holds for the whole life: a
        /// squadmate that respawns a minute later still belongs at the capture point the player
        /// chose. It is dropped when the player dies (new generation) or picks another point.
        /// </summary>
        private static bool SquadSpawnReusable(SpawnPoint spawn)
        {
            return _squadSpawnPoint == spawn &&
                   _squadSpawnGeneration == _spawnGeneration;
        }

        /// <summary>
        /// The one position this deployment uses. The first actor to spawn picks the capture point's
        /// child transform and everyone else reuses it; the bots are placed in a tight ring around
        /// it so the player lands in the middle of the squad instead of inside one of them.
        /// </summary>
        private static Vector3 SquadSpawnPosition(SpawnPoint spawn, bool ring)
        {
            Vector3 basePosition = SquadSpawnBase(spawn);

            if (!ring)
            {
                // The player takes the exact spot the squad was told to deploy from.
                return basePosition;
            }

            int index = _squadSpawnCount++;
            int ringIndex = index / 6;
            int slot = index % 6;

            float radius = 1.8f + 1.4f * ringIndex;
            float angle = (slot * 60f + 90f) * Mathf.Deg2Rad;

            return basePosition + new Vector3(Mathf.Sin(angle), 0f, Mathf.Cos(angle)) * radius;
        }

        /// <summary>
        /// The base spawn transform for this deployment, picked once and reused. Never consumes a
        /// ring slot, so it is safe to call from the counting loop.
        /// </summary>
        private static Vector3 SquadSpawnBase(SpawnPoint spawn)
        {
            if (!SquadSpawnReusable(spawn))
            {
                _squadSpawnPoint = spawn;
                _squadSpawnPosition = spawn.GetSpawnPosition();
                _squadSpawnCount = 0;
                _squadSpawnGeneration = _spawnGeneration;
            }

            return _squadSpawnPosition;
        }
    }
}
