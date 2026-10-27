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

            Logger.LogInfo("Mission Gunner loaded.");

            _harmony.PatchAll(typeof(MissionGunnerPlugin));
            SceneManager.sceneLoaded += OnSceneLoaded;
        }

        private void OnDestroy()
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
            _harmony.UnpatchSelf();
        }

        private static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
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
                    SweepLodGroups();
                    ConfigureLodDisable(__instance);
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

                    SweepLodGroups();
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
