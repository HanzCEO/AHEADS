using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using MapMagic;
using MapMagicDemo;
using Pathfinding;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MissionGunner
{
    /// <summary>
    /// Mission Gunner - feature 1: full-render vegetation.
    ///
    /// Ravenfield decides every vegetation level of detail the same way for all machines:
    ///   * <see cref="Options.Apply"/> shrinks Terrain.detailObjectDistance (grass) and can zero it,
    ///     and only ever raises TerrainQuality basemap distance at the top setting.
    ///   * A MapMagic scene root (<see cref="LodDisable"/>) walks every spawned tree/bush and
    ///     disables its LODGroup once the camera is further away than maxDist.
    ///   * Unity's own terrain tree pipeline switches to billboards past treeBillboardDistance.
    ///
    /// This plugin forces the far/cheap stages off so trees and ground cover keep their full
    /// resolution look at any range.
    /// </summary>
    [BepInPlugin(Guid, "Mission Gunner", Version)]
    public sealed class MissionGunnerPlugin : BaseUnityPlugin
    {
        public const string Guid = "local.missiongunner";
        public const string Version = "0.2.0";

        internal static ManualLogSource Log;

        private const float FarDistance = 1e6f;

        internal static ConfigEntry<bool> EnableFullVegetationRender;
        internal static ConfigEntry<float> GrassDistance;
        internal static ConfigEntry<float> VegetationDistance;
        internal static ConfigEntry<float> TreeDistance;
        internal static ConfigEntry<bool> KeepTreeLodGroups;
        internal static ConfigEntry<int> TreeLodGroupDistance;

        private readonly Harmony _harmony = new Harmony(Guid);

        private void Awake()
        {
            Log = Logger;

            EnableFullVegetationRender = Config.Bind(
                "Vegetation", "Full vegetation render", true,
                "Master switch. Keeps trees and ground cover at full resolution at any range " +
                "instead of switching to billboards / LOD levels / culled grass.");

            GrassDistance = Config.Bind(
                "Vegetation", "Grass distance", 3000f,
                new ConfigDescription(
                    "How far grass and other terrain details stay drawn, in metres. " +
                    "Ravenfield's own 'Vegetation draw distance' option is ignored while this plugin is active.",
                    new AcceptableValueRange<float>(100f, 20000f)));

            VegetationDistance = Config.Bind(
                "Vegetation", "Vegetation distance", 20000f,
                new ConfigDescription(
                    "How far spawned vegetation objects (bushes, rocks, foliage) stay rendered, in metres.",
                    new AcceptableValueRange<float>(100f, 20000f)));

            TreeDistance = Config.Bind(
                "Vegetation", "Tree distance", 20000f,
                new ConfigDescription(
                    "How far trees stay drawn, in metres. Raised well past the map size so the Unity " +
                    "billboard swap never reaches the camera.",
                    new AcceptableValueRange<float>(100f, 20000f)));

            KeepTreeLodGroups = Config.Bind(
                "Vegetation", "Keep tree LOD groups", false,
                "Keeps distance-based LOD switching. Leave this OFF for no LODs: every vegetation " +
                "object is forced to its highest detail LOD permanently. Turning it on is a " +
                "performance trade - trees still pop to low detail with distance.");

            TreeLodGroupDistance = Config.Bind(
                "Vegetation", "Tree LOD group distance", 6000,
                new ConfigDescription(
                    "Only used when 'Keep tree LOD groups' is on: LODGroups are kept enabled within this range.",
                    new AcceptableValueRange<int>(100, 20000)));

            Tree.LodBias = Config.Bind(
                "Trees", "LOD bias multiplier", 100f,
                new ConfigDescription(
                    "Scales Unity's terrain-tree LOD transition distance. 1 is vanilla; higher keeps " +
                    "trees on their high-detail mesh much further away. This is the setting that " +
                    "actually removes tree LOD popping.",
                    new AcceptableValueRange<float>(1f, 1000f)));

            Tree.MaxFullLodCount = Config.Bind(
                "Trees", "Max full LOD count", 200000,
                new ConfigDescription(
                    "Hard cap on how many trees per terrain may use full detail. Vanilla ships 150, " +
                    "so everything past that collapses to the cheapest mesh regardless of distance.",
                    new AcceptableValueRange<int>(150, 2000000)));

            Tree.Diagnostic = Config.Bind(
                "Trees", "Log diagnostics", true,
                "Writes the resulting terrain tree settings and tree counts to the BepInEx log.");

            Concealment.Enabled = Config.Bind(
                "Concealment", "Enabled", true,
                "Master switch for foliage concealment. When on, foliage blocks bot sight of the " +
                "player, and bots cannot acquire the player through it.");

            Concealment.RequiresCoverage = Config.Bind(
                "Concealment", "Require full cover", true,
                "On: foliage only conceals when the line between the bot's eyes and the player's " +
                "body actually passes through a canopy. Off: standing inside any canopy is enough, " +
                "even if the bot has an angle past the leaves.");

            Concealment.MemorySeconds = Config.Bind(
                "Concealment", "Sight memory (seconds)", 10f,
                new ConfigDescription(
                    "How long a bot keeps hunting the player after losing sight of them, instead of " +
                    "instantly forgetting. This is what makes entering a bush while already spotted " +
                    "still get you shot at. 0 turns it into instant-forget.",
                    new AcceptableValueRange<float>(0f, 120f)));

            Concealment.Diagnostic = Config.Bind(
                "Concealment", "Log diagnostics", false,
                "Writes concealment setup and per-detection results to the BepInEx log.");

            BotNav.Enabled = Config.Bind(
                "Bot navigation", "Enabled", true,
                "Master switch for the navigation stabiliser. Stops bots re-issuing paths every " +
                "frame, chasing a moving last-seen position, and zig-zagging in close combat.");

            BotNav.PathCooldown = Config.Bind(
                "Bot navigation", "Path request cooldown", 0.35f,
                new ConfigDescription(
                    "Minimum seconds between new A* path requests from the same bot. Stops the " +
                    "per-frame repath loops that make bots twitch on the spot. 0 disables the limit.",
                    new AcceptableValueRange<float>(0f, 2f)));

            BotNav.RepathDeadzone = Config.Bind(
                "Bot navigation", "Repath deadzone", 3f,
                new ConfigDescription(
                    "A destination this close to the previous one counts as the same order. Requests " +
                    "inside this radius are held off for the cooldown instead of starting a new path.",
                    new AcceptableValueRange<float>(0.5f, 20f)));

            BotNav.FailedPathBackoff = Config.Bind(
                "Bot navigation", "Failed path backoff", 1f,
                new ConfigDescription(
                    "After A* fails to find a path, the bot waits this long before asking again. " +
                    "Without it, an unreachable patrol or order destination causes a path request " +
                    "every single frame.",
                    new AcceptableValueRange<float>(0f, 10f)));

            BotNav.ChaseLeadLimit = Config.Bind(
                "Bot navigation", "Chase lead limit", 4f,
                new ConfigDescription(
                    "Maximum metres a bot may extrapolate the last-seen position forward when " +
                    "chasing a target it cannot currently see. Vanilla projects the target's last " +
                    "velocity several seconds ahead, so the destination keeps sliding and the bot " +
                    "repaths constantly. 0 sends it to the exact last-seen spot.",
                    new AcceptableValueRange<float>(0f, 30f)));

            BotNav.StrafeCooldown = Config.Bind(
                "Bot navigation", "Strafe cooldown", 1f,
                new ConfigDescription(
                    "Seconds a bot waits after finishing a combat strafe before it may start another. " +
                    "Vanilla starts a new random-direction strafe immediately, which produces the " +
                    "close-range back-and-forth shuffle.",
                    new AcceptableValueRange<float>(0f, 6f)));

            BotNav.TurnRate = Config.Bind(
                "Bot navigation", "Movement turn rate", 720f,
                new ConfigDescription(
                    "Maximum degrees per second an infantry bot's movement direction may turn. " +
                    "Vanilla points straight at the current waypoint and snaps direction at every " +
                    "corner. Lower is smoother but cuts corners more; 0 disables smoothing.",
                    new AcceptableValueRange<float>(0f, 3600f)));

            BotNav.Diagnostic = Config.Bind(
                "Bot navigation", "Log diagnostics", false,
                "Writes detected path storms, repeated direction reversals and stuck bots to the " +
                "BepInEx log. Useful for finding a specific map or order that still misbehaves.");

            Logger.LogInfo("Mission Gunner loaded.");

            // PatchAll(Type) only scans that type's nested types, and it silently found none of this
            // assembly's patch classes. The assembly-wide overload locates them by their
            // [HarmonyPatch] attributes instead. Do not go back to the overload taking a Type.
            _harmony.PatchAll();

            int patchedCount = 0;
            foreach (var method in _harmony.GetPatchedMethods())
            {
                patchedCount++;
                Logger.LogInfo("patched " + method.DeclaringType.Name + "." + method.Name);
            }

            if (patchedCount == 0)
            {
                Logger.LogError("no patches applied - the mod will not do anything");
            }

            SceneManager.sceneLoaded += OnSceneLoaded;
        }

        private void OnDestroy()
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
            _harmony.UnpatchSelf();
        }

        private static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            // Bot sight memory must not survive into a new level.
            Concealment.ResetSight();

            // Per-bot path throttle and smoothing state is keyed by actor index, which is reused.
            BotNav.Reset();

            // Terrain/MapMagic sets its own values while the level builds, so re-apply once it settles.
            TerrainApplier.RequestReapply();
        }

        /// <summary>Runs after the game finishes its own vegetation setup.</summary>
        internal static void ApplyToLoadedScene()
        {
            if (!EnableFullVegetationRender.Value)
            {
                return;
            }

            TerrainApplier.ApplyAll(false);

            var scene = SceneManager.GetActiveScene();
            if (!scene.IsValid())
            {
                return;
            }

            var rootObjects = scene.GetRootGameObjects();
            for (int i = 0; i < rootObjects.Length; i++)
            {
                var lodDisable = rootObjects[i].GetComponentInChildren<LodDisable>(true);
                if (lodDisable != null)
                {
                    ConfigureLodDisable(lodDisable);
                }
            }

            // Trees may only appear after the terrain does, and they are handled per prefab.
            var terrains = UnityEngine.Object.FindObjectsOfType<Terrain>();
            for (int i = 0; i < terrains.Length; i++)
            {
                TerrainApplier.FixTreePrefabs(terrains[i]);
            }

            TerrainApplier.ResetDiagnostics();
            TerrainApplier.ApplyAll(true);

            SweepLodGroups();
        }

        /// <summary>
        /// Rate-limited sweep for the per-frame patches. MapMagic streams vegetation in over several
        /// seconds, so a sweep every couple of seconds is plenty and avoids rebuilding the whole
        /// scene every frame.
        /// </summary>
        private static void SweepLodGroupsThrottled()
        {
            if (Time.time < _nextSweep)
            {
                return;
            }

            _nextSweep = Time.time + 2f;
            SweepLodGroups();
        }

        private static float _nextSweep;

        /// <summary>
        /// Independent of any MapMagic layout: walks the whole scene and forces every LODGroup
        /// outside the Terrain component hierarchy to its highest detail.
        /// </summary>
        private static void SweepLodGroups()
        {
            if (KeepTreeLodGroups.Value)
            {
                return;
            }

            var groups = UnityEngine.Object.FindObjectsOfType<LODGroup>();
            int affected = 0;

            for (int i = 0; i < groups.Length; i++)
            {
                var group = groups[i];
                if (group == null)
                {
                    continue;
                }

                group.ForceLOD(0);
                group.enabled = true;
                affected++;
            }

            MissionGunnerPlugin.Log.LogInfo("swept " + affected + " LODGroups to full detail");

            Concealment.RebuildCovers();
        }

        private static void ConfigureLodDisable(LodDisable lodDisable)
        {
            // LodDisable disables LODGroups past maxDist, and a disabled group draws every LOD level
            // at once. The sweep needs the groups left enabled, so push this far out of reach.
            if (KeepTreeLodGroups.Value)
            {
                lodDisable.maxDist = Mathf.Max(VegetationDistance.Value, TreeLodGroupDistance.Value);
            }
            else
            {
                lodDisable.maxDist = FarDistance;
            }
        }


    /// <summary>
    /// Feature 2: foliage conceals the player from bots.
    ///
    /// Every bush and tree on these maps is an ordinary GameObject carrying a LODGroup, spawned by
    /// MapMagic's object output. They are *not* terrain trees (the terrain reports zero tree
    /// instances) and they are *not* terrain detail objects either (the terrain reports a 0x0 detail
    /// layer and no detail prototypes), so neither the terrain tree pipeline nor the detail renderer
    /// knows they exist. Physics only sees a trunk mesh plus a small "Vis Occluder" capsule at the
    /// trunk, which is why a raycast never detects standing inside a bush - the canopy is nowhere
    /// near that capsule.
    ///
    /// The only accurate description of the foliage is therefore the mesh itself. Each LODGroup's
    /// level-0 renderers are encapsulated into one box, and that box is the cover volume. A player
    /// inside a box is concealed, and (with 'Require full cover') a box lying across the line of
    /// sight conceals them too.
    ///
    /// Concealment only ever applies to the player. A bot that saw the player go into cover keeps
    /// them as a target and keeps firing at the last place it actually saw them, for
    /// <see cref="MemorySeconds"/> - so hiding is not an instant escape, but it does stop new bots
    /// acquiring you.
    /// </summary>
    internal static class Concealment
    {
        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<bool> RequiresCoverage;
        internal static ConfigEntry<float> MemorySeconds;
        internal static ConfigEntry<bool> Diagnostic;

        /// <summary>One piece of foliage, as an axis-aligned box around its highest-detail mesh.</summary>
        private struct Cover
        {
            internal Vector3 Center;
            internal Vector3 Half;
        }

        private static readonly List<Cover> Covers = new List<Cover>();

        /// <summary>Bot actor index -> the last moment it genuinely saw the player.</summary>
        private static readonly Dictionary<int, float> LastSeen = new Dictionary<int, float>();

        private static int _loggedBlocks;
        private static int _loggedCovers;

        /// <summary>
        /// Rebuilds the cover boxes. Called after each vegetation sweep, because MapMagic streams
        /// chunks in over several seconds.
        /// </summary>
        internal static void RebuildCovers()
        {
            Covers.Clear();

            var groups = UnityEngine.Object.FindObjectsOfType<LODGroup>();
            for (int i = 0; i < groups.Length; i++)
            {
                var group = groups[i];
                if (group == null)
                {
                    continue;
                }

                // LOD0 is the full-detail mesh, which the vegetation sweep pins in place. Fall back
                // to whatever renderers are enabled if the group has only one level.
                var lods = group.GetLODs();
                Renderer[] renderers = null;

                if (lods != null && lods.Length > 0)
                {
                    renderers = lods[0].renderers;
                }

                if (renderers == null || renderers.Length == 0)
                {
                    renderers = group.GetComponentsInChildren<Renderer>(false);
                }

                if (renderers.Length == 0)
                {
                    continue;
                }

                bool started = false;
                var bounds = new Bounds();

                for (int r = 0; r < renderers.Length; r++)
                {
                    var renderer = renderers[r];
                    if (renderer == null)
                    {
                        continue;
                    }

                    if (!started)
                    {
                        bounds = renderer.bounds;
                        started = true;
                    }
                    else
                    {
                        bounds.Encapsulate(renderer.bounds);
                    }
                }

                if (!started || bounds.extents.sqrMagnitude <= 0.0001f)
                {
                    continue;
                }

                Covers.Add(new Cover
                {
                    Center = bounds.center,
                    Half = bounds.extents
                });

                if (Diagnostic.Value && _loggedCovers++ < 6)
                {
                    MissionGunnerPlugin.Log.LogInfo(
                        "cover '" + group.name + "' halfExtents " +
                        bounds.extents.x.ToString("0.0") + "," + bounds.extents.y.ToString("0.0") + "," +
                        bounds.extents.z.ToString("0.0"));
                }
            }

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo("concealment: tracking " + Covers.Count + " cover boxes");
            }
        }

        /// <summary>Forgets who has seen the player; call when a level loads.</summary>
        internal static void ResetSight()
        {
            LastSeen.Clear();
            _loggedBlocks = 0;
            _loggedCovers = 0;
        }

        /// <summary>Whether foliage hides the player from this bot's eye.</summary>
        internal static bool Hides(Actor viewer, Vector3 eye, Vector3 body)
        {
            var player = LocalPlayer.actor;
            if (player == null)
            {
                return false;
            }

            // The common case: the player is standing inside a bush. Test the head and the feet,
            // because at the edge of the leaves one can be inside while the other is not.
            var feet = player.Position();
            for (int i = 0; i < Covers.Count; i++)
            {
                if (Contains(Covers[i], body) || Contains(Covers[i], feet))
                {
                    return true;
                }
            }

            if (!RequiresCoverage.Value)
            {
                return false;
            }

            // Otherwise foliage may be lying across the line of sight.
            for (int i = 0; i < Covers.Count; i++)
            {
                if (SegmentHits(Covers[i], eye, body))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool Contains(Cover cover, Vector3 point)
        {
            return Mathf.Abs(point.x - cover.Center.x) <= cover.Half.x &&
                   Mathf.Abs(point.y - cover.Center.y) <= cover.Half.y &&
                   Mathf.Abs(point.z - cover.Center.z) <= cover.Half.z;
        }

        /// <summary>Slab test: does the segment from-to pass through this box?</summary>
        private static bool SegmentHits(Cover cover, Vector3 from, Vector3 to)
        {
            float tMin = 0f;
            float tMax = 1f;

            var direction = to - from;

            if (!ClipAxis(cover.Center.x, cover.Half.x, from.x, direction.x, ref tMin, ref tMax) ||
                !ClipAxis(cover.Center.y, cover.Half.y, from.y, direction.y, ref tMin, ref tMax) ||
                !ClipAxis(cover.Center.z, cover.Half.z, from.z, direction.z, ref tMin, ref tMax))
            {
                return false;
            }

            return tMax >= tMin;
        }

        private static bool ClipAxis(float center, float half, float origin, float direction,
                                     ref float tMin, ref float tMax)
        {
            float min = center - half;
            float max = center + half;

            if (Mathf.Abs(direction) < 0.00001f)
            {
                // Parallel to this slab: only misses when the origin is outside it.
                return origin >= min && origin <= max;
            }

            float t1 = (min - origin) / direction;
            float t2 = (max - origin) / direction;
            if (t1 > t2)
            {
                float swap = t1;
                t1 = t2;
                t2 = swap;
            }

            if (t1 > tMin)
            {
                tMin = t1;
            }

            if (t2 < tMax)
            {
                tMax = t2;
            }

            return tMax >= tMin;
        }

        /// <summary>Approximate eye height, matching how the game samples actor stance.</summary>
        internal static Vector3 EyePosition(Actor actor)
        {
            float height;
            switch (actor.stance)
            {
                case Actor.Stance.Crouch:
                    height = 0.7f;
                    break;
                case Actor.Stance.Prone:
                    height = 0.2f;
                    break;
                default:
                    height = 1.4f;
                    break;
            }

            return actor.Position() + Vector3.up * height;
        }

        /// <summary>Records that a bot genuinely saw the player.</summary>
        internal static void SawPlayer(Actor viewer)
        {
            LastSeen[viewer.actorIndex] = Time.time;
        }

        /// <summary>Whether the bot saw the player recently enough to still be hunting them.</summary>
        internal static bool Remembers(Actor viewer)
        {
            float seen;
            if (!LastSeen.TryGetValue(viewer.actorIndex, out seen))
            {
                return false;
            }

            if (Time.time - seen > MemorySeconds.Value)
            {
                LastSeen.Remove(viewer.actorIndex);
                return false;
            }

            return true;
        }

        /// <summary>
        /// Keeps a bot that is hunting a now-hidden player from dropping the target. The game would
        /// otherwise abandon it once its own 8 s timer runs out, long before
        /// <see cref="MemorySeconds"/>.
        /// </summary>
        internal static void HoldTarget(Actor viewer)
        {
            var ai = viewer.controller as AiActorController;
            if (ai == null)
            {
                return;
            }

            float seen;
            if (!LastSeen.TryGetValue(viewer.actorIndex, out seen))
            {
                return;
            }

            float remaining = MemorySeconds.Value - (Time.time - seen);
            if (remaining <= 0f)
            {
                return;
            }

            // The game's field is private and is a mutable struct: read, start, write back.
            if (_keepTargetField == null)
            {
                _keepTargetField = typeof(AiActorController).GetField(
                    "keepTargetAction",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            }

            if (_keepTargetField == null)
            {
                return;
            }

            var action = (TimedAction)_keepTargetField.GetValue(ai);
            action.StartLifetime(remaining);
            _keepTargetField.SetValue(ai, action);
        }

        private static System.Reflection.FieldInfo _keepTargetField;

        internal static void LogBlocked(Actor viewer)
        {
            if (!Diagnostic.Value)
            {
                return;
            }

            _loggedBlocks++;
            if (_loggedBlocks <= 20)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "foliage hid the player from a bot" +
                    (Remembers(viewer) ? " that had already spotted them" : " that had not"));
            }
        }

        private static int _converted;

        /// <summary>Counts the times vanilla could see the player and foliage took that away.</summary>
        internal static void LogConverted(Actor viewer)
        {
            if (!Diagnostic.Value)
            {
                return;
            }

            _converted++;
            if (_converted <= 20)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "converted: bot could see the player but foliage hid them (total " + _converted + ")");
            }
        }
    }

    /// <summary>
    /// Feature 3: bot navigation stabiliser.
    ///
    /// Ravenfield's infantry AI has four behaviours that read as "frantic" in play:
    ///
    ///   1. <c>AiActorController.Goto</c> starts a fresh A* path whenever the requested destination
    ///      is more than 2 m from the current path end. Several callers run every frame
    ///      (<c>AiTrack</c>, patrol/order code, <c>GotoCheckCachedTargetNode</c>), so a moving
    ///      target or an unreachable destination can produce a path request every frame.
    ///   2. <c>AiTrack</c> chases <c>ExtrapolateLastSeenTargetPosition(2f)</c>. That projects the
    ///      target's last velocity seconds into the future, so the destination slides even though
    ///      the bot has not seen the target for a while, and every slide is another repath.
    ///   3. <c>StrafeTarget</c> picks a random side and immediately pathfinds 2 m sideways. As soon
    ///      as its 1.4-3 s action ends it picks again, which is the close-range left-right shuffle.
    ///   4. <c>Velocity</c> points straight at the current waypoint, so movement direction snaps at
    ///      every path corner while the body turns much more slowly.
    ///
    /// This class does not replace the AI. It adds a small governor in front of those four
    /// behaviours: a per-bot path-request cooldown with a deadzone and failure backoff, a clamp on
    /// the chase lead, a pause between strafes, and a turn-rate limit on infantry movement. It also
    /// counts the problems it sees so a bad map or order can be identified from the log.
    /// </summary>
    internal static class BotNav
    {
        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<float> PathCooldown;
        internal static ConfigEntry<float> RepathDeadzone;
        internal static ConfigEntry<float> FailedPathBackoff;
        internal static ConfigEntry<float> ChaseLeadLimit;
        internal static ConfigEntry<float> StrafeCooldown;
        internal static ConfigEntry<float> TurnRate;
        internal static ConfigEntry<bool> Diagnostic;

        private const float Never = -9999f;

        private sealed class State
        {
            internal Vector3 LastDestination;
            internal float LastRequestTime = Never;
            internal float LastFailureTime = Never;
            internal Vector3 LastFailureDestination;
            internal bool HasPendingDestination;
            internal Vector3 PendingDestination;
            internal int RequestCount;
            internal float RequestWindowStart = Never;
            internal bool LoggedStorm;

            internal Vector3 SmoothedDirection;
            internal Vector3 SmoothedVelocity;
            internal int SmoothedFrame = -1;
            internal float LastVelocityTime = Never;

            internal float NextStrafeTime;
            internal bool StrafePending;

            internal Vector3 LastMoveDirection;
            internal float LastMoveTime = Never;
            internal int ReversalCount;
            internal float ReversalWindowStart = Never;
            internal bool LoggedReversal;

            internal float StuckCheckTime = Never;
            internal Vector3 StuckCheckPosition;
            internal bool LoggedStuck;

            internal float AllowImmediateUntil;
        }

        private static readonly Dictionary<int, State> States = new Dictionary<int, State>();

        private static FieldInfo _lastSeenField;
        private static FieldInfo _lastSeenVelocityField;
        private static FieldInfo _lastSeenTimeField;
        private static FieldInfo _strafeActionField;
        private static int _loggedStorms;
        private static int _loggedFailures;
        private static int _loggedReversals;
        private static int _loggedStuck;

        internal static void Reset()
        {
            States.Clear();
            _loggedStorms = 0;
            _loggedFailures = 0;
            _loggedReversals = 0;
            _loggedStuck = 0;
        }

        internal static void OnSpawn(AiActorController bot)
        {
            if (bot == null)
            {
                return;
            }

            States.Remove(Key(bot));
        }

        internal static void OnPathCancelled(AiActorController bot)
        {
            if (bot == null || !Enabled.Value)
            {
                return;
            }

            // CancelPath is normally followed immediately by a new Goto (stuck recovery, cover
            // change, vehicle entry). Do not make that new order wait for the cooldown.
            GetState(bot).AllowImmediateUntil = Time.time + 0.15f;
        }

        /// <summary>
        /// Called from the private <c>Goto(GotoRequest, bool)</c> overload, which every public Goto
        /// path ends up in. Returning false prevents the A* request before it is started.
        /// </summary>
        internal static bool ShouldAllowPathRequest(AiActorController bot, Vector3 destination,
                                                    bool isMovementOverride)
        {
            if (!Enabled.Value || isMovementOverride || bot == null || bot.actor == null)
            {
                return true;
            }

            // Moving to a cover point is a one-shot order: EnterCover sets the cover and only
            // calls Goto once, so dropping that request would leave the bot standing in the open
            // while believing it is in temporary cover.
            if (bot.IsMovingToCover())
            {
                return true;
            }

            Squad squad = bot.GetSquad();
            if (squad != null)
            {
                // Passenger pickup and player move orders are also issued once. They must not be
                // swallowed by the governor, or the whole squad silently stays put.
                if (squad.pickingUpPassengers || bot.isCompletingPlayerMoveOrder)
                {
                    return true;
                }

                // Repair is issued once per order; only bypass while still travelling to the
                // vehicle, not after the bot has arrived.
                if (squad.order != null && squad.order.type == Order.OrderType.Repair &&
                    bot.targetRepairVehicle != null && !bot.IsRepairing())
                {
                    return true;
                }
            }

            var state = GetState(bot);
            float now = Time.time;

            if (now <= state.AllowImmediateUntil)
            {
                state.AllowImmediateUntil = 0f;
                return true;
            }

            // A failed path is the worst case: unreachable patrol points and failed chase
            // destinations are retried every frame otherwise. Back off for a moment.
            if (now - state.LastFailureTime < FailedPathBackoff.Value)
            {
                return false;
            }

            float deadzone = RepathDeadzone.Value;
            float deltaSqr = (destination - state.LastDestination).sqrMagnitude;

            // A genuinely different order is allowed through immediately, so responding to a new
            // objective does not feel laggy.
            float urgent = deadzone * 4f;
            if (deltaSqr > urgent * urgent)
            {
                return true;
            }

            return now - state.LastRequestTime >= PathCooldown.Value;
        }

        internal static void SetPendingDestination(AiActorController bot, Vector3 destination)
        {
            if (!Enabled.Value || bot == null)
            {
                return;
            }

            var state = GetState(bot);
            state.PendingDestination = destination;
            state.HasPendingDestination = true;
        }

        /// <summary>
        /// Returns the destination the prefix settled on (it may have clamped the chase lead) and
        /// clears it, so a request that never started a path cannot leak into the next one.
        /// </summary>
        internal static Vector3 TakePendingDestination(AiActorController bot, Vector3 fallback)
        {
            if (!Enabled.Value || bot == null)
            {
                return fallback;
            }

            var state = GetState(bot);
            if (!state.HasPendingDestination)
            {
                return fallback;
            }

            state.HasPendingDestination = false;
            return state.PendingDestination;
        }

        internal static void CommitPathRequest(AiActorController bot, Vector3 destination)
        {
            if (!Enabled.Value || bot == null)
            {
                return;
            }

            var state = GetState(bot);
            float now = Time.time;

            state.LastDestination = destination;
            state.LastRequestTime = now;

            if (now - state.RequestWindowStart > 1f)
            {
                state.RequestWindowStart = now;
                state.RequestCount = 0;
                state.LoggedStorm = false;
            }

            state.RequestCount++;

            if (Diagnostic.Value && state.RequestCount >= 6 && !state.LoggedStorm)
            {
                state.LoggedStorm = true;
                if (_loggedStorms++ < 20)
                {
                    MissionGunnerPlugin.Log.LogInfo(
                        "bot nav: actor " + ActorKey(bot) + " started " + state.RequestCount +
                        " paths in one second (destination " + Format(destination) + ")");
                }
            }
        }

        internal static void NotePathResult(AiActorController bot, Path path)
        {
            if (!Enabled.Value || bot == null || path == null)
            {
                return;
            }

            var state = GetState(bot);

            if (!path.error)
            {
                state.LastFailureTime = Never;
                return;
            }

            state.LastFailureTime = Time.time;
            state.LastFailureDestination = bot.lastGotoRequest.destination;

            if (Diagnostic.Value && _loggedFailures++ < 20)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "bot nav: actor " + ActorKey(bot) + " path failed to " +
                    Format(state.LastFailureDestination) + "; waiting " +
                    FailedPathBackoff.Value.ToString("0.0") + "s before retrying");
            }
        }

        /// <summary>
        /// Clamps how far a bot may project a target it cannot see. Vanilla asks for a two-second
        /// extrapolation on top of the time already elapsed, so the point can run far ahead of the
        /// last real sighting and pull the bot away from where the player actually went.
        /// </summary>
        internal static void ClampChaseDestination(AiActorController bot, ref Vector3 destination)
        {
            if (!Enabled.Value || bot == null || bot.actor == null)
            {
                return;
            }

            float limit = ChaseLeadLimit.Value;
            if (limit < 0f)
            {
                return;
            }

            Vector3 lastSeen = LastSeenPosition(bot);
            Vector3 delta = destination - lastSeen;

            if (limit <= 0f)
            {
                destination = lastSeen;
                return;
            }

            if (delta.sqrMagnitude > limit * limit)
            {
                destination = lastSeen + delta.normalized * limit;
            }
        }

        /// <summary>
        /// Fallback for the chase clamp: <c>ExtrapolateLastSeenTargetPosition</c> is small enough
        /// that Mono may inline it into the AiTrack coroutine, in which case patching the method
        /// alone does nothing. This recognises the resulting Goto request by matching it against
        /// the same extrapolated point and clamps the destination before the path is started.
        /// </summary>
        internal static void ClampChaseRequest(AiActorController bot, ref Vector3 destination)
        {
            if (!Enabled.Value || bot == null || bot.actor == null || bot.target == null)
            {
                return;
            }

            if (!bot.HasSpottedTarget())
            {
                return;
            }

            // AiTrack only chases on foot; a seated bot's destination belongs to its vehicle AI.
            if (bot.actor.IsSeated())
            {
                return;
            }

            float limit = ChaseLeadLimit.Value;
            if (limit < 0f)
            {
                return;
            }

            Vector3 lastSeen = LastSeenPosition(bot);
            float deltaFromSight = (destination - lastSeen).sqrMagnitude;

            // A destination already inside the allowed lead cannot need clamping. This avoids the
            // extra field reads for ordinary orders while still checking real chase requests.
            float allowed = limit + 2f;
            if (deltaFromSight <= allowed * allowed)
            {
                return;
            }

            Vector3 lastVelocity = LastSeenVelocity(bot);
            float elapsed = Time.time - LastSeenTime(bot) + 2f;
            if (elapsed < 0f)
            {
                elapsed = 0f;
            }

            Vector3 predicted = lastSeen + lastVelocity * elapsed;
            Vector3 match = destination - predicted;

            // Only touch requests that are actually the AiTrack chase request. A normal order can
            // be anywhere, but this one lands on the extrapolated last-seen point.
            if (match.sqrMagnitude > 4f)
            {
                return;
            }

            if (limit <= 0f)
            {
                destination = lastSeen;
                return;
            }

            Vector3 lead = predicted - lastSeen;
            if (lead.sqrMagnitude > limit * limit)
            {
                destination = lastSeen + lead.normalized * limit;
            }
        }

        /// <summary>Pauses combat strafing after each strafe so bots stop shuffling every 1.4 s.</summary>
        internal static bool ShouldStrafe(AiActorController bot)
        {
            if (!Enabled.Value || StrafeCooldown.Value <= 0f || bot == null)
            {
                return true;
            }

            var state = GetState(bot);
            float now = Time.time;

            if (now < state.NextStrafeTime)
            {
                state.StrafePending = false;
                return false;
            }

            state.StrafePending = true;
            return true;
        }

        /// <summary>
        /// Runs after a strafe actually starts. The pause is measured from the end of the vanilla
        /// strafe action, not from its start - a fixed delay from the start would expire while the
        /// 1.4-3 s strafe is still running and add no pause at all.
        /// </summary>
        internal static void NoteStrafeStarted(AiActorController bot)
        {
            if (!Enabled.Value || StrafeCooldown.Value <= 0f || bot == null)
            {
                return;
            }

            var state = GetState(bot);
            if (!state.StrafePending)
            {
                return;
            }

            state.StrafePending = false;

            float remaining = 0f;

            if (_strafeActionField == null)
            {
                _strafeActionField = typeof(AiActorController).GetField(
                    "strafeAction",
                    BindingFlags.Instance | BindingFlags.NonPublic);
            }

            if (_strafeActionField != null)
            {
                object boxed = _strafeActionField.GetValue(bot);
                if (boxed is TimedAction)
                {
                    remaining = ((TimedAction)boxed).Remaining();
                }
            }

            if (remaining < 0f)
            {
                remaining = 0f;
            }

            state.NextStrafeTime = Time.time + remaining +
                                   StrafeCooldown.Value * UnityEngine.Random.Range(0.85f, 1.2f);
        }

        /// <summary>
        /// Limits how fast an infantry bot's movement direction can change. The actor body already
        /// turns slowly, so without this the legs slide sideways whenever a waypoint flips.
        /// </summary>
        internal static Vector3 SmoothVelocity(AiActorController bot, Vector3 velocity)
        {
            if (!Enabled.Value || TurnRate.Value <= 0f || bot == null || bot.actor == null)
            {
                return velocity;
            }

            var state = GetState(bot);

            if (velocity.sqrMagnitude < 0.0001f)
            {
                state.SmoothedDirection = Vector3.zero;
                state.SmoothedFrame = -1;
                return velocity;
            }

            // Vehicles, scripted paths, ladders, parachutes and ragdolls each have their own
            // movement rules. Only ordinary infantry walking is smoothed.
            if (bot.actor.IsSeated() || bot.actor.IsSwimming() || bot.actor.IsOnLadder() ||
                bot.actor.parachuteDeployed || bot.actor.fallenOver || bot.actor.dead ||
                bot.IsFollowingScriptedPath())
            {
                return velocity;
            }

            // Actor.Update and several AI checks can ask for Velocity in the same frame. Filter
            // once per frame, then hand back the same answer.
            if (state.SmoothedFrame == Time.frameCount)
            {
                return state.SmoothedVelocity;
            }

            float now = Time.time;
            Vector3 desired = velocity.normalized;

            if (state.SmoothedDirection.sqrMagnitude < 0.0001f ||
                now - state.LastVelocityTime > 0.35f)
            {
                state.SmoothedDirection = desired;
            }
            else
            {
                float dt = Mathf.Min(Time.deltaTime, 0.1f);
                float maxRadians = TurnRate.Value * Mathf.Deg2Rad * dt;
                state.SmoothedDirection =
                    Vector3.RotateTowards(state.SmoothedDirection, desired, maxRadians, 0f);
            }

            state.LastVelocityTime = now;
            state.SmoothedFrame = Time.frameCount;
            state.SmoothedVelocity = state.SmoothedDirection * velocity.magnitude;

            if (Diagnostic.Value)
            {
                TrackDiagnostics(bot, state, desired, now);
            }

            return state.SmoothedVelocity;
        }

        private static void TrackDiagnostics(AiActorController bot, State state, Vector3 desired,
                                             float now)
        {
            // A bot whose desired heading flips repeatedly in a short window is the visual
            // signature of a destination that keeps changing under it.
            if (state.LastMoveTime != Never && now - state.LastMoveTime < 0.35f &&
                state.LastMoveDirection.sqrMagnitude > 0.1f)
            {
                if (Vector3.Dot(state.LastMoveDirection, desired) < -0.5f)
                {
                    if (now - state.ReversalWindowStart > 2f)
                    {
                        state.ReversalWindowStart = now;
                        state.ReversalCount = 0;
                        state.LoggedReversal = false;
                    }

                    state.ReversalCount++;

                    if (state.ReversalCount >= 4 && !state.LoggedReversal)
                    {
                        state.LoggedReversal = true;
                        if (_loggedReversals++ < 20)
                        {
                            MissionGunnerPlugin.Log.LogInfo(
                                "bot nav: actor " + ActorKey(bot) + " reversed heading " +
                                state.ReversalCount + " times in two seconds");
                        }
                    }
                }
            }

            state.LastMoveDirection = desired;
            state.LastMoveTime = now;

            // Stuck detection: it has a path and wants to move, but its position barely changes.
            if (state.StuckCheckTime == Never)
            {
                state.StuckCheckTime = now;
                state.StuckCheckPosition = bot.actor.Position();
                return;
            }

            if (now - state.StuckCheckTime < 1.5f)
            {
                return;
            }

            Vector3 moved = bot.actor.Position() - state.StuckCheckPosition;
            moved.y = 0f;

            if (bot.HasPath() && desired.sqrMagnitude > 0.1f && moved.magnitude < 0.4f &&
                !state.LoggedStuck)
            {
                state.LoggedStuck = true;
                if (_loggedStuck++ < 20)
                {
                    MissionGunnerPlugin.Log.LogInfo(
                        "bot nav: actor " + ActorKey(bot) + " is stuck on a path (moved " +
                        moved.magnitude.ToString("0.00") + "m in 1.5s)");
                }
            }
            else if (moved.magnitude > 1f)
            {
                state.LoggedStuck = false;
            }

            state.StuckCheckTime = now;
            state.StuckCheckPosition = bot.actor.Position();
        }

        private static State GetState(AiActorController bot)
        {
            int key = Key(bot);

            State state;
            if (!States.TryGetValue(key, out state))
            {
                state = new State();
                States[key] = state;
            }

            return state;
        }

        private static int Key(AiActorController bot)
        {
            if (bot.actor != null && bot.actor.actorIndex >= 0)
            {
                return bot.actor.actorIndex;
            }

            return bot.GetInstanceID();
        }

        private static int ActorKey(AiActorController bot)
        {
            if (bot.actor != null)
            {
                return bot.actor.actorIndex;
            }

            return -1;
        }

        private static Vector3 LastSeenPosition(AiActorController bot)
        {
            if (_lastSeenField == null)
            {
                _lastSeenField = typeof(AiActorController).GetField(
                    "lastSeenTargetPosition",
                    BindingFlags.Instance | BindingFlags.NonPublic);
            }

            if (_lastSeenField == null)
            {
                return bot.actor.Position();
            }

            return (Vector3)_lastSeenField.GetValue(bot);
        }

        private static Vector3 LastSeenVelocity(AiActorController bot)
        {
            if (_lastSeenVelocityField == null)
            {
                _lastSeenVelocityField = typeof(AiActorController).GetField(
                    "lastSeenTargetVelocity",
                    BindingFlags.Instance | BindingFlags.NonPublic);
            }

            if (_lastSeenVelocityField == null)
            {
                return Vector3.zero;
            }

            return (Vector3)_lastSeenVelocityField.GetValue(bot);
        }

        private static float LastSeenTime(AiActorController bot)
        {
            if (_lastSeenTimeField == null)
            {
                _lastSeenTimeField = typeof(AiActorController).GetField(
                    "lastSeenTargetTimestamp",
                    BindingFlags.Instance | BindingFlags.NonPublic);
            }

            if (_lastSeenTimeField == null)
            {
                return Time.time;
            }

            return (float)_lastSeenTimeField.GetValue(bot);
        }

        private static string Format(Vector3 position)
        {
            return position.x.ToString("0") + "," + position.y.ToString("0") + "," +
                   position.z.ToString("0");
        }
    }

        /// <summary>Harmony entry points.</summary>
        internal static class Patches
        {
            // Options.Apply(bool isLevelStart): the game scales grass distance and density down here,
            // which also runs on every options change and on level start.
            [HarmonyPatch(typeof(Options), "Apply")]
            private static class OptionsApplyPatch
            {
                private static void Postfix()
                {
                    if (!EnableFullVegetationRender.Value)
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
                    if (!EnableFullVegetationRender.Value || __instance == null)
                    {
                        return;
                    }

                    TerrainApplier.Apply(__instance.terrain, true);
                }
            }

            // LodDisable.Update: the MapMagic root that disables tree LODGroups by distance.
            [HarmonyPatch(typeof(LodDisable), "Update")]
            private static class LodDisableUpdatePatch
            {
                private static void Postfix(LodDisable __instance)
                {
                    if (__instance == null || !EnableFullVegetationRender.Value)
                    {
                        return;
                    }

                    ConfigureLodDisable(__instance);
                    SweepLodGroupsThrottled();
                    ConfigureLodDisable(__instance);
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
                    if (!Concealment.Enabled.Value || a == null || b == null)
                    {
                        return;
                    }

                    // Only the player is meant to be able to sneak; bots keep seeing each other.
                    var player = LocalPlayer.actor;
                    if (player == null || b != player)
                    {
                        return;
                    }

                    var eye = Concealment.EyePosition(a);
                    var body = Concealment.EyePosition(b);

                    if (!Concealment.Hides(a, eye, body))
                    {
                        // Vanilla's own answer stands; a clear line is what the bot remembers.
                        if (__result)
                        {
                            Concealment.SawPlayer(a);
                        }

                        return;
                    }

                    // Foliage is in the way, so this bot gets no fresh sight of the player. A bot that
                    // already saw them keeps the target and keeps firing at the last known position.
                    if (__result)
                    {
                        Concealment.LogConverted(a);
                    }

                    __result = false;
                    Concealment.HoldTarget(a);
                    Concealment.LogBlocked(a);
                }
            }

            // TransformPool.SetTransforms: vegetation spawned later, e.g. by streaming.
            [HarmonyPatch(typeof(TransformPool), "SetTransforms")]
            private static class TransformPoolSetTransformsPatch
            {
                private static void Postfix()
                {
                    if (!EnableFullVegetationRender.Value)
                    {
                        return;
                    }

                    SweepLodGroupsThrottled();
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
            // unreachable patrol points and chase targets do not get retried every frame.
            [HarmonyPatch(typeof(AiActorController), "OnPathComplete")]
            private static class OnPathCompletePatch
            {
                private static void Postfix(AiActorController __instance, Path path)
                {
                    BotNav.NotePathResult(__instance, path);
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

            // AiActorController.Velocity(): turn-rate limit the movement direction for infantry.
            [HarmonyPatch(typeof(AiActorController), "Velocity")]
            private static class VelocityPatch
            {
                private static void Postfix(AiActorController __instance, ref Vector3 __result)
                {
                    __result = BotNav.SmoothVelocity(__instance, __result);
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
                }
            }
        }
    }

    /// <summary>Terrain-tree specific settings. These are the ones that actually control tree LODs.</summary>
    internal static class Tree
    {
        internal static ConfigEntry<float> LodBias;
        internal static ConfigEntry<int> MaxFullLodCount;
        internal static ConfigEntry<bool> Diagnostic;
    }

    /// <summary>Writes the full-render values onto Unity terrains.</summary>
    internal static class TerrainApplier
    {
        private const float Far = 1e6f;
        private static bool _reapplyQueued;

        internal static void RequestReapply()
        {
            if (_reapplyQueued)
            {
                return;
            }

            _reapplyQueued = true;

            var runner = new GameObject("MissionGunner.TerrainReapply");
            UnityEngine.Object.DontDestroyOnLoad(runner);
            runner.AddComponent<TerrainReapplyRunner>();
        }

        /// <summary>Must be called when a reapply finishes, or every later scene is skipped.</summary>
        internal static void ReapplyHandled()
        {
            _reapplyQueued = false;
        }

        internal static void ApplyAll(bool markDirty)
        {
            var terrains = UnityEngine.Object.FindObjectsOfType<Terrain>();
            for (int i = 0; i < terrains.Length; i++)
            {
                Apply(terrains[i], markDirty);
            }
        }

        internal static void Apply(Terrain terrain, bool markDirty)
        {
            if (terrain == null)
            {
                return;
            }

            terrain.drawTreesAndFoliage = true;
            terrain.drawInstanced = true;

            // Grass and other details: restore density the game reduced, and draw far.
            terrain.detailObjectDensity = 1f;
            terrain.detailObjectDistance = MissionGunnerPlugin.GrassDistance.Value;

            // Never swap the terrain surface for the low-res basemap.
            terrain.basemapDistance = Far;

            // Trees instead of billboards.
            terrain.treeDistance = MissionGunnerPlugin.TreeDistance.Value;
            terrain.treeBillboardDistance = MissionGunnerPlugin.TreeDistance.Value;

            // This is the one that matters for terrain trees. ForceLOD / LODGroup.enabled do nothing
            // to trees - Unity's terrain renderer chooses their LOD itself, and this multiplier scales
            // the whole LOD transition distance.
            terrain.treeLODBiasMultiplier = Tree.LodBias.Value;

            // The full-LOD budget is a hard per-terrain cap. Leaving it at the authored value means
            // everything past it collapses to the cheapest LOD no matter what the bias says.
            terrain.treeMaximumFullLODCount = Tree.MaxFullLodCount.Value;

            // Grass detail is culled in distance order across per-patch entries; the patch layout is
            // fixed when the level is authored, so the distance setting above is what matters here.
            if (markDirty)
            {
                terrain.heightmapPixelError = Mathf.Min(terrain.heightmapPixelError, 5f);
            }

            FixTreePrefabs(terrain);
            LogDiagnostics(terrain);
        }

        /// <summary>
        /// Terrain trees are drawn by Unity's terrain renderer, not by a per-object LODGroup choice,
        /// so ForceLOD and LODGroup.enabled do nothing for them. What the terrain renderer does obey
        /// is the LODGroup stored on the tree *prefab*: it reads those transition thresholds and
        /// switches meshes at range. Collapsing every threshold to 0 keeps the prefab on its first
        /// (highest detail) mesh at any distance, unlike a multiplier which just stretches the scale.
        /// </summary>
        private static readonly HashSet<GameObject> FixedTreePrefabs = new HashSet<GameObject>();

        internal static void FixTreePrefabs(Terrain terrain)
        {
            if (terrain == null || terrain.terrainData == null)
            {
                return;
            }

            var prototypes = terrain.terrainData.treePrototypes;
            for (int i = 0; i < prototypes.Length; i++)
            {
                var prefab = prototypes[i].prefab;
                if (prefab == null || !FixedTreePrefabs.Add(prefab))
                {
                    continue;
                }

                var groups = prefab.GetComponentsInChildren<LODGroup>(true);
                for (int g = 0; g < groups.Length; g++)
                {
                    var lods = groups[g].GetLODs();
                    if (lods == null || lods.Length < 2)
                    {
                        continue;
                    }

                    for (int l = 1; l < lods.Length; l++)
                    {
                        lods[l].screenRelativeTransitionHeight = 0f;
                        lods[l].fadeTransitionWidth = 0f;
                    }

                    groups[g].SetLODs(lods);
                    MissionGunnerPlugin.Log.LogInfo(
                        "tree prefab '" + prefab.name + "': collapsed " + lods.Length + " LOD levels");
                }
            }
        }

        private static int _loggedOnce;

        internal static void ResetDiagnostics()
        {
            _loggedOnce = 0;
        }

        private static void LogDiagnostics(Terrain terrain)
        {
            if (!Tree.Diagnostic.Value || _loggedOnce > 6)
            {
                return;
            }

            _loggedOnce++;

            var data = terrain.terrainData;
            int trees = data == null ? -1 : data.treeInstanceCount;
            int protos = data == null ? -1 : data.treePrototypes.Length;

            MissionGunnerPlugin.Log.LogInfo(
                "terrain '" + terrain.name + "': trees=" + trees + " prototypes=" + protos +
                " treeDistance=" + terrain.treeDistance +
                " billboardDistance=" + terrain.treeBillboardDistance +
                " lodBias=" + terrain.treeLODBiasMultiplier +
                " maxFullLodCount=" + terrain.treeMaximumFullLODCount);

            if (protos > 0)
            {
                for (int i = 0; i < protos && i < 4; i++)
                {
                    var prefab = data.treePrototypes[i].prefab;
                    if (prefab == null)
                    {
                        continue;
                    }

                    var group = prefab.GetComponentInChildren<LODGroup>(true);
                    int lods = group == null ? -1 : group.GetLODs().Length;
                    MissionGunnerPlugin.Log.LogInfo(
                        "  prototype " + i + " '" + prefab.name + "' lodGroup=" + (group != null) +
                        " lodLevels=" + lods);
                }
            }
        }
    }

    internal sealed class TerrainReapplyRunner : MonoBehaviour
    {
        private int _framesLeft = 3;
        private int _budget = 900;
        private int _sweepsLeft = 6;

        private void Update()
        {
            // MapMagic streams chunks in over time, so keep waiting (up to ~15s) until terrain exists
            // rather than giving up after a fixed number of frames.
            bool terrainExists = UnityEngine.Object.FindObjectsOfType<Terrain>().Length > 0;

            if (terrainExists && --_framesLeft > 0)
            {
                return;
            }

            if (!terrainExists && --_budget > 0)
            {
                return;
            }

            MissionGunnerPlugin.ApplyToLoadedScene();
            TerrainApplier.ReapplyHandled();

            // Vegetation streams in over several seconds; sweep repeatedly before finishing.
            if (--_sweepsLeft > 0)
            {
                _framesLeft = 30;
                return;
            }

            Destroy(gameObject);
        }
    }
}
