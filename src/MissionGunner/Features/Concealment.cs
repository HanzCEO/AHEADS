using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using MapMagic;
using MapMagicDemo;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Feature 2: foliage and vehicle hulls conceal the player from bots.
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
    /// Grass is a third case, and a different kind of thing again: terrain detail, read back from
    /// the terrain's detail layers by <see cref="GrassCover"/>.
    ///
    /// Vehicle hulls are a separate case. The sight ray deliberately drops the vehicle layer
    /// (<c>CAN_SEE_RAY_NO_VEHICLE_MASK</c>) whenever either party is seated, so vanilla lets bots see
    /// straight through a tank. <c>Seat.enclosed</c> already marks "inside the hull" for armour and
    /// audio, so it is reused here to decide whether a seat conceals its occupant.
    ///
    /// Concealment only ever applies to the player. A bot that saw the player go into cover keeps
    /// them as a target and keeps firing at the last place it actually saw them, for
    /// <see cref="MemorySeconds"/> - so hiding is not an instant escape, but it does stop new bots
    /// acquiring you.
    /// </summary>
    internal static class Concealment
    {
        internal static ConfigEntry<bool> Enabled;

        /// <summary>Enabled, and the "Concealment" box on the "AHEADS: Bot Mechanics" mutator is ticked.</summary>
        internal static bool On
        {
            get { return Enabled.Value && Mutators.Active(Mutators.Feature.Concealment); }
        }

        internal static Mutators.Setting<bool> RequiresCoverage;
        internal static Mutators.Setting<VehicleCover> VehicleMode;
        internal static Mutators.Setting<float> MemorySeconds;
        internal static Mutators.Setting<bool> Diagnostic;

        /// <summary>Which kinds of vehicle seat count as cover.</summary>
        internal enum VehicleCover
        {
            Off,
            EnclosedSeats,
            AnySeat
        }

        /// <summary>One piece of foliage, as an axis-aligned box around its highest-detail mesh.</summary>
        private struct Cover
        {
            internal Vector3 Center;
            internal Vector3 Half;
        }

        private static readonly List<Cover> Covers = new List<Cover>();

        /// <summary>Size of one cover-lookup cell, in metres.</summary>
        private const float CellSize = 32f;

        /// <summary>
        /// Cover indices by grid cell. Cells are keyed by a hash, so two distant cells can share a
        /// list; that only adds a candidate the exact box test then rejects, it can never hide one.
        /// </summary>
        private static readonly Dictionary<int, List<int>> Cells = new Dictionary<int, List<int>>();
        private static readonly Stack<List<int>> FreeCells = new Stack<List<int>>();

        /// <summary>Covers too large to index cell by cell; they are tested on every query.</summary>
        private static readonly List<int> Big = new List<int>();

        private static readonly List<int> Candidates = new List<int>();

        /// <summary>The query that last tested a cover, so one cover is tested once per query.</summary>
        private static int[] _seen = new int[0];
        private static int _query;

        /// <summary>Bot actor index -> the last moment it genuinely saw the player.</summary>
        private static readonly Dictionary<int, float> LastSeen = new Dictionary<int, float>();

        private static int _loggedBlocks;
        private static int _loggedCovers;

        /// <summary>
        /// Rebuilds the cover boxes and their lookup grid. Called when the vegetation culler's set
        /// of objects changes, because MapMagic streams chunks in over several seconds. The boxes
        /// are the bounds the culler measured when it registered each object, so this no longer
        /// searches the scene or reads every renderer.
        /// </summary>
        internal static void RebuildCovers()
        {
            Covers.Clear();

            int count = VegetationCuller.EntryCount;
            for (int i = 0; i < count; i++)
            {
                Bounds bounds;
                if (!VegetationCuller.BoundsAt(i, out bounds))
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
                    var group = VegetationCuller.GroupAt(i);
                    MissionGunnerPlugin.Log.LogInfo(
                        "cover '" + (group != null ? group.name : "?") + "' halfExtents " +
                        bounds.extents.x.ToString("0.0") + "," + bounds.extents.y.ToString("0.0") + "," +
                        bounds.extents.z.ToString("0.0"));
                }
            }

            BuildGrid();
            VegetationCuller.CoversRebuilt();

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo("concealment: tracking " + Covers.Count + " cover boxes");
            }
        }

        /// <summary>Places every cover box into each grid cell its footprint touches.</summary>
        private static void BuildGrid()
        {
            foreach (var cell in Cells.Values)
            {
                cell.Clear();
                FreeCells.Push(cell);
            }

            Cells.Clear();
            Big.Clear();

            // Every query stamps the covers it has already tested, so the stamp array is exactly
            // one entry per cover and the counter starts from a clean slate.
            if (_seen.Length < Covers.Count)
            {
                _seen = new int[Covers.Count];
            }
            else
            {
                Array.Clear(_seen, 0, _seen.Length);
            }

            _query = 0;

            for (int i = 0; i < Covers.Count; i++)
            {
                var cover = Covers[i];

                int minX = Cell(cover.Center.x - cover.Half.x);
                int maxX = Cell(cover.Center.x + cover.Half.x);
                int minZ = Cell(cover.Center.z - cover.Half.z);
                int maxZ = Cell(cover.Center.z + cover.Half.z);

                // Nothing that sits in thousands of cells is a piece of foliage.
                if ((long)(maxX - minX + 1) * (maxZ - minZ + 1) > 4096)
                {
                    Big.Add(i);
                    continue;
                }

                for (int x = minX; x <= maxX; x++)
                {
                    for (int z = minZ; z <= maxZ; z++)
                    {
                        Bucket(x, z).Add(i);
                    }
                }
            }
        }

        private static int Cell(float position)
        {
            return Mathf.FloorToInt(position / CellSize);
        }

        private static int Key(int x, int z)
        {
            unchecked
            {
                return x * 73856093 ^ z * 19349663;
            }
        }

        private static List<int> Bucket(int x, int z)
        {
            int key = Key(x, z);

            List<int> cell;
            if (Cells.TryGetValue(key, out cell))
            {
                return cell;
            }

            cell = FreeCells.Count > 0 ? FreeCells.Pop() : new List<int>(8);
            Cells.Add(key, cell);
            return cell;
        }

        /// <summary>Starts a candidate set; one <see cref="Hides"/> call is one query.</summary>
        private static void BeginQuery()
        {
            Candidates.Clear();

            if (++_query == int.MaxValue)
            {
                Array.Clear(_seen, 0, _seen.Length);
                _query = 1;
            }
        }

        private static void AddCell(int x, int z)
        {
            List<int> cell;
            if (!Cells.TryGetValue(Key(x, z), out cell))
            {
                return;
            }

            for (int i = 0; i < cell.Count; i++)
            {
                int cover = cell[i];
                if (_seen[cover] == _query)
                {
                    continue;
                }

                _seen[cover] = _query;
                Candidates.Add(cover);
            }
        }

        private static void AddBig()
        {
            for (int i = 0; i < Big.Count; i++)
            {
                int cover = Big[i];
                if (_seen[cover] == _query)
                {
                    continue;
                }

                _seen[cover] = _query;
                Candidates.Add(cover);
            }
        }

        /// <summary>
        /// The cell a point stands in holds every box that can contain it: a box is filed under
        /// every cell of its own footprint.
        /// </summary>
        private static void CollectAround(Vector3 point)
        {
            AddBig();
            AddCell(Cell(point.x), Cell(point.z));
        }

        /// <summary>The cells the sight line's ground projection crosses.</summary>
        private static void CollectAlong(Vector3 from, Vector3 to)
        {
            AddBig();

            float dx = to.x - from.x;
            float dz = to.z - from.z;
            int steps = Mathf.Max(1, Mathf.CeilToInt(Mathf.Sqrt(dx * dx + dz * dz) / (CellSize * 0.5f)));

            int lastX = int.MinValue;
            int lastZ = int.MinValue;

            for (int step = 0; step <= steps; step++)
            {
                float t = (float)step / steps;
                int x = Cell(from.x + dx * t);
                int z = Cell(from.z + dz * t);

                if (x == lastX && z == lastZ)
                {
                    continue;
                }

                lastX = x;
                lastZ = z;

                // Half a cell per step can cross into a diagonal cell and skip its two neighbours,
                // so the ring around each sample is read too.
                for (int ox = -1; ox <= 1; ox++)
                {
                    for (int oz = -1; oz <= 1; oz++)
                    {
                        AddCell(x + ox, z + oz);
                    }
                }
            }
        }

        /// <summary>Forgets who has seen the player; call when a level loads.</summary>
        internal static void ResetSight()
        {
            LastSeen.Clear();
            _loggedBlocks = 0;
            _loggedCovers = 0;
            _loggedVehicle = 0;
            _loggedSeat = null;
        }

        /// <summary>Whether foliage or a vehicle hull hides the player from this bot's eye.</summary>
        internal static bool Hides(Actor viewer, Vector3 eye, Vector3 body)
        {
            var player = LocalPlayer.actor;
            return HidesTarget(viewer, player, eye, body);
        }

        /// <summary>The same concealment rules for either team's soldiers and the visor.</summary>
        internal static bool HidesTarget(Actor viewer, Actor player, Vector3 eye, Vector3 body)
        {
            if (player == null)
            {
                return false;
            }

            // Sitting inside a hull is cover in its own right, and needs no foliage test.
            if (player == LocalPlayer.actor) { LogSeatState(player); }

            if (InConcealingVehicle(player))
            {
                if (player == LocalPlayer.actor) { LogVehicle(player); }
                return true;
            }

            // Low in the grass. The grass is terrain detail with no colliders, so the game's own
            // sight ray goes straight through it; see GrassCover.
            if (GrassCover.Hides(player, eye, body))
            {
                return true;
            }

            // The common case: the player is standing inside a bush. Only the boxes filed under the
            // player's own grid cell can contain them, so this no longer walks the whole level.
            var feet = player.Position();
            BeginQuery();
            CollectAround(body);
            CollectAround(feet);

            for (int i = 0; i < Candidates.Count; i++)
            {
                var cover = Covers[Candidates[i]];
                if (Contains(cover, body) || Contains(cover, feet))
                {
                    return true;
                }
            }

            if (!RequiresCoverage.Value)
            {
                return false;
            }

            // Otherwise foliage may be lying across the line of sight, so only the boxes along
            // that line have to be tested.
            CollectAlong(eye, body);

            for (int i = 0; i < Candidates.Count; i++)
            {
                if (SegmentHits(Covers[Candidates[i]], eye, body))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Whether the player is sitting somewhere a bot cannot see them. <c>Seat.enclosed</c> is the
        /// game's own "you are inside the hull" marker, already used for armour rating and muffled
        /// audio, so a tank or APC hides its occupants while an open jeep or helicopter does not.
        /// </summary>
        private static bool InConcealingVehicle(Actor player)
        {
            if (VehicleMode.Value == VehicleCover.Off || !player.IsSeated())
            {
                return false;
            }

            var seat = player.seat;
            if (seat == null)
            {
                return false;
            }

            return VehicleMode.Value == VehicleCover.AnySeat || seat.enclosed;
        }

        private static int _loggedVehicle;
        private static Seat _loggedSeat;

        /// <summary>
        /// Reports the player's seat once per seat change, so it is obvious from the log whether the
        /// game really marks a given vehicle as enclosed.
        /// </summary>
        private static void LogSeatState(Actor player)
        {
            if (!Diagnostic.Value)
            {
                return;
            }

            if (!player.IsSeated())
            {
                // Clearing this makes re-entering the same seat log again.
                _loggedSeat = null;
                return;
            }

            var seat = player.seat;
            if (seat == _loggedSeat)
            {
                return;
            }

            _loggedSeat = seat;
            MissionGunnerPlugin.Log.LogInfo(
                "player seated: enclosed=" + (seat != null && seat.enclosed) +
                " vehicle=" + (seat != null && seat.vehicle != null ? seat.vehicle.name : "?") +
                " concealing=" + InConcealingVehicle(player));
        }

        private static void LogVehicle(Actor player)
        {
            if (!Diagnostic.Value || _loggedVehicle++ >= 5)
            {
                return;
            }

            var seat = player.seat;
            MissionGunnerPlugin.Log.LogInfo(
                "vehicle hull hid the player: seat enclosed=" + (seat != null && seat.enclosed) +
                " vehicle=" + (seat != null && seat.vehicle != null ? seat.vehicle.name : "?"));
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
                    "cover hid the player from a bot" +
                    (Remembers(viewer) ? " that had already spotted them" : " that had not"));
            }
        }

        private static int _converted;

        /// <summary>Counts the times vanilla could see the player and cover took that away.</summary>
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
                    "converted: bot could see the player but cover hid them (total " + _converted + ")");
            }
        }
    }
}
