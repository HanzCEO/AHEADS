using System.Collections.Generic;
using MapMagic;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Keeps the vegetation the full-render feature owns inside three distance bands around the
    /// camera, so the level is not drawn at full resolution everywhere at once:
    ///
    ///   full    - inside the full-detail distance: ForceLOD(0) + enabled, the look the feature
    ///             exists for.
    ///   lod     - past it: the group is handed back to Unity's own distance switching, so it
    ///             draws its cheaper meshes (and its billboard, where the prefab has one).
    ///   culled  - past the vegetation distance: every level's renderers are switched off, so the
    ///             object costs nothing to draw. This cannot be done with
    ///             <c>LODGroup.enabled = false</c> alone - a disabled group stops culling its
    ///             levels and draws all of them at once.
    ///
    /// Bands have separate enter and leave distances, so an object sitting on a boundary cannot
    /// flip between them every frame. The band an object is already in is remembered, so it is
    /// only touched when it changes: one <see cref="LODGroup.ForceLOD"/> call per crossing, not
    /// one per object per sweep.
    ///
    /// The registry is filled once from the scene, grown by MapMagic's own object pools (see
    /// <see cref="Patches.TransformPoolSetTransformsPatch"/>) and re-checked on a long timer as a
    /// safety net. The per-frame work is one distance compare per object on a cached position -
    /// no <c>FindObjectsOfType</c>, no transform access and no renderer access.
    /// </summary>
    internal static class VegetationCuller
    {
        private enum Band
        {
            Unknown,
            Full,
            Lod,
            Culled
        }

        /// <summary>One managed vegetation object. Its position is cached so the per-frame pass
        /// never touches a Unity object.</summary>
        private struct Entry
        {
            internal LODGroup Group;
            internal Vector3 Position;
            internal Bounds Bounds;
            internal bool HasBounds;
            internal Band Band;
        }

        /// <summary>A MapMagic object pool: the transform every spawned object of one type is
        /// parented under, and the number of children we have already registered.</summary>
        private struct PoolWatch
        {
            internal Transform Root;
            internal int Count;
        }

        /// <summary>
        /// How far past a boundary an object has to travel before it is pulled back. Ten percent
        /// is invisible at range and stops an object parked on the boundary from being forced and
        /// released every frame as the camera drifts.
        /// </summary>
        private const float BandSlack = 0.1f;

        /// <summary>How often the pool hierarchy and the scene are re-checked for new objects.</summary>
        private const float RefreshSeconds = 0.5f;
        private const float RescanSeconds = 10f;

        /// <summary>
        /// While MapMagic streams vegetation in, the set of objects changes every frame. Rebuilding
        /// the cover list that often would be wasted work, so it is held to one rebuild a second.
        /// </summary>
        private const float CoverRebuildSeconds = 1f;

        private static readonly List<Entry> Entries = new List<Entry>();
        private static readonly Dictionary<LODGroup, int> Index = new Dictionary<LODGroup, int>();
        private static readonly List<PoolWatch> Pools = new List<PoolWatch>();

        private static Camera _camera;
        private static float _nextRefresh;
        private static float _nextScan;
        private static float _nextCoverBuild;
        private static float _nextReport;
        private static bool _released;
        private static bool _coversStale = true;

        /// <summary>How many objects the culler knows about, for the cover list.</summary>
        internal static int EntryCount
        {
            get { return Entries.Count; }
        }

        /// <summary>
        /// The world bounds measured when the object was registered, already encapsulated from its
        /// highest-detail renderers. False for an object that has nothing measurable to draw.
        /// </summary>
        internal static bool BoundsAt(int index, out Bounds bounds)
        {
            if (index < 0 || index >= Entries.Count || !Entries[index].HasBounds)
            {
                bounds = new Bounds();
                return false;
            }

            bounds = Entries[index].Bounds;
            return true;
        }

        /// <summary>The object at a registry position, for diagnostics.</summary>
        internal static LODGroup GroupAt(int index)
        {
            return index >= 0 && index < Entries.Count ? Entries[index].Group : null;
        }

        internal static void CoversRebuilt()
        {
            _coversStale = false;
        }

        /// <summary>Forgets the level's vegetation; call when a level loads.</summary>
        internal static void Reset()
        {
            Entries.Clear();
            Index.Clear();
            Pools.Clear();
            _camera = null;
            _nextRefresh = 0f;
            _nextScan = 0f;
            _nextCoverBuild = 0f;
            _nextReport = 0f;
            _released = false;
            _coversStale = true;
        }

        /// <summary>One pass from the level's own object layout, before anything has streamed.</summary>
        internal static void ScanScene()
        {
            if (!MissionGunnerPlugin.FullVegetationOn)
            {
                return;
            }

            var groups = UnityEngine.Object.FindObjectsOfType<LODGroup>();
            for (int i = 0; i < groups.Length; i++)
            {
                Add(groups[i]);
            }
        }

        /// <summary>
        /// Starts watching an object pool, so vegetation that streams in later is picked up
        /// without another scene-wide search. Called from the MapMagic pool patch.
        /// </summary>
        internal static void WatchPool(TransformPool pool)
        {
            if (pool == null || !MissionGunnerPlugin.FullVegetationOn)
            {
                return;
            }

            var root = pool.parent;
            if (root == null)
            {
                return;
            }

            for (int i = 0; i < Pools.Count; i++)
            {
                if (Pools[i].Root == root)
                {
                    return;
                }
            }

            Pools.Add(new PoolWatch { Root = root, Count = 0 });
        }

        /// <summary>
        /// Runs once a frame while the feature is on. With the feature off it puts back everything
        /// it changed, once, so switching the mutator off restores vanilla's behaviour.
        /// </summary>
        internal static void Tick()
        {
            if (!MissionGunnerPlugin.FullVegetationOn)
            {
                ReleaseAll();
                return;
            }

            _released = false;

            if (Time.time >= _nextRefresh)
            {
                _nextRefresh = Time.time + RefreshSeconds;
                Refresh();
            }

            // The cover list is built from the same bounds, and only rebuilt when the set of
            // objects changes - not on a timer - but never more than once a second while the level
            // is still streaming in.
            if (_coversStale && Concealment.On && Time.time >= _nextCoverBuild)
            {
                _nextCoverBuild = Time.time + CoverRebuildSeconds;
                Concealment.RebuildCovers();
            }

            if (Entries.Count == 0)
            {
                return;
            }

            if (_camera == null)
            {
                _camera = Camera.main;
            }

            if (_camera == null)
            {
                return;
            }

            Vector3 eye = _camera.transform.position;

            float full = Vegetation.FullDetailDistance;
            float cull = Mathf.Max(full, Vegetation.VegetationDistance);

            float fullIn = full * full;
            float fullOut = full * (1f + BandSlack);
            fullOut *= fullOut;

            float cullIn = cull * cull;
            float cullOut = cull * (1f - BandSlack);
            cullOut *= cullOut;

            for (int i = 0; i < Entries.Count; i++)
            {
                var entry = Entries[i];
                if (entry.Group == null)
                {
                    continue;
                }

                float dx = entry.Position.x - eye.x;
                float dy = entry.Position.y - eye.y;
                float dz = entry.Position.z - eye.z;
                float distance2 = dx * dx + dy * dy + dz * dz;

                Band want;
                if (distance2 > (entry.Band == Band.Culled ? cullOut : cullIn))
                {
                    want = Band.Culled;
                }
                else if (distance2 > (entry.Band == Band.Full ? fullOut : fullIn))
                {
                    want = Band.Lod;
                }
                else
                {
                    want = Band.Full;
                }

                if (want == entry.Band)
                {
                    continue;
                }

                Apply(entry.Group, entry.Band, want);
                entry.Band = want;
                Entries[i] = entry;
            }

            if (Vegetation.Diagnostic && Time.time >= _nextReport)
            {
                _nextReport = Time.time + 60f;
                Report();
            }
        }

        /// <summary>How the map is split across the bands, for the diagnostics log.</summary>
        private static void Report()
        {
            int full = 0;
            int lod = 0;
            int culled = 0;

            for (int i = 0; i < Entries.Count; i++)
            {
                switch (Entries[i].Band)
                {
                    case Band.Full:
                        full++;
                        break;
                    case Band.Lod:
                        lod++;
                        break;
                    case Band.Culled:
                        culled++;
                        break;
                }
            }

            MissionGunnerPlugin.Log.LogInfo(
                "vegetation: " + Entries.Count + " objects, " + full + " full detail, " +
                lod + " LODs, " + culled + " culled");
        }

        private static void Refresh()
        {
            Prune();
            RefreshPools();

            if (Time.time >= _nextScan)
            {
                _nextScan = Time.time + RescanSeconds;
                ScanScene();
            }
        }

        private static void RefreshPools()
        {
            for (int i = 0; i < Pools.Count; i++)
            {
                var watch = Pools[i];
                var root = watch.Root;

                if (root == null)
                {
                    Pools.RemoveAt(i);
                    i--;
                    continue;
                }

                int count = root.childCount;
                if (count == watch.Count)
                {
                    continue;
                }

                // Pools only ever append as they fill, so start where the last pass stopped. A
                // cleared pool drops its count, and then the whole range is checked again.
                int from = count > watch.Count ? watch.Count : 0;
                for (int child = from; child < count; child++)
                {
                    Add(root.GetChild(child));
                }

                watch.Count = count;
                Pools[i] = watch;
            }
        }

        /// <summary>Drops objects a scene unload destroyed, and renumbers the lookup.</summary>
        private static void Prune()
        {
            int write = 0;
            for (int read = 0; read < Entries.Count; read++)
            {
                var entry = Entries[read];
                if (entry.Group == null)
                {
                    continue;
                }

                if (write != read)
                {
                    Entries[write] = entry;
                }

                write++;
            }

            if (write == Entries.Count)
            {
                return;
            }

            Entries.RemoveRange(write, Entries.Count - write);

            Index.Clear();
            for (int i = 0; i < Entries.Count; i++)
            {
                Index[Entries[i].Group] = i;
            }

            _coversStale = true;
        }

        private static void Add(Transform transform)
        {
            if (transform == null)
            {
                return;
            }

            Add(transform.GetComponent<LODGroup>());
        }

        private static void Add(LODGroup group)
        {
            if (group == null || !MissionGunnerPlugin.FullVegetationOn)
            {
                return;
            }

            int index;
            if (Index.TryGetValue(group, out index))
            {
                // MapMagic reuses pooled objects, so an object already known may have been moved.
                // The scene check is what notices, and a move invalidates its box as well.
                var moved = Entries[index];
                Vector3 position = group.transform.position;
                if ((moved.Position - position).sqrMagnitude <= 0.01f)
                {
                    return;
                }

                moved.Position = position;
                moved.HasBounds = Measure(group, out moved.Bounds);
                Entries[index] = moved;
                _coversStale = true;
                return;
            }

            var entry = new Entry
            {
                Group = group,
                Position = group.transform.position,
                Band = Band.Unknown
            };

            entry.HasBounds = Measure(group, out entry.Bounds);

            Index.Add(group, Entries.Count);
            Entries.Add(entry);
            _coversStale = true;
        }

        /// <summary>The old cover measurement: the box around the highest-detail meshes.</summary>
        private static bool Measure(LODGroup group, out Bounds bounds)
        {
            bounds = new Bounds();

            var lods = group.GetLODs();
            Renderer[] renderers = lods != null && lods.Length > 0 ? lods[0].renderers : null;

            if (renderers == null || renderers.Length == 0)
            {
                renderers = group.GetComponentsInChildren<Renderer>(false);
            }

            if (renderers == null || renderers.Length == 0)
            {
                return false;
            }

            bool started = false;
            for (int i = 0; i < renderers.Length; i++)
            {
                var renderer = renderers[i];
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

            return started && bounds.extents.sqrMagnitude > 0.0001f;
        }

        private static void Apply(LODGroup group, Band from, Band to)
        {
            if (to == Band.Culled)
            {
                // Freeze the group first: a disabled LODGroup stops culling its other levels, so
                // the levels have to be switched off by hand or every one of them is drawn.
                group.enabled = false;
                SetRenderers(group, false, -1);
                return;
            }

            if (from == Band.Culled)
            {
                // Come back on one level only. Enabling every level would draw them stacked until
                // the group's own update picks the next one.
                SetRenderers(group, false, -1);
                SetRenderers(group, true, 0);
            }

            group.enabled = true;
            group.ForceLOD(to == Band.Full ? 0 : -1);
        }

        /// <summary>Switches the renderers of one LOD level, or of every level for a cull.</summary>
        private static void SetRenderers(LODGroup group, bool enabled, int level)
        {
            var lods = group.GetLODs();
            if (lods == null)
            {
                return;
            }

            for (int i = 0; i < lods.Length; i++)
            {
                if (level >= 0 && i != level)
                {
                    continue;
                }

                var renderers = lods[i].renderers;
                if (renderers == null)
                {
                    continue;
                }

                for (int r = 0; r < renderers.Length; r++)
                {
                    if (renderers[r] != null)
                    {
                        renderers[r].enabled = enabled;
                    }
                }
            }
        }

        /// <summary>Puts every object this culler changed back the way the game left it.</summary>
        private static void ReleaseAll()
        {
            if (_released)
            {
                return;
            }

            _released = true;

            for (int i = 0; i < Entries.Count; i++)
            {
                var entry = Entries[i];
                if (entry.Group == null || entry.Band == Band.Unknown)
                {
                    continue;
                }

                if (entry.Band == Band.Culled)
                {
                    // Come back on the highest level and let the group pick its own from there;
                    // enabling every level would draw them stacked for a frame.
                    SetRenderers(entry.Group, false, -1);
                    SetRenderers(entry.Group, true, 0);
                }

                entry.Group.enabled = true;
                entry.Group.ForceLOD(-1);
                entry.Band = Band.Unknown;
                Entries[i] = entry;
            }
        }
    }

    /// <summary>
    /// Drives <see cref="VegetationCuller"/> every frame. Separate from the HUD runner on purpose:
    /// a failure in an overlay step is dropped for the rest of the session, and losing the
    /// vegetation tick that way would silently bring the whole map back to full detail.
    /// </summary>
    internal sealed class VegetationRunner : MonoBehaviour
    {
        private static VegetationRunner _instance;

        internal static void Create()
        {
            if (_instance != null)
            {
                return;
            }

            var go = new GameObject("MissionGunner.Vegetation");
            UnityEngine.Object.DontDestroyOnLoad(go);
            _instance = go.AddComponent<VegetationRunner>();
        }

        internal static void Destroy()
        {
            if (_instance == null)
            {
                return;
            }

            UnityEngine.Object.Destroy(_instance.gameObject);
            _instance = null;
        }

        private void Update()
        {
            VegetationCuller.Tick();
        }
    }
}
