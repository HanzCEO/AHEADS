using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using MapMagic;
using MapMagicDemo;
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
        public const string Version = "0.1.0";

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
