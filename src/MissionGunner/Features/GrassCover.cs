using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Part of feature 2, concealment: a player low in the grass is hard to pick out.
    ///
    /// Grass has no colliders and no objects of its own - it is the terrain's detail layers, which
    /// MapMagic fills chunk by chunk as the map streams in (<c>GrassOutput.Apply</c> writes them with
    /// <c>SetDetailLayer</c>). So neither the game's sight raycast nor the foliage boxes know it is
    /// there. It is read back here from the same layers the renderer draws: how many grass instances
    /// stand within a metre of the player, and how tall each kind is.
    ///
    /// Two numbers come out of that, and both have to be there for the grass to hide anyone:
    ///
    ///   * <b>Coverage</b> - how much of the ground around the player is grass, from the instance
    ///     count per square metre. A few tufts hide nothing.
    ///   * <b>Height</b> - how tall the grass is against how much of the player sticks up out of it:
    ///     ankle grass hides a man lying in it, waist-high grass a man crouched in it, and only reeds
    ///     taller than a man hide him standing.
    ///
    /// Even then the grass is not a wall. A bot close by sees the man in it anyway
    /// (<see cref="SeenWithin"/>; further for thin or short grass), a bot looking down into it from
    /// a height sees over it, a man running through it shakes it, and a muzzle flash in it gives
    /// him away. Like the rest of concealment it only stops a fresh sighting: a bot that already saw
    /// the player keeps hunting him for the sight memory.
    ///
    /// <b>Cost.</b> The sight check runs for every bot every few frames, so it never touches the
    /// terrain. The grass around the player is sampled at most five times a second (sooner when
    /// they move), and each kind of grass's height is worked out once per terrain.
    /// </summary>
    internal static class GrassCover
    {
        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<float> SeenWithinMetres;

        internal static bool On
        {
            get { return Enabled != null && Enabled.Value; }
        }

        /// <summary>A bot this close sees a man in the thickest grass; thin grass is seen through from further.</summary>
        private static float SeenWithin
        {
            get { return Mathf.Max(1f, SeenWithinMetres.Value); }
        }

        /// <summary>How far round the player the grass is read, metres.</summary>
        private const float SampleRadius = 1f;

        private const float SampleEvery = 0.2f;
        private const float ResampleMoved = 0.4f;

        /// <summary>Looking down into grass from steeper than this sees over it.</summary>
        private const float OverheadDegrees = 30f;

        /// <summary>A shot from the grass gives the shooter away for this long.</summary>
        private const float FlashSeconds = 1.5f;

        /// <summary>Running shakes the grass: faster than this, nothing is hidden; half of it halves it.</summary>
        private const float RunSpeed = 4f;

        private static float _sampledAt = -999f;
        private static Vector3 _sampledPosition;
        private static float _strength;
        private static float _height;
        private static float _coverage;
        private static float _speed;
        private static Vector3 _lastPosition;
        private static float _lastPositionAt = -999f;
        private static int _logged;

        private sealed class Kinds
        {
            internal float[] Heights;
            internal float CheckedAt;
        }

        private static readonly Dictionary<TerrainData, Kinds> HeightsOf = new Dictionary<TerrainData, Kinds>();

        private static FieldInfo _lastFired;

        internal static void Reset()
        {
            HeightsOf.Clear();
            _sampledAt = -999f;
            _strength = 0f;
            _lastPositionAt = -999f;
            _logged = 0;
        }

        /// <summary>Whether the grass the player is in hides them from this bot's eye.</summary>
        internal static bool Hides(Actor player, Vector3 eye, Vector3 body)
        {
            if (!On || player == null || player.dead || player.IsSeated())
            {
                return false;
            }

            float strength = Strength(player);
            if (strength <= 0.01f)
            {
                return false;
            }

            if (FiredRecently(player))
            {
                return false;
            }

            Vector3 flat = eye - body;
            flat.y = 0f;
            float distance = flat.magnitude;

            // Thick, tall grass: seen only close by. Thin or short grass: seen from further, up to
            // four times as far for grass that barely counts.
            float seen = Mathf.Lerp(SeenWithin * 4f, SeenWithin, strength);
            if (distance <= seen)
            {
                return false;
            }

            // A bot on a roof or a ridge looks down into the grass rather than through it.
            float down = Mathf.Atan2(eye.y - body.y, Mathf.Max(0.01f, distance)) * Mathf.Rad2Deg;
            if (down > OverheadDegrees)
            {
                return false;
            }

            return true;
        }

        /// <summary>How well the grass around the player hides them, 0 not at all to 1 fully; cached.</summary>
        private static float Strength(Actor player)
        {
            float now = Time.time;
            Vector3 position = player.Position();

            if (now - _sampledAt < SampleEvery && (position - _sampledPosition).sqrMagnitude < ResampleMoved * ResampleMoved)
            {
                return _strength;
            }

            // Speed from the samples themselves: no velocity read off the controller is needed.
            if (now - _lastPositionAt > 0.05f && now - _lastPositionAt < 1f)
            {
                Vector3 moved = position - _lastPosition;
                moved.y = 0f;
                _speed = moved.magnitude / (now - _lastPositionAt);
            }
            else if (now - _lastPositionAt >= 1f)
            {
                _speed = 0f;
            }

            _lastPosition = position;
            _lastPositionAt = now;
            _sampledAt = now;
            _sampledPosition = position;

            float height;
            float coverage;
            if (!Sample(position, out height, out coverage))
            {
                _strength = 0f;
                _height = 0f;
                _coverage = 0f;
                return 0f;
            }

            _height = height;
            _coverage = coverage;

            // How much of the man sticks up out of the grass. Blades lean and overlap, so grass a
            // little shorter than him still closes over him.
            float exposed = Exposed(player.stance);
            float tall = Mathf.Clamp01((height * 1.15f - exposed * 0.85f) / (exposed * 0.3f));
            float thick = Mathf.Clamp01((coverage - 0.25f) / 0.45f);
            float strength = tall * thick;

            if (_speed > RunSpeed)
            {
                strength = 0f;
            }
            else if (_speed > RunSpeed * 0.5f)
            {
                strength *= 0.5f;
            }

            if (Concealment.Diagnostic.Value && Mathf.Abs(strength - _strength) > 0.2f && _logged++ < 40)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "grass: " + height.ToString("0.00") + " m tall, " + Mathf.RoundToInt(coverage * 100f) +
                    "% cover, " + player.stance + " - hides " + Mathf.RoundToInt(strength * 100f) + "%");
            }

            _strength = strength;
            return strength;
        }

        /// <summary>How tall the part of the player above the ground is, by stance, metres.</summary>
        private static float Exposed(Actor.Stance stance)
        {
            switch (stance)
            {
                case Actor.Stance.Prone:
                    return 0.35f;
                case Actor.Stance.Crouch:
                    return 0.95f;
                default:
                    return 1.65f;
            }
        }

        /// <summary>
        /// The grass within <see cref="SampleRadius"/> of a point: its height, weighted by how much
        /// of each kind there is, and its coverage of the ground. False where there is no grass.
        /// </summary>
        private static bool Sample(Vector3 position, out float height, out float coverage)
        {
            height = 0f;
            coverage = 0f;

            Terrain terrain = TerrainAt(position);
            if (terrain == null || terrain.terrainData == null || !terrain.drawTreesAndFoliage)
            {
                return false;
            }

            TerrainData data = terrain.terrainData;
            int width = data.detailWidth;
            int depth = data.detailHeight;
            if (width <= 0 || depth <= 0)
            {
                return false;
            }

            float[] heights = KindHeights(data);
            if (heights == null || heights.Length == 0)
            {
                return false;
            }

            Vector3 size = data.size;
            Vector3 local = position - terrain.GetPosition();
            float cellX = size.x / width;
            float cellZ = size.z / depth;

            int cx = Mathf.FloorToInt(local.x / cellX);
            int cz = Mathf.FloorToInt(local.z / cellZ);
            int rx = Mathf.Clamp(Mathf.CeilToInt(SampleRadius / cellX), 0, 4);
            int rz = Mathf.Clamp(Mathf.CeilToInt(SampleRadius / cellZ), 0, 4);

            int x0 = Mathf.Clamp(cx - rx, 0, width - 1);
            int z0 = Mathf.Clamp(cz - rz, 0, depth - 1);
            int x1 = Mathf.Clamp(cx + rx, 0, width - 1);
            int z1 = Mathf.Clamp(cz + rz, 0, depth - 1);
            int w = x1 - x0 + 1;
            int h = z1 - z0 + 1;
            float area = w * cellX * h * cellZ;
            if (area <= 0.0001f)
            {
                return false;
            }

            // What the renderer actually draws: the terrain's density setting thins the instances out.
            float drawn = Mathf.Clamp01(terrain.detailObjectDensity);

            float weighted = 0f;
            float perMetreTotal = 0f;

            int layers = heights.Length;
            for (int layer = 0; layer < layers; layer++)
            {
                int[,] counts;
                try
                {
                    counts = data.GetDetailLayer(x0, z0, w, h, layer);
                }
                catch (System.Exception)
                {
                    continue;
                }

                long total = 0;
                for (int i = 0; i < counts.GetLength(0); i++)
                {
                    for (int j = 0; j < counts.GetLength(1); j++)
                    {
                        total += counts[i, j];
                    }
                }

                if (total == 0)
                {
                    continue;
                }

                float perMetre = total * drawn / area;
                perMetreTotal += perMetre;
                weighted += perMetre * heights[layer];
            }

            if (perMetreTotal <= 0.0001f)
            {
                return false;
            }

            height = weighted / perMetreTotal;

            // Each instance is a clump about half a metre across, so the ground is covered the way
            // overlapping discs cover it: two clumps a square metre is most of it.
            coverage = 1f - Mathf.Exp(-perMetreTotal * 0.8f);
            return true;
        }

        /// <summary>The terrain under a point. MapMagic maps are a grid of chunk terrains.</summary>
        private static Terrain TerrainAt(Vector3 position)
        {
            Terrain[] terrains = Terrain.activeTerrains;
            for (int i = 0; i < terrains.Length; i++)
            {
                Terrain terrain = terrains[i];
                if (terrain == null || terrain.terrainData == null)
                {
                    continue;
                }

                Vector3 origin = terrain.GetPosition();
                Vector3 size = terrain.terrainData.size;
                if (position.x >= origin.x && position.x < origin.x + size.x &&
                    position.z >= origin.z && position.z < origin.z + size.z)
                {
                    return terrain;
                }
            }

            return null;
        }

        /// <summary>
        /// How tall each kind of grass on this terrain stands, metres, by detail layer. Rechecked every
        /// couple of seconds, because MapMagic replaces a chunk's prototypes when it regenerates it.
        /// </summary>
        private static float[] KindHeights(TerrainData data)
        {
            Kinds kinds;
            if (HeightsOf.TryGetValue(data, out kinds) && Time.time - kinds.CheckedAt < 2f)
            {
                return kinds.Heights;
            }

            if (kinds == null)
            {
                if (HeightsOf.Count > 256)
                {
                    HeightsOf.Clear();
                }

                kinds = new Kinds();
                HeightsOf[data] = kinds;
            }

            DetailPrototype[] prototypes = data.detailPrototypes;
            var heights = new float[prototypes.Length];
            for (int i = 0; i < prototypes.Length; i++)
            {
                heights[i] = HeightOf(prototypes[i]);
            }

            kinds.Heights = heights;
            kinds.CheckedAt = Time.time;
            return heights;
        }

        /// <summary>
        /// The height of one kind of grass. A texture grass's height range is in metres; a mesh
        /// grass's range scales the mesh, so its own height is multiplied in.
        /// </summary>
        private static float HeightOf(DetailPrototype prototype)
        {
            if (prototype == null)
            {
                return 0f;
            }

            float scale = (prototype.minHeight + prototype.maxHeight) * 0.5f;
            if (!prototype.usePrototypeMesh)
            {
                return scale;
            }

            GameObject model = prototype.prototype;
            if (model == null)
            {
                return scale;
            }

            float tallest = 0f;
            var filters = model.GetComponentsInChildren<MeshFilter>(true);
            for (int i = 0; i < filters.Length; i++)
            {
                Mesh mesh = filters[i].sharedMesh;
                if (mesh == null)
                {
                    continue;
                }

                float top = mesh.bounds.max.y * filters[i].transform.lossyScale.y;
                if (top > tallest)
                {
                    tallest = top;
                }
            }

            return tallest > 0f ? tallest * scale : scale;
        }

        /// <summary>Whether the player's weapon has fired in the last <see cref="FlashSeconds"/>.</summary>
        private static bool FiredRecently(Actor player)
        {
            Weapon weapon = player.activeWeapon;
            if (weapon == null)
            {
                return false;
            }

            if (_lastFired == null)
            {
                _lastFired = typeof(Weapon).GetField("lastFiredTimestamp",
                                                     BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (_lastFired == null)
                {
                    return false;
                }
            }

            float fired = (float)_lastFired.GetValue(weapon);
            return fired > 0f && Time.time - fired < FlashSeconds;
        }
    }
}
