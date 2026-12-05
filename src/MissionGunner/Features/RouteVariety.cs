using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using Pathfinding;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Feature 4: stop bots walking the same line every time.
    ///
    /// The A* funnel modifier only emits the *corners* of a path. Across open ground that is a
    /// two-point list - start and destination - so the path is a perfectly straight line. Nothing
    /// in the route depends on which bot is walking it, so a squad marches in one column, and a
    /// bot that dies and respawns onto the same order retraces the identical line, again and again.
    ///
    /// This reshapes the finished path instead of second-guessing A*: long segments are subdivided
    /// and the new points are pushed sideways along a smooth curve. Every bot gets a stable
    /// "walking style" - a preferred side and a bow amount - derived from its actor index and how
    /// many times that slot has respawned. The result is stable for one life (a bot does not
    /// wobble between repaths to the same place) but different for every bot and every respawn.
    ///
    /// Every displaced point is checked against the infantry navmesh before it is used, so a bend
    /// that would put a bot over a ledge or into a wall is dropped rather than followed. Link
    /// nodes (ladders, jumps) are never moved, and the first and last waypoints stay exact so the
    /// bot still starts where it stands and still arrives on its cover point or vehicle.
    /// </summary>
    internal static class RouteVariety
    {
        internal static ConfigEntry<bool> Enabled;

        /// <summary>Enabled, and the "Bot Route Variety" box on the "AHEADS: Bot Mechanics" mutator is ticked.</summary>
        internal static bool On
        {
            get { return Enabled.Value && Mutators.Active(Mutators.Feature.RouteVariety); }
        }

        internal static Mutators.Setting<float> BowDistance;
        internal static Mutators.Setting<float> SideBias;
        internal static Mutators.Setting<float> WaypointSpacing;
        internal static Mutators.Setting<bool> Diagnostic;

        /// <summary>Below this path length a bend is pointless and only risks clipping cover.</summary>
        private const float MinimumLength = 10f;

        /// <summary>A displaced point further than this from the navmesh is rejected.</summary>
        private const float NavmeshTolerance = 0.4f;

        // How finely a rebuilt leg is checked before the route is adopted, and the cap on how many
        // samples one leg may cost. Paths are rebuilt once per completed path, not per frame.
        private const float LegSampleSpacing = 1.5f;
        private const int MaxLegSamples = 12;

        private const int MaxInsertedPoints = 32;

        private struct Style
        {
            internal float Phase;
            internal float Bias;
            internal float Amplitude;
        }

        /// <summary>Actor index -> walking style for the current life.</summary>
        private static readonly Dictionary<int, Style> Styles = new Dictionary<int, Style>();

        /// <summary>Actor index -> how many times that slot has spawned this level.</summary>
        private static readonly Dictionary<int, int> Lifetimes = new Dictionary<int, int>();

        private static readonly List<Vector3> Rebuilt = new List<Vector3>(64);
        private static readonly List<bool> RebuiltLinks = new List<bool>(64);
        private static readonly List<float> ArcLengths = new List<float>(64);

        private static FieldInfo _waypointField;
        private static FieldInfo _laddersField;
        private static NNConstraint _navmeshConstraint;
        private static int _reshaped;
        private static int _rejected;
        private static int _logged;

        internal static void Reset()
        {
            Styles.Clear();
            Lifetimes.Clear();
            _reshaped = 0;
            _rejected = 0;
            _logged = 0;
        }

        /// <summary>
        /// Actor indices are reused by respawns, so bump the lifetime counter and drop the cached
        /// style. The next path this slot computes gets a fresh walking style.
        /// </summary>
        internal static void OnSpawn(AiActorController bot)
        {
            if (bot == null)
            {
                return;
            }

            int key = Key(bot);

            int lifetime;
            Lifetimes.TryGetValue(key, out lifetime);
            Lifetimes[key] = lifetime + 1;

            Styles.Remove(key);
        }

        /// <summary>
        /// Rebuilds <paramref name="path"/> in place as a smoothly bent version of itself. Called
        /// after the game has accepted a path, so the list is the one the bot will follow.
        /// </summary>
        internal static void Reshape(AiActorController bot, Path path)
        {
            if (!On || bot == null || bot.actor == null || path == null)
            {
                return;
            }

            if (path.error)
            {
                return;
            }

            var list = bot.vectorPath;

            // OnPathComplete returns early when its own verify callback rejects the path, leaving
            // the previous path in place. Reshaping that stale list would corrupt a path the bot is
            // already following, so only touch the list the game just assigned.
            if (list == null || !ReferenceEquals(list, path.vectorPath))
            {
                return;
            }

            if (list.Count < 2)
            {
                return;
            }

            var actor = bot.actor;

            // Vehicles, ladders, water and parachutes each constrain movement in ways a lateral
            // offset would fight with.
            if (actor.IsSeated() || actor.IsSwimming() || actor.IsOnLadder() ||
                BotDirector.Traversing(actor) || actor.parachuteDeployed || actor.dead ||
                bot.IsMovingToCover() || bot.IsFollowingScriptedPath())
            {
                return;
            }

            // Ladder sections record their entry waypoint by index. Inserting points would make
            // those indices point at the wrong place, so leave any path that uses a ladder alone.
            if (HasLadders(bot))
            {
                return;
            }

            // The new ground traversal projects along the next waypoint's slope. Preserve native
            // paths over stairs and steep changes instead of moving their corners sideways.
            for (int i = 1; i < list.Count; i++)
            {
                Vector3 leg = list[i] - list[i - 1];
                if (Mathf.Abs(leg.y) > Mathf.Max(0.5f, leg.ToGround().magnitude * 0.2f)) { return; }
            }

            var style = GetStyle(bot);

            if (style.Amplitude <= 0f && style.Bias == 0f)
            {
                return;
            }

            if (!BuildArcLengths(list))
            {
                return;
            }

            float total = ArcLengths[ArcLengths.Count - 1];
            if (total < MinimumLength)
            {
                return;
            }

            // A short hop gets a single gentle bow; a long advance gets a slow undulation. Tying
            // this to length keeps the shape looking like a route choice rather than a swerve.
            float waves = Mathf.Clamp(total / 120f, 0.5f, 2f);

            var originalLinks = bot.isLinkNode;
            int count = list.Count;

            Rebuilt.Clear();
            RebuiltLinks.Clear();

            // Where each original waypoint ends up after insertion, so the bot's current waypoint
            // index can be remapped instead of pointing at a different corner.
            var newIndex = new int[count];

            int inserted = 0;
            bool changed = false;

            for (int i = 0; i < count; i++)
            {
                bool isLink = originalLinks != null && i < originalLinks.Length && originalLinks[i];
                bool isEndpoint = i == 0 || i == count - 1;

                newIndex[i] = Rebuilt.Count;

                Vector3 point = list[i];

                if (!isLink && !isEndpoint)
                {
                    Vector3 bent = Bend(bot, point, i, style, total, waves);

                    if ((bent - point).sqrMagnitude > 0.0001f)
                    {
                        changed = true;
                    }

                    point = bent;
                }

                Rebuilt.Add(point);
                RebuiltLinks.Add(isLink);

                if (i == count - 1)
                {
                    break;
                }

                // Never subdivide into or out of a link: the ladder/jump point must stay a single
                // waypoint or the traversal logic stops matching it.
                if (isLink)
                {
                    continue;
                }

                if (originalLinks != null && i + 1 < originalLinks.Length && originalLinks[i + 1])
                {
                    continue;
                }

                if (inserted >= MaxInsertedPoints)
                {
                    continue;
                }

                Vector3 from = list[i];
                Vector3 to = list[i + 1];

                float segment = (to - from).ToGround().magnitude;
                if (segment < WaypointSpacing.Value)
                {
                    continue;
                }

                int steps = Mathf.Clamp(Mathf.RoundToInt(segment / WaypointSpacing.Value) - 1, 1, 24);

                for (int k = 1; k <= steps && inserted < MaxInsertedPoints; k++)
                {
                    float local = k / (float)(steps + 1);
                    Vector3 mid = Vector3.Lerp(from, to, local);
                    Vector3 tangent = (to - from).ToGround().normalized;

                    Rebuilt.Add(BendAlong(bot, mid, tangent, ArcLengths[i] + segment * local,
                                          total, style, waves, 1f));
                    RebuiltLinks.Add(false);
                    inserted++;
                    changed = true;
                }
            }

            if (!changed)
            {
                return;
            }

            // The bends were each checked on their own, but a path is walked as straight lines
            // between waypoints. Two points can both sit on the navmesh and still have a wall
            // between them, which is how a bot walks through one. The rebuilt line is checked
            // segment by segment before it is adopted; if any part of it is not walkable the whole
            // path is left exactly as A* returned it, which is guaranteed clear.
            if (!IsRouteWalkable(Rebuilt))
            {
                _rejected++;

                if (Diagnostic.Value && _rejected <= 20)
                {
                    MissionGunnerPlugin.Log.LogInfo(
                        "route variety: actor " + ActorKey(bot) +
                        " bend rejected - the bent route crossed ground the bot cannot walk");
                }

                return;
            }

            list.Clear();
            list.AddRange(Rebuilt);

            var links = new bool[list.Count];
            for (int i = 0; i < links.Length; i++)
            {
                links[i] = i < RebuiltLinks.Count && RebuiltLinks[i];
            }

            bot.isLinkNode = links;

            RemapWaypoint(bot, newIndex, list);

            _reshaped++;

            if (Diagnostic.Value && _logged++ < 20)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "route variety: actor " + ActorKey(bot) + " path of " +
                    total.ToString("0") + "m rebuilt with " + inserted + " inserted waypoints, " +
                    "bow " + style.Amplitude.ToString("0.0") + "m bias " +
                    style.Bias.ToString("0.0") + "m");
            }
        }

        /// <summary>
        /// Whether this path contains a ladder section. Ladder sections store their entry point as
        /// an index into the waypoint list, which inserting points would invalidate.
        /// </summary>
        private static bool HasLadders(AiActorController bot)
        {
            if (_laddersField == null)
            {
                _laddersField = typeof(AiActorController).GetField(
                    "laddersInPath", BindingFlags.Instance | BindingFlags.NonPublic);
            }

            if (_laddersField == null)
            {
                return false;
            }

            var ladders = _laddersField.GetValue(bot) as System.Collections.IList;
            return ladders != null && ladders.Count > 0;
        }

        private static bool BuildArcLengths(List<Vector3> list)        {
            ArcLengths.Clear();
            ArcLengths.Add(0f);

            float total = 0f;

            for (int i = 1; i < list.Count; i++)
            {
                total += (list[i] - list[i - 1]).ToGround().magnitude;
                ArcLengths.Add(total);
            }

            return total > 0f;
        }

        private static Vector3 Bend(AiActorController bot, Vector3 point, int index, Style style,
                                    float total, float waves)
        {
            var list = bot.vectorPath;

            Vector3 previous = list[Mathf.Max(0, index - 1)];
            Vector3 next = list[Mathf.Min(list.Count - 1, index + 1)];
            Vector3 tangent = (next - previous).ToGround();

            if (tangent.sqrMagnitude < 0.0001f)
            {
                return point;
            }

            // Ease the bend out at sharp corners so it cannot cut through the obstacle the corner
            // was routed around. A straight run scores 1 and keeps the full bend.
            Vector3 incoming = (point - previous).ToGround().normalized;
            Vector3 outgoing = (next - point).ToGround().normalized;
            float corner = Mathf.Clamp01((Vector3.Dot(incoming, outgoing) + 1f) * 0.5f);

            return BendAlong(bot, point, tangent.normalized, ArcLengths[index], total, style,
                             waves, corner);
        }

        private static Vector3 BendAlong(AiActorController bot, Vector3 point, Vector3 tangent,
                                         float distance, float total, Style style, float waves,
                                         float scale)
        {
            if (scale <= 0.0001f || tangent.sqrMagnitude < 0.0001f)
            {
                return point;
            }

            float t = Mathf.Clamp01(distance / total);

            // Zero at both ends so the bot starts where it stands and still reaches the exact
            // destination (cover point, vehicle seat, capture node).
            float taper = Mathf.Sin(Mathf.PI * t);
            if (taper <= 0.0001f)
            {
                return point;
            }

            float wave = Mathf.Sin(2f * Mathf.PI * waves * t + style.Phase);
            float amount = taper * scale * (style.Bias + style.Amplitude * wave);

            if (Mathf.Abs(amount) < 0.05f)
            {
                return point;
            }

            var sideways = new Vector3(-tangent.z, 0f, tangent.x);

            Vector3 candidate = point + sideways * amount;

            if (IsOnNavmesh(candidate))
            {
                return candidate;
            }

            // Too close to an edge: try half the bend before giving up entirely.
            candidate = point + sideways * (amount * 0.5f);

            if (IsOnNavmesh(candidate))
            {
                return candidate;
            }

            _rejected++;

            if (Diagnostic.Value && _rejected <= 20)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "route variety: actor " + ActorKey(bot) +
                    " bend rejected - it left the navmesh, using the A* point");
            }

            return point;
        }

        /// <summary>
        /// Whether a displaced point is still close enough to walkable infantry navmesh. Without
        /// this a bend could place a waypoint over a cliff edge, and Actor's ground projection
        /// would then drop the bot.
        /// </summary>
        private static bool IsOnNavmesh(Vector3 point)        {
            var astar = AstarPath.active;
            if (astar == null)
            {
                // Nothing to validate against; the bend is at most a few metres and the original
                // point it replaces was already on the mesh.
                return true;
            }

            var constraint = _navmeshConstraint;
            if (constraint == null)
            {
                constraint = NNConstraint.Default;
                _navmeshConstraint = constraint;
            }

            int mask = PathfindingManager.infantryGraphMask;
            constraint.graphMask = mask != 0 ? mask : -1;

            NNInfo info = astar.GetNearest(point, constraint);

            if (info.node == null)
            {
                return false;
            }

            return (info.position - point).sqrMagnitude <= NavmeshTolerance * NavmeshTolerance;
        }

        /// <summary>
        /// Whether every straight leg of a rebuilt route stays on walkable ground. A bot walks the
        /// line between two waypoints, not the waypoints themselves, so checking the corners is not
        /// enough: a bend that rounds a corner can put a wall between two perfectly good points, and
        /// the bot then walks through the wall and stands there.
        /// </summary>
        private static bool IsRouteWalkable(List<Vector3> route)
        {
            for (int i = 1; i < route.Count; i++)
            {
                if (!IsLegWalkable(route[i - 1], route[i]))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsLegWalkable(Vector3 from, Vector3 to)
        {
            Vector3 delta = to - from;
            delta.y = 0f;
            float length = delta.magnitude;

            // Short legs are the spacing between inserted points; the endpoints are already checked.
            if (length < 0.5f)
            {
                return true;
            }

            int steps = Mathf.Clamp(Mathf.CeilToInt(length / LegSampleSpacing), 1, MaxLegSamples);
            Vector3 direction = delta / length;

            for (int i = 1; i < steps; i++)
            {
                Vector3 sample = from + direction * (length * i / steps);
                if (!IsOnNavmesh(sample))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Keeps the bot's current waypoint pointing at the same corner it was on before the list
        /// was rebuilt. Insertions only ever land after the current index, but remapping is cheap
        /// and removes the whole class of "skipped a corner" bugs.
        /// </summary>
        private static void RemapWaypoint(AiActorController bot, int[] newIndex, List<Vector3> list)
        {
            int current = GetWaypoint(bot);

            if (current < 0 || current >= newIndex.Length)
            {
                return;
            }

            int remapped = Mathf.Clamp(newIndex[current], 0, list.Count - 1);

            SetWaypoint(bot, remapped);
            bot.currentWaypoint = list[remapped];

            int future = Mathf.Clamp(remapped + 1, 0, list.Count - 1);
            bot.futureWaypoint = list[future];
        }

        private static int GetWaypoint(AiActorController bot)
        {
            if (_waypointField == null)
            {
                _waypointField = typeof(AiActorController).GetField(
                    "waypoint", BindingFlags.Instance | BindingFlags.NonPublic);
            }

            if (_waypointField == null)
            {
                return -1;
            }

            return (int)_waypointField.GetValue(bot);
        }

        private static void SetWaypoint(AiActorController bot, int waypoint)
        {
            if (_waypointField != null)
            {
                _waypointField.SetValue(bot, waypoint);
            }
        }

        private static Style GetStyle(AiActorController bot)
        {
            int key = Key(bot);

            Style style;
            if (Styles.TryGetValue(key, out style))
            {
                return style;
            }

            int lifetime;
            Lifetimes.TryGetValue(key, out lifetime);

            // Deterministic per bot per life: stable while it is alive, different after it dies,
            // and different from every other bot alive at the same time.
            int seed = unchecked(key * 73856093 ^ (lifetime + 1) * 19349663);
            var random = new System.Random(seed);

            float bow = BowDistance.Value;

            style = new Style
            {
                Phase = (float)random.NextDouble() * Mathf.PI * 2f,
                Bias = ((float)random.NextDouble() * 2f - 1f) * SideBias.Value,
                Amplitude = bow * (0.6f + 0.4f * (float)random.NextDouble())
            };

            Styles[key] = style;
            return style;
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
            return bot.actor != null ? bot.actor.actorIndex : -1;
        }
    }
}
