using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using MapMagic;
using MapMagicDemo;
using UnityEngine;

namespace MissionGunner
{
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
