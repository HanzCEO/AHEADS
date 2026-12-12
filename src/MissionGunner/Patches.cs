using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MapMagic;
using MapMagicDemo;
using Pathfinding;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>Harmony entry points.</summary>
    internal static class Patches
    {
        // GameManager.OnAllContentLoaded: runs each time the game has (re)built its mutator list,
        // just before it restores the saved instant action setup, mutators included.
        [HarmonyPatch(typeof(GameManager), "OnAllContentLoaded")]
        private static class OnAllContentLoadedPatch
        {
            private static void Prefix()
            {
                Mutators.Register();
            }

            private static void Postfix()
            {
                Mutators.InvalidateActiveState();
                AheadsInput.Migrate();
                Lltb.OnVoiceSetupRestored();
            }
        }

        // Options.Apply(bool isLevelStart): the game scales grass distance and density down here,
        // which also runs on every options change and on level start.
        [HarmonyPatch(typeof(Options), "Apply")]
        private static class OptionsApplyPatch
        {
            private static void Postfix()
            {
                if (!MissionGunnerPlugin.FullVegetationOn)
                {
                    return;
                }

                TerrainApplier.ApplyAll(true);
            }
        }

        // MapMagic.Chunk.SetSettings: MapMagic writes its own tree distances into each chunk.
        [HarmonyPatch(typeof(Chunk), "SetSettings")]
        private static class ChunkSetSettingsPatch
        {
            private static void Postfix(Chunk __instance)
            {
                if (!MissionGunnerPlugin.FullVegetationOn || __instance == null)
                {
                    return;
                }

                TerrainApplier.Apply(__instance.terrain, true);
            }
        }

        // LodDisable.Update: the MapMagic root that disables tree LODGroups by distance. The
        // culler replaces that behaviour, and a disabled LODGroup draws all its levels at once,
        // so the component is switched off rather than given a distance.
        [HarmonyPatch(typeof(LodDisable), "Update")]
        private static class LodDisableUpdatePatch
        {
            private static void Postfix(LodDisable __instance)
            {
                if (__instance == null || !MissionGunnerPlugin.FullVegetationOn)
                {
                    return;
                }

                MissionGunnerPlugin.ConfigureLodDisable(__instance);
            }
        }

        // ActorManager.DoCanSeeCheck: the caller of CanSeeRayTest, and therefore where the
        // visibility answer actually comes from. CanSeeRayTest itself is a one-liner that Mono
        // inlines, so patching it directly has no effect - the callers were already compiled.
        [HarmonyPatch(typeof(ActorManager), "DoCanSeeCheck")]
        private static class DoCanSeeCheckPatch
        {
            private static void Postfix(ref bool __result, Actor a, Actor b)
            {
                if (a == null || b == null || (!Concealment.On && !Visor.Available))
                {
                    return;
                }

                // This game cache is symmetric and feeds UpdateSight in BOTH directions. Do not
                // special-case which team/player happens to be argument b.
                var eye = Concealment.EyePosition(a);
                var body = Concealment.EyePosition(b);
                bool hidden = Concealment.On &&
                    (Concealment.HidesTarget(a, b, eye, body) || Concealment.HidesTarget(b, a, body, eye));
                if (hidden) { __result = false; }
                else if (__result)
                {
                    // Vanilla's own two jittered rays already decided this; the mod's stricter
                    // through-wall rule only matters for what the VISOR marks, and the visor runs
                    // its own check at refresh time. Adding another raycast pair per bot-pair per
                    // frame here measured as measurable extra physics load for no gameplay change.
                    // Vanilla stands for bot-vs-bot; the visor is the stricter consumer.
                }
                if (__result && b == LocalPlayer.actor) { Concealment.SawPlayer(a); }
                if (__result && a == LocalPlayer.actor) { Concealment.SawPlayer(b); }
                if (hidden && b == LocalPlayer.actor) { Concealment.HoldTarget(a); }
                if (hidden && a == LocalPlayer.actor) { Concealment.HoldTarget(b); }
            }
        }

        // TransformPool.SetTransformsCoroutine: MapMagic's object output fills a pool through this
        // method directly (not through the SetTransforms wrapper), so this is where vegetation
        // that streams in later announces the pool it lands in. The culler watches the pool's
        // children instead of searching the scene for them.
        [HarmonyPatch(typeof(TransformPool), "SetTransformsCoroutine")]
        private static class TransformPoolSetTransformsPatch
        {
            private static void Postfix(TransformPool __instance)
            {
                VegetationCuller.WatchPool(__instance);
            }
        }

        // FpsActorController.Deafen: a blast or heavy vehicle hit muffles the mix for 5 s.
        [HarmonyPatch(typeof(FpsActorController), "Deafen")]
        private static class DeafenPatch
        {
            private static void Postfix(FpsActorController __instance)
            {
                EarPro.ShortenDeafness(__instance);
            }
        }

        // FpsActorController.Undeafen: the mix fades back over 8 s.
        [HarmonyPatch(typeof(FpsActorController), "Undeafen")]
        private static class UndeafenPatch
        {
            private static bool Prefix()
            {
                return EarPro.Undeafen();
            }
        }

        // AiActorController.Goto(GotoRequest, bool): the single funnel every path request goes
        // through. Throttling here stops per-frame repath loops without touching the callers.
        [HarmonyPatch]
        private static class GotoPathRequestPatch
        {
            private static MethodBase TargetMethod()
            {
                return AccessTools.Method(
                    typeof(AiActorController), "Goto",
                    new Type[] { typeof(AiActorController.GotoRequest), typeof(bool) });
            }

            private static bool Prefix(AiActorController __instance,
                                       ref AiActorController.GotoRequest request,
                                       bool isMovementOverride, ref bool __result)
            {
                BotNav.ClampChaseRequest(__instance, ref request.destination);

                if (BotNav.ShouldAllowPathRequest(__instance, request.destination, isMovementOverride))
                {
                    BotNav.SetPendingDestination(__instance, request.destination);
                    return true;
                }

                __result = false;
                return false;
            }

            private static void Postfix(AiActorController __instance,
                                        AiActorController.GotoRequest request, bool __result)
            {
                Vector3 destination =
                    BotNav.TakePendingDestination(__instance, request.destination);

                if (__result)
                {
                    BotNav.CommitPathRequest(__instance, destination);
                }
            }
        }

        // AiActorController.OnPathComplete(Path): learn which destinations actually failed so
        // unreachable patrol points and chase targets do not get retried every frame, and give
        // the accepted route some variety. The parameter must be named 'p' to match the
        // original - Harmony binds patch arguments by name, not by type.
        [HarmonyPatch(typeof(AiActorController), "OnPathComplete")]
        private static class OnPathCompletePatch
        {
            private static void Postfix(AiActorController __instance, Path p)
            {
                BotNav.NotePathResult(__instance, p);
                RouteVariety.Reshape(__instance, p);
            }
        }

        // AiActorController.ExtrapolateLastSeenTargetPosition(float): clamp the chase lead.
        [HarmonyPatch(typeof(AiActorController), "ExtrapolateLastSeenTargetPosition")]
        private static class ExtrapolateLastSeenTargetPositionPatch
        {
            private static void Postfix(AiActorController __instance, ref Vector3 __result)
            {
                BotNav.ClampChaseDestination(__instance, ref __result);
            }
        }

        // AiActorController.StrafeTarget(): insert a pause between random-direction strafes.
        [HarmonyPatch(typeof(AiActorController), "StrafeTarget")]
        private static class StrafeTargetPatch
        {
            private static bool Prefix(AiActorController __instance)
            {
                return BotNav.ShouldStrafe(__instance);
            }

            private static void Postfix(AiActorController __instance)
            {
                BotNav.NoteStrafeStarted(__instance);
            }
        }

        // AiActorController.Velocity(): every movement policy is resolved here, once, in a
        // documented priority order. See BotDirector - this is the single seam the features no
        // longer each patch on their own.
        [HarmonyPatch(typeof(AiActorController), "Velocity")]
        private static class VelocityPatch
        {
            private static void Postfix(AiActorController __instance, int ___waypoint, ref Vector3 __result)
            {
                __result = BotDirector.Decide(__instance, __result, ___waypoint);
                float speed = Injuries.MoveScale(__instance.actor);
                if (speed < 1f)
                {
                    __result.x *= speed;
                    __result.z *= speed;
                }
            }
        }

        [HarmonyPatch(typeof(Actor), "UpdateMovement")]
        private static class ActorGaitPatch
        {
            private static void Postfix(Actor __instance)
            {
                BotNav.ApplyGaitAnimation(__instance);
            }
        }

        [HarmonyPatch(typeof(AiActorController), "UseSprintingAnimation")]
        private static class AiSprintPosePatch
        {
            private static void Postfix(AiActorController __instance, ref bool __result)
            {
                __result = BotNav.UseSprintPose(__instance, __result);
            }
        }

        [HarmonyPatch(typeof(AiActorController), "ChangeStance")]
        private static class AiChangeStancePatch
        {
            private static void Postfix(AiActorController __instance, Actor.Stance stance,
                                        ref bool __result)
            {
                __result = __result && BotNav.AllowStanceChange(__instance, stance);
            }
        }

        // AiActorController.IsMoving(): hasPath && !IsHalted(), which never looks at the velocity.
        // Actor.UpdateMovement drives the walk animation straight off this, so a bot held at zero
        // velocity by the director kept its path and played a walk cycle on the spot. A held bot is
        // not moving, and has to say so. The game also reads it for its own stance, but that crouch
        // is exactly the bobbing BotDirector.WantsCrouch suppresses.
        [HarmonyPatch(typeof(AiActorController), "IsMoving")]
        private static class IsMovingPatch
        {
            private static void Postfix(AiActorController __instance, ref bool __result)
            {
                if (Injuries.MovingToRescue(__instance)) { __result = true; }
                else if (__result && BotDirector.Holding(__instance))
                {
                    __result = false;
                }
            }
        }

        // AiActorController.UpdateSprintFlag(): sprint is a director decision too - the leader does
        // not sprint away from its squad, and nobody sprints into a firefight.
        [HarmonyPatch(typeof(AiActorController), "UpdateSprintFlag")]
        private static class UpdateSprintFlagPatch
        {
            private static void Postfix(AiActorController __instance, ref bool __result)
            {
                __result = BotDirector.AllowsSprint(__instance, __result);
            }
        }

        // Order.GetPriority(): the AI commander's adjustment from what its team has seen.
        [HarmonyPatch(typeof(Order), "GetPriority")]
        private static class OrderGetPriorityPatch
        {
            private static void Postfix(Order __instance, ref int __result)
            {
                __result += Tactics.PriorityBonus(__instance);
            }
        }

        // AiActorController.CancelPath(bool): allow the follow-up order through immediately.
        [HarmonyPatch(typeof(AiActorController), "CancelPath")]
        private static class CancelPathPatch
        {
            private static void Postfix(AiActorController __instance)
            {
                BotNav.OnPathCancelled(__instance);
            }
        }

        // AiActorController.SpawnAt: actor indices are reused, so clear stale nav state.
        [HarmonyPatch(typeof(AiActorController), "SpawnAt")]
        private static class SpawnAtPatch
        {
            private static void Postfix(AiActorController __instance)
            {
                BotNav.OnSpawn(__instance);
                RouteVariety.OnSpawn(__instance);
                RagdollStance.OnSpawn(__instance.actor);
                Suppression.OnSpawn(__instance);
                Milsim.OnSpawn(__instance);
                BotDirector.OnSpawn(__instance);

                // The game's SpawnAt resets a dozen fields and not isDefaultMovementOverridden, so a
                // bot stranded by a rally that did not finish would stay frozen through every
                // respawn. A fresh spawn is never mid-rally.
                Lltb.OnBotSpawned(__instance);
            }
        }

        // Actor.FinishGettingUp: the ragdoll is over and fallenOver has just been cleared. Put
        // a crouched or prone actor back into the stance it fell in.
        [HarmonyPatch(typeof(Actor), "FinishGettingUp")]
        private static class FinishGettingUpPatch
        {
            private static void Postfix(Actor __instance)
            {
                RagdollStance.OnFinishedGettingUp(__instance);
            }
        }

        // AiActorController.Crouch/Prone: pin the restored stance for a moment. The AI
        // re-decides its stance every frame, so without this it would stand up on the frame
        // after the get-up and the restore would never be visible.
        [HarmonyPatch(typeof(AiActorController), "Crouch")]
        private static class AiCrouchPatch
        {
            private static void Postfix(AiActorController __instance, ref bool __result)
            {
                Actor.Stance held;
                if (RagdollStance.TryGetHeldStance(__instance, out held))
                {
                    __result = held == Actor.Stance.Crouch;
                    return;
                }

                // Vanilla drops an alert bot to a knee the moment its path is gone for a frame,
                // or while it is taking fire, which is the bobbing this policy removes. Suppression,
                // a fire team hold and a manoeuvre still put a bot down, and cover is kept.
                __result = BotDirector.WantsCrouch(__instance, __result);
            }
        }

        [HarmonyPatch(typeof(AiActorController), "Prone")]
        private static class AiPronePatch
        {
            private static void Postfix(AiActorController __instance, ref bool __result)
            {
                Actor.Stance held;
                if (RagdollStance.TryGetHeldStance(__instance, out held))
                {
                    __result = held == Actor.Stance.Prone;
                }
            }
        }

        // GameModeBase.SpawnActorListDeferred: the player's spawn is handled here by vanilla.
        // Remove the player from the list and hold their deploy until a full fire team has been
        // reserved; the reserved bots are held out of the waves too until then.
        [HarmonyPatch(typeof(GameModeBase), "SpawnActorListDeferred")]
        private static class SpawnActorListDeferredPatch
        {
            private static bool Prefix(GameModeBase __instance, List<Actor> actorsToSpawn, int team)
            {
                Lltb.HoldPlayerSpawn(__instance, actorsToSpawn, team);
                return true;
            }
        }

        [HarmonyPatch(typeof(AiActorController), "GenerateCarInput")]
        private static class PlayerPickupCarPatch
        {
            private static void Postfix(AiActorController __instance, ref Vector2 __result)
            {
                if (!Lltb.WaitingForPlayer(__instance)) { return; }
                var vehicle = __instance.actor.seat.vehicle;
                __result = new Vector2(0f, -Mathf.Clamp(vehicle.LocalVelocity().z, -1f, 1f));
            }
        }

        [HarmonyPatch(typeof(AiActorController), "GenerateHelicopterInput")]
        private static class PlayerPickupHelicopterPatch
        {
            private static void Postfix(AiActorController __instance, ref Vector4 __result)
            {
                if (Lltb.WaitingForPlayer(__instance) && !__instance.actor.seat.vehicle.IsAirborne())
                {
                    __result = new Vector4(0f, -1f, 0f, 0f);
                }
            }
        }

        [HarmonyPatch(typeof(AiActorController), "ShouldLandHelicopter")]
        private static class PlayerPickupLandingPatch
        {
            private static void Postfix(AiActorController __instance, ref Vector3 landingPosition, ref bool __result)
            {
                if (!Lltb.WaitingForPlayer(__instance) || !__instance.actor.seat.vehicle.IsAirborne()) { return; }
                landingPosition = LocalPlayer.actor.Position();
                __result = true;
            }
        }

        // Moving bots normally overwrite LookAt with their path direction during Update.
        // Apply the shared cue with the same turn smoothing after native movement and detection.
        [HarmonyPatch(typeof(AiActorController), "Update")]
        private static class SharedContactLookPatch
        {
            private static void Prefix(Quaternion ___lookRotation, out Quaternion __state)
            {
                __state = ___lookRotation;
            }

            private static void Postfix(AiActorController __instance, Transform ___overrideLookTarget,
                ref Quaternion ___lookRotation, Quaternion __state)
            {
                Vector3 position;
                if (___overrideLookTarget != null || __instance.HasSpottedTarget() ||
                    (!Lltb.TryGetSupportLane(__instance, out position) &&
                     !SquadPerception.TryGetLookCue(__instance, out position))) { return; }
                Vector3 direction = position - __instance.actor.CenterPosition();
                if (direction.sqrMagnitude < 0.0001f) { return; }
                Quaternion desired = Quaternion.LookRotation(direction);
                Quaternion turn = SMath.DampSlerp(__state, desired, 0.005f, Time.deltaTime);
                ___lookRotation = Quaternion.RotateTowards(turn, desired, 5f * Time.deltaTime);
            }
        }

        // Actor.SpawnAt: the player has actually appeared. Build the fire team and pick the
        // role from the loadout that was just equipped. The prefix redirects a respawning
        // squadmate to the player's capture point.
        [HarmonyPatch(typeof(Actor), "SpawnAt")]
        private static class ActorSpawnAtPatch
        {
            private static void Prefix(Actor __instance, ref Vector3 position)
            {
                Lltb.RedirectSquadSpawn(__instance, ref position);
            }

            private static void Postfix(Actor __instance)
            {
                SquadPerception.Forget(__instance);
                Stamina.OnSpawn(__instance);
                Injuries.Forget(__instance);
                Lltb.OnActorSpawned(__instance);
                NerveSystem.OnPlayerSpawned(__instance);
                Suppression.OnPlayerSpawn(__instance);
                LoadoutKit.Apply(__instance);
                BotKit.OnSpawn(__instance);
            }
        }

        // Squad.AddMember: the player's squad is capped at the configured fire-team size.
        [HarmonyPatch(typeof(Squad), "AddMember")]
        private static class SquadAddMemberPatch
        {
            private static bool Prefix(Squad __instance, ActorController a)
            {
                return Lltb.AllowSquadMember(__instance, a);
            }
        }

        // Squad.DropMember: when the fire team's leader is killed the game hands command to
        // members[0], which is always a bot - the mod put the AI leader at the front of that list,
        // and the player joins their own squad last. The squad elects instead, and the player is a
        // candidate. Runs after the game has re-pointed leader and re-issued its order, so the
        // election replaces that choice rather than racing it.
        [HarmonyPatch(typeof(Squad), "DropMember")]
        private static class SquadDropMemberPatch
        {
            private static void Prefix(Squad __instance, ActorController a)
            {
                Lltb.BeforeStatusMemberDropped(__instance, a);
            }

            private static void Postfix(Squad __instance, ActorController a)
            {
                Lltb.OnMemberDropped(__instance, a);
            }
        }

        [HarmonyPatch(typeof(StrategyUi), "ShowPointDropdown")]
        private static class CommanderMapDropdownPatch
        {
            private static void Postfix(StrategyUi __instance, Vector3 ___clickedWorldPoint)
            {
                SquadMap.ShowPositionOrders(__instance, ___clickedWorldPoint);
            }
        }

        [HarmonyPatch]
        private static class PlayerSquadOrderPatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(FpsActorController), "SquadOrderGoto");
                yield return AccessTools.Method(typeof(FpsActorController), "SquadOrderAttack");
                yield return AccessTools.Method(typeof(FpsActorController), "SquadOrderRegroup");
                yield return AccessTools.Method(typeof(FpsActorController), "SquadOrderEnterVehicle");
                yield return AccessTools.Method(typeof(FpsActorController), "SquadOrderCommandeerVehicle");
                yield return AccessTools.Method(typeof(FpsActorController), "SquadOrderExitVehicle");
            }

            private static void Prefix(MethodBase __originalMethod, object[] __args)
            {
                Lltb.BeforePlayerOrder(__originalMethod.Name, __args);
            }
        }

        [HarmonyPatch(typeof(FpsActorController), "SquadOrderDefend")]
        private static class PlayerDefendOrderPatch
        {
            private static bool Prefix(SpawnPoint point)
            {
                if (Lltb.AssignDefense(point)) { return false; }
                Lltb.BeforePlayerOrder("SquadOrderDefend", new object[] { point });
                return true;
            }
        }

        [HarmonyPatch(typeof(Squad), "PlayerOrderMoveTo")]
        private static class PlayerMovePathPatch
        {
            private static void Prefix(Squad __instance)
            {
                Lltb.BeforePlayerMove(__instance);
            }
        }

        // Squad.AssignOrder / EnterVehicle / ExitVehicle: an AI leading the player's squad says
        // its commands in the chat box.
        [HarmonyPatch(typeof(Squad), "AssignOrder")]
        private static class SquadAssignOrderPatch
        {
            private static void Postfix(Squad __instance, Order order)
            {
                Lltb.OnSquadOrder(__instance, order);
                Platoon.OnSquadOrder(__instance, order);
                Tactics.OnSquadOrder(__instance, order);
            }
        }

        [HarmonyPatch(typeof(Squad), "CompletingOrderStandingStill")]
        private static class SquadManeuverStandStillPatch
        {
            private static bool Prefix(Squad __instance, ref bool __result)
            {
                if (!Tactics.Maneuvering(__instance)) { return true; }
                __result = true;
                return false;
            }
        }

        // Squad.RequestNewOrder: a squad that is only waiting - for the player to mount up, for the
        // lift, for a door - has no leader path, and vanilla reads that after three seconds as "give
        // it another job". That re-tasks it every few seconds and can land it on the other side of
        // the map, so it holds the objective it was given for a while instead.
        [HarmonyPatch(typeof(Squad), "RequestNewOrder")]
        private static class SquadRequestNewOrderPatch
        {
            private static bool Prefix(Squad __instance)
            {
                return Tactics.AllowRequestNewOrder(__instance);
            }
        }

        // Squad.CanReachSpawnPoint: a land point's vehicle filter says a boat cannot get there, and
        // CarryOutOrder reads that as "get out" - into the sea, abandoning the boat. A point with a
        // landing zone is reachable by boat, and MoveToSpawnPoint already sails it ashore.
        [HarmonyPatch(typeof(Squad), "CanReachSpawnPoint")]
        private static class SquadCanReachSpawnPointPatch
        {
            private static void Postfix(Squad __instance, SpawnPoint target, ref bool __result)
            {
                if (!__result)
                {
                    __result = Tactics.ReachesByBoat(__instance, target);
                }
            }
        }

        // Squad.EnterVehicle: an AI-led fire team only mounts a vehicle that seats all of it, and
        // the leader says where it is. Refusing drops the claim and the team goes on foot.
        [HarmonyPatch(typeof(Squad), "EnterVehicle")]
        private static class SquadEnterVehiclePatch
        {
            private static bool Prefix(Squad __instance, Vehicle vehicle)
            {
                return Lltb.AllowSquadVehicle(__instance, vehicle);
            }
        }

        // Squad.SplitSquad: a full squad vehicle would split the unseated members - possibly the
        // player - off the fire team. The team dismounts together instead.
        [HarmonyPatch(typeof(Squad), "SplitSquad")]
        private static class SquadSplitSquadPatch
        {
            private static bool Prefix(Squad __instance, ref Squad __result)
            {
                if (Lltb.AllowSquadSplit(__instance))
                {
                    return true;
                }

                __result = null;
                return false;
            }
        }

        [HarmonyPatch(typeof(Squad), "ExitVehicle")]
        private static class SquadExitVehiclePatch
        {
            private static bool Prefix(Squad __instance)
            {
                return Lltb.AllowSquadExit(__instance);
            }

            private static void Postfix(Squad __instance)
            {
                Lltb.OnSquadExitVehicle(__instance);
            }
        }

        // Actor.EnterSeat: the player's own squadmates hold the passenger seats, and a vehicle that
        // forbids player seat swaps then leaves the driver's seat as the only one they can take.
        [HarmonyPatch(typeof(Actor), "EnterSeat")]
        private static class ActorEnterSeatPatch
        {
            private static void Prefix(Actor __instance, Seat seat, bool kickOutOccupant)
            {
                Lltb.TakeSeatFromSquadmate(__instance, seat, kickOutOccupant);
            }
        }

        // Vehicle.KickOutSquad: FpsActorController.StartSeated takes the player's squad over the
        // vehicle it is sitting in on every seat entry, a seat change included, and that kicks the
        // claiming squad out. When the claim is the player's own AI-led fire team, the team bails out
        // of its own vehicle ("Everybody out!") and PlayerOrderEnterVehicle sends it straight back.
        [HarmonyPatch(typeof(Vehicle), "KickOutSquad")]
        private static class VehicleKickOutSquadPatch
        {
            private static bool Prefix(Vehicle __instance, bool allowKickingPlayerSquad)
            {
                return Lltb.AllowKickOutSquad(__instance, allowKickingPlayerSquad);
            }
        }

        // Actor.Die: a dead bot's kit is left where it fell, which is where the player's usable
        // weapons come from once a match is under way.
        [HarmonyPatch(typeof(Actor), "Die")]
        private static class ActorDiePatch
        {
            // The kit has to be read before the game's own death routine, which drops all five slots
            // and destroys the weapons; a postfix would find nothing but destroyed components. A
            // silent kill is the game removing a bot from play, not a death, and leaves nothing.
            private static void Prefix(Actor __instance, bool isSilentKill, out Inventory.DeathDrop __state)
            {
                __state = Inventory.CaptureDeath(__instance, isSilentKill);
            }

            // Laid on the ground after the actor has left its vehicle, so a bot killed in a seat does
            // not drop its rifle inside the hull.
            private static void Postfix(Actor __instance, bool isSilentKill, Inventory.DeathDrop __state)
            {
                Inventory.DropBackpackOnDeath(__instance, isSilentKill);
                Inventory.SpawnDeathDrop(__instance, __state);
            }
        }

        [HarmonyPatch(typeof(Weapon), "Shoot")]
        private static class ConsumeEquippedItemPatch
        {
            private static void Postfix(Weapon __instance, bool __result)
            {
                if (__result) { Inventory.OnWeaponUsed(__instance); }
            }
        }

        [HarmonyPatch(typeof(FpsActorController), "TogglePauseMenuInput")]
        private static class TacticalMenuPausePatch
        {
            private static bool Prefix(ref bool __result)
            {
                if (AheadsInputSection.BlocksPause || BlocksLoadoutDismiss() ||
                    (AheadsInput.Pressed(AheadsInput.Action.Dismiss) &&
                    HudLayers.NativeScreen == HudScreen.Gameplay &&
                    (Inventory.CancelBackpackFromPause() || Lltb.CancelCommandMenuFromPause() || FieldMap.Cancel())))
                {
                    __result = false;
                    return false;
                }
                return true;
            }

            // The bag editor is on the loadout screen, where the game does not shield the pause key.
            private static bool BlocksLoadoutDismiss()
            {
                return AheadsInput.Pressed(AheadsInput.Action.Dismiss) &&
                    (LoadoutKit.EditorOpen || LoadoutKit.ClosedThisFrame);
            }
        }

        [HarmonyPatch(typeof(IngameUI), "ShowUI")]
        private static class GameplayHudVisibilityPatch
        {
            private static void Postfix(ref bool __result)
            {
                if (__result && Inventory.BackpackOpen && HudLayers.Foreground == HudScreen.Inventory)
                {
                    __result = false;
                }
            }
        }

        // Read inventory input before the game interprets the scroll wheel or equipment shortcuts.
        [HarmonyPatch(typeof(FpsActorController), "UpdateInput")]
        private static class InventoryInputPatch
        {
            private static bool Prefix(FpsActorController __instance)
            {
                if (__instance != LocalPlayer.controller) { return true; }
                try
                {
                    Inventory.Poll();
                }
                catch (Exception e)
                {
                    MissionGunnerPlugin.Log.LogWarning("inventory: " + e.Message);
                }
                return !Inventory.BackpackOpen && !Inventory.BackpackClosedThisFrame;
            }
        }

        [HarmonyPatch(typeof(Vehicle), "OccupantLeft")]
        private static class VehicleOccupantLeftPatch
        {
            private static void Prefix(Vehicle __instance, Seat seat, Actor leaver)
            {
                VehicleTeamKillProtection.RememberDriver(__instance, seat, leaver);
            }
        }

        [HarmonyPatch(typeof(Hitbox), "VehicleHit")]
        private static class HitboxVehicleHitPatch
        {
            private static bool Prefix(Hitbox __instance, Vehicle vehicle, ref bool __result)
            {
                if (!VehicleTeamKillProtection.IsFriendlyRam(vehicle, __instance.parent as Actor))
                {
                    return true;
                }

                __result = false;
                return false;
            }
        }

        [HarmonyPatch(typeof(Vehicle), "OnCollisionEnter")]
        private static class VehicleCollisionPatch
        {
            private static bool Prefix(Vehicle __instance, Collision c)
            {
                return !VehicleTeamKillProtection.IsFriendlyCrash(__instance, c.collider);
            }
        }

        // Actor.Damage: an AI squadmate that is hit reports the shooter. This is what gives a
        // "taking fire" callout a real range when the shooter is known. The player's own hits are
        // also the only thing that shakes the camera.
        [HarmonyPatch(typeof(Actor), "Damage")]
        private static class ActorDamagePatch
        {
            private static void Postfix(Actor __instance, DamageInfo info)
            {
                CalloutContext.OnDamage(__instance, info);
                Lltb.OnActorDamaged(__instance, info);
                Fx.OnPlayerDamaged(__instance, info);
            }
        }

        // Projectile.Update: the callout context observes movement. The stock flyby after Travel
        // also needs to know which round produced it.
        [HarmonyPatch(typeof(Projectile), "Update")]
        private static class ProjectileUpdatePatch
        {
            private struct Movement
            {
                internal Projectile Previous;
                internal Vector3 From;
            }

            [ThreadStatic]
            internal static Projectile Current;

            private static void Prefix(Projectile __instance, out Movement __state)
            {
                __state = new Movement
                {
                    Previous = Current,
                    From = Lltb.On && __instance != null ? __instance.transform.position : Vector3.zero
                };
                Current = __instance;
            }

            private static void Postfix(Projectile __instance, Movement __state)
            {
                if (!Lltb.On || __instance == null)
                {
                    return;
                }

                Vector3 at = __instance.transform.position;
                CalloutContext.OnProjectileMoved(__instance, __state.From, at);
            }

            private static void Finalizer(Movement __state)
            {
                Current = __state.Previous;
            }
        }

        // Travel also runs for the last step of a round. Preserve the collision point before Hit
        // can return the object to the pool, since a stopped round never moves its transform there.
        [HarmonyPatch(typeof(Projectile), "Travel")]
        private static class ProjectileTravelPatch
        {
            private struct Flight
            {
                internal Projectile Projectile;
                internal Suppression.Shot Shot;
                internal Vector3 From;
                internal Vector3 Hit;
                internal bool HasHit;
            }

            [ThreadStatic]
            private static Flight _flight;

            internal static Suppression.Shot CurrentShot()
            {
                return _flight.Shot ?? Suppression.TrackedShot(ProjectileUpdatePatch.Current);
            }

            private static void Prefix(Projectile __instance, out Flight __state)
            {
                __state = _flight;
                _flight = default(Flight);
                var shot = Suppression.TrackShot(__instance);
                if (shot != null)
                {
                    _flight.Projectile = __instance;
                    _flight.Shot = shot;
                    _flight.From = __instance.transform.position;
                }
            }

            internal static void NoteHit(Projectile projectile, Vector3 point)
            {
                if (ReferenceEquals(_flight.Projectile, projectile))
                {
                    _flight.Hit = point;
                    _flight.HasHit = true;
                }
            }

            private static void Postfix(Projectile __instance, bool __result, Flight __state)
            {
                var flight = _flight;
                _flight = __state;
                if (flight.Shot != null && (__result || flight.HasHit))
                {
                    Vector3 to = __result ? __instance.transform.position : flight.Hit;
                    Suppression.OnShotTravelled(flight.Shot, flight.From, to, !__result);
                }
            }

            private static void Finalizer(Exception __exception, Flight __state)
            {
                if (__exception != null) { _flight = __state; }
            }
        }

        [HarmonyPatch(typeof(FpsActorController), "BulletFlyby")]
        private static class BulletFlybyPatch
        {
            private static bool Prefix(FpsActorController __instance)
            {
                return __instance != LocalPlayer.controller || !Suppression.On ||
                    Suppression.AllowStockFlyby(ProjectileTravelPatch.CurrentShot());
            }
        }

        // Weapon.GetCurrentSpreadMagnitude: the only per-shot error the AI has is the weapon's own
        // spread, so it is the honest lever for a bot that is keeping its head down. A suppressed
        // bot fires blind over its cover instead of aiming. The player is never touched.
        [HarmonyPatch(typeof(Weapon), "GetCurrentSpreadMagnitude")]
        private static class SuppressedAiSpreadPatch
        {
            private static void Postfix(Weapon __instance, ref float __result)
            {
                if (!Suppression.On || __instance == null || __instance.user == null ||
                    !__instance.user.aiControlled)
                {
                    return;
                }

                float shaken = Suppression.Shaken(__instance.user.controller as AiActorController);
                if (shaken > 0f) { __result *= SuppressionResponse.ShakenSpread(shaken); }
            }
        }

        // ActorManager.Explode(ExplosionInfo, bool): the single funnel every blast goes through,
        // grenades, rockets and vehicle explosions alike. The prefix runs before the blast's damage,
        // so the still that is burned in is the frame the blast landed on.
        [HarmonyPatch(typeof(ActorManager), "Explode", new Type[] { typeof(ExplosionInfo), typeof(bool) })]
        private static class ExplodePatch
        {
            private static void Prefix(ExplosionInfo info)
            {
                CalloutContext.OnExplosion(info);
                Suppression.OnExplosion(info);
            }
        }

        // Projectile.ProjectileRaycast: the projectile's own line-of-sight test, and the single place
        // the game decides a round has met something. Turning the result back into "nothing there"
        // makes Travel move the round its whole step, which carries it through the surface - no extra
        // raycast per frame, and the round is still a round on the far side.
        [HarmonyPatch(typeof(Projectile), "ProjectileRaycast")]
        private static class ProjectileRaycastPatch
        {
            private static void Postfix(Projectile __instance, Ray ray, float distance,
                                        ref RaycastHit hitInfo, ref bool __result)
            {
                if (__result && Penetration.Pierces(__instance, ray, distance, hitInfo))
                {
                    __result = false;
                }
                if (__result)
                {
                    ProjectileTravelPatch.NoteHit(__instance, hitInfo.point);
                }
            }
        }

        // Projectile.Damage / BalanceDamage: a round that has crossed a wall does less than a round
        // that has not. The scale is per projectile, because the configuration is shared by every
        // round of that weapon and must never be written to.
        [HarmonyPatch(typeof(Projectile), "Damage")]
        private static class ProjectileDamagePatch
        {
            private static void Postfix(Projectile __instance, ref float __result)
            {
                __result *= Penetration.Scale(__instance);
            }
        }

        [HarmonyPatch(typeof(Projectile), "BalanceDamage")]
        private static class ProjectileBalanceDamagePatch
        {
            private static void Postfix(Projectile __instance, ref float __result)
            {
                __result *= Penetration.Scale(__instance);
            }
        }

        // A projectile is a pooled object, so its penetration state has to be cleared when it is
        // fired again as well as when it is put back: an id that has been through a wall once is the
        // same id the next round out of that pool uses.
        [HarmonyPatch(typeof(Projectile), "StartTravelling")]
        private static class ProjectileStartTravellingPatch
        {
            private static void Postfix(Projectile __instance)
            {
                Penetration.OnStartTravelling(__instance);
                Suppression.ForgetShot(__instance);
            }
        }

        [HarmonyPatch(typeof(Projectile), "OnReturnedToPool")]
        private static class ProjectileReturnedToPoolPatch
        {
            private static void Postfix(Projectile __instance)
            {
                Penetration.OnReturnedToPool(__instance);
                Suppression.ForgetShot(__instance);
            }
        }
    }
}
