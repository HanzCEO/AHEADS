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

        /// <summary>Enabled, and the "AHEADS: Concealment" mutator is ticked for this match.</summary>
        internal static bool On
        {
            get { return Enabled.Value && Mutators.Active(Mutators.Feature.Concealment); }
        }

        internal static ConfigEntry<bool> RequiresCoverage;
        internal static ConfigEntry<VehicleCover> VehicleMode;
        internal static ConfigEntry<float> MemorySeconds;
        internal static ConfigEntry<bool> Diagnostic;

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
            _loggedVehicle = 0;
            _loggedSeat = null;
        }

        /// <summary>Whether foliage or a vehicle hull hides the player from this bot's eye.</summary>
        internal static bool Hides(Actor viewer, Vector3 eye, Vector3 body)
        {
            var player = LocalPlayer.actor;
            if (player == null)
            {
                return false;
            }

            // Sitting inside a hull is cover in its own right, and needs no foliage test.
            LogSeatState(player);

            if (InConcealingVehicle(player))
            {
                LogVehicle(player);
                return true;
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
