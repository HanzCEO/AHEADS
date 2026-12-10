using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace MissionGunner
{
    internal static partial class Suppression
    {
        // World geometry, projectile blockers and vehicle hulls.
        private const int FireCoverMask = 32769 | (1 << 12);
        private const int TraceCapacity = 2048;
        private const float MergeSeconds = 0.09f;
        private const float LaneMemory = 1.55f;
        private const float LocalMemory = 0.65f;
        private const float DuckThreshold = 0.40f;
        private const float CrossingThreshold = 0.50f;
        private const float RepeatedFireWeight = 0.68f;
        private const float ScanInterval = 0.15f;

        internal sealed class Shot
        {
            internal int Id;
            internal int Team;
            internal int LastTrace = -1;
            internal bool StartledPlayer;
            internal bool CustomFlyby;
            internal bool StockFlyby;
        }

        private struct Trace
        {
            internal Vector3 From;
            internal Vector3 To;
            internal float Started;
            internal float Ended;
            internal int ShotId;
            internal int Team;
            internal bool Stopped;
        }

        private sealed class BotState
        {
            internal float DownUntil;
            internal float Pressure;
            internal float NextLaneCheck;
            internal Vector3 CheckedEnd;
            internal bool LaneHot;
            internal float LaneBecameHot;
            internal float LaneLastHot = float.NegativeInfinity;
        }

        private static ConditionalWeakTable<Projectile, Shot> _shots = new ConditionalWeakTable<Projectile, Shot>();
        private static readonly Dictionary<int, BotState> Bots = new Dictionary<int, BotState>();
        private static readonly Trace[] Traces = new Trace[TraceCapacity];
        private static int _shotId;
        private static int _traceNext;
        private static int _traceCount;
        private static float _nextBotScan;
        private static int _loggedDown;
        private static int _loggedHolds;

        private static void ResetFire()
        {
            _shots = new ConditionalWeakTable<Projectile, Shot>();
            Bots.Clear();
            Array.Clear(Traces, 0, Traces.Length);
            _shotId = 0;
            _traceNext = 0;
            _traceCount = 0;
            _nextBotScan = 0f;
            _loggedDown = 0;
            _loggedHolds = 0;
        }

        internal static Shot TrackShot(Projectile projectile)
        {
            if (!On || projectile is ExplodingProjectile || projectile.velocity.sqrMagnitude < 1600f)
            {
                return null;
            }

            var shooter = projectile.killCredit;
            if (shooter == null || shooter.team < 0) { return null; }

            Shot shot;
            if (!_shots.TryGetValue(projectile, out shot))
            {
                shot = new Shot { Id = ++_shotId, Team = shooter.team };
                _shots.Add(projectile, shot);
            }
            return shot;
        }

        internal static void ForgetShot(Projectile projectile)
        {
            _shots.Remove(projectile);
        }

        internal static Shot TrackedShot(Projectile projectile)
        {
            Shot shot;
            return projectile != null && _shots.TryGetValue(projectile, out shot) ? shot : null;
        }

        internal static bool AllowStockFlyby(Shot shot)
        {
            if (shot == null) { return true; }
            if (shot.CustomFlyby) { return false; }
            // An impact may play the game's cue before the final travel segment is reported.
            shot.StockFlyby = true;
            return true;
        }

        internal static void OnShotTravelled(Shot shot, Vector3 from, Vector3 to, bool stopped)
        {
            Vector3 travel = to - from;
            if (travel.sqrMagnitude < 0.0001f) { return; }

            _running = true;
            NearMiss(shot, from, travel, stopped);
            if (BotRadius.Value <= 0f || (BotHold.Value <= 0f && BotDownSeconds.Value <= 0f)) { return; }

            float now = Time.time;
            int last = shot.LastTrace;
            if (last >= 0)
            {
                var trace = Traces[last];
                if (trace.ShotId == shot.Id && now - trace.Started <= MergeSeconds &&
                    (trace.To - from).sqrMagnitude < 0.0001f &&
                    Vector3.Dot((trace.To - trace.From).normalized, travel.normalized) >= 0.998f)
                {
                    trace.To = to;
                    trace.Ended = now;
                    trace.Stopped = stopped;
                    Traces[last] = trace;
                    return;
                }
            }

            Traces[_traceNext] = new Trace
            {
                From = from, To = to, Started = now, Ended = now,
                ShotId = shot.Id, Team = shot.Team, Stopped = stopped
            };
            shot.LastTrace = _traceNext;
            _traceNext = (_traceNext + 1) % TraceCapacity;
            _traceCount = Mathf.Min(_traceCount + 1, TraceCapacity);
        }

        private static bool Exposed(Vector3 shotPoint, Vector3 eye, Vector3 travel, bool stopped)
        {
            // Sample just before a terminal impact so a hit on the back of a wall still tests
            // against the wall from the listener's side.
            if (stopped)
            {
                float inset = Mathf.Min(0.04f, travel.magnitude * 0.5f);
                shotPoint -= travel.normalized * inset;
            }
            return !Physics.Linecast(eye, shotPoint, FireCoverMask, QueryTriggerInteraction.Ignore);
        }

        internal static void OnSpawn(AiActorController bot)
        {
            if (bot != null) { Bots.Remove(bot.GetInstanceID()); }
        }

        private static BotState StateFor(AiActorController bot)
        {
            int key = bot.GetInstanceID();
            BotState state;
            if (!Bots.TryGetValue(key, out state))
            {
                state = new BotState();
                Bots.Add(key, state);
            }
            return state;
        }

        internal static bool BotSuppressed(AiActorController bot)
        {
            BotState state;
            return On && BotDownSeconds.Value > 0f && bot != null && bot.actor != null &&
                   !bot.actor.dead && Bots.TryGetValue(bot.GetInstanceID(), out state) &&
                   Time.time < state.DownUntil;
        }

        /// <summary>
        /// How hard the fire on this bot is pressing it down, 0 to 1, or 0 when it is not
        /// suppressed. Its marksmanship is degraded in proportion (see
        /// <see cref="SuppressionResponse.ShakenSpread"/>): a man keeping his head down behind his
        /// cover is firing blind over it, not aiming.
        /// </summary>
        internal static float Shaken(AiActorController bot)
        {
            BotState state;
            if (!BotSuppressed(bot) || !Bots.TryGetValue(bot.GetInstanceID(), out state)) { return 0f; }
            return Mathf.Clamp01(state.Pressure);
        }

        private static void UpdateBots(float now)
        {
            if (now < _nextBotScan) { return; }
            _nextBotScan = now + ScanInterval;

            float radius = BotRadius.Value;
            float down = BotDownSeconds.Value;
            if (radius <= 0f || down <= 0f || !HasRecentFire(now, LocalMemory) ||
                ActorManager.instance == null || ActorManager.instance.actors == null)
            {
                return;
            }

            var actors = ActorManager.instance.actors;
            for (int i = 0; i < actors.Count; i++)
            {
                var actor = actors[i];
                if (actor == null || actor.dead || !actor.aiControlled) { continue; }

                var bot = actor.controller as AiActorController;
                if (bot == null || BotDirector.Exempt(bot)) { continue; }

                Vector3 eye = Concealment.EyePosition(actor);
                float pressure = FirePressure(eye, eye, actor.team, radius, now, LocalMemory);
                if (pressure < DuckThreshold) { continue; }

                var state = StateFor(bot);
                // Keep the strongest pressure across the suppression window: a weaker round
                // arriving while the bot is still down must not make its aim better.
                state.Pressure = now < state.DownUntil ? Mathf.Max(state.Pressure, pressure) : pressure;
                if (now >= state.DownUntil && Diagnostic.Value && _loggedDown < 20)
                {
                    _loggedDown++;
                    MissionGunnerPlugin.Log.LogInfo(
                        "suppression: actor " + actor.actorIndex + " went to ground under fire");
                }
                float recovery = down * Mathf.Lerp(0.45f, 1f, pressure);
                state.DownUntil = Mathf.Max(state.DownUntil, now + recovery);
            }
        }

        // Check actual intended movement over the next few metres. Keeping the nav path lets the
        // same bot resume from this spot without asking the squad or pathfinder for another order.
        internal static bool HoldsCrossing(AiActorController bot, Vector3 velocity)
        {
            float radius = BotRadius.Value;
            float hold = BotHold.Value;
            float now = Time.time;
            if (radius <= 0f || hold <= 0f || !HasRecentFire(now, LaneMemory)) { return false; }

            Vector3 step = Vector3.ClampMagnitude(velocity * 0.8f, 4f);
            if (step.sqrMagnitude < 0.04f) { return false; }

            Vector3 from = bot.actor.Position() + Vector3.up * 1.1f;
            Vector3 to = from + step;
            var state = StateFor(bot);
            if (now >= state.NextLaneCheck || (to - state.CheckedEnd).sqrMagnitude > 0.36f)
            {
                state.CheckedEnd = to;
                state.NextLaneCheck = now + ScanInterval;
                state.LaneHot = FirePressure(from, to, bot.actor.team, radius, now, LaneMemory) >= CrossingThreshold;
                if (state.LaneHot)
                {
                    if (now - state.LaneLastHot > 2f * ScanInterval)
                    {
                        state.LaneBecameHot = now;
                        if (Diagnostic.Value && _loggedHolds < 20)
                        {
                            _loggedHolds++;
                            MissionGunnerPlugin.Log.LogInfo(
                                "suppression: actor " + bot.actor.actorIndex + " held at a lane under fire");
                        }
                    }
                    state.LaneLastHot = now;
                }
            }

            return state.LaneHot && now - state.LaneBecameHot < hold;
        }

        private static bool HasRecentFire(float now, float memory)
        {
            int newest = (_traceNext + TraceCapacity - 1) % TraceCapacity;
            return _traceCount > 0 && now - Traces[newest].Started <= memory + MergeSeconds;
        }

        private static float FirePressure(Vector3 from, Vector3 to, int team, float radius,
                                          float now, float memory)
        {
            float strongest = 0f;
            float second = 0f;
            int strongestShot = 0;
            Vector3 padding = new Vector3(radius, radius, radius);
            Vector3 min = Vector3.Min(from, to) - padding;
            Vector3 max = Vector3.Max(from, to) + padding;

            for (int i = 1; i <= _traceCount; i++)
            {
                var trace = Traces[(_traceNext - i + TraceCapacity) % TraceCapacity];
                // Records are ordered by start time. Any merged end is at most MergeSeconds later.
                if (now - trace.Started > memory + MergeSeconds) { break; }
                float age = now - trace.Ended;
                if (age >= memory || trace.Team == team || Outside(trace.From, trace.To, min, max))
                {
                    continue;
                }

                Vector3 at, shotPoint;
                float distance = SuppressionGeometry.DistanceToLane(from, to, trace.From, trace.To,
                                                                   out at, out shotPoint);
                if (distance >= radius || Mathf.Abs(at.y - shotPoint.y) > 2.2f) { continue; }

                float freshness = Mathf.Clamp01(2f * (1f - age / memory));
                float weight = SuppressionResponse.Proximity(distance, radius) * freshness;
                if (weight <= second || (trace.ShotId == strongestShot && weight <= strongest)) { continue; }
                // A round that stopped on a surface is heard through the cover that stopped it,
                // so an impact suppresses without a clear line to it: rounds striking the sandbag
                // in front of your face are the classic case. Demanding the line was what made
                // fire into cover do nothing at all, because the bot's own cover is what blocked
                // it. A round still in flight only cracks past an exposed ear, so it keeps the
                // exposure test.
                bool endImpact = trace.Stopped && (shotPoint - trace.To).sqrMagnitude < 0.0025f;
                if (!endImpact && !Exposed(shotPoint, at, trace.To - trace.From, false)) { continue; }

                // Adjacent samples from a single projectile can improve its score, but only a
                // different projectile can corroborate a lane under sustained fire.
                if (weight > strongest)
                {
                    if (trace.ShotId != strongestShot)
                    {
                        second = strongest;
                    }
                    strongest = weight;
                    strongestShot = trace.ShotId;
                }
                else if (trace.ShotId != strongestShot)
                {
                    second = weight;
                }

                if (strongest + RepeatedFireWeight * second >= 1f)
                {
                    return 1f;
                }
            }
            return Mathf.Clamp01(strongest + RepeatedFireWeight * second);
        }

        private static bool Outside(Vector3 a, Vector3 b, Vector3 min, Vector3 max)
        {
            return (a.x < min.x && b.x < min.x) || (a.x > max.x && b.x > max.x) ||
                   (a.y < min.y && b.y < min.y) || (a.y > max.y && b.y > max.y) ||
                   (a.z < min.z && b.z < min.z) || (a.z > max.z && b.z > max.z);
        }
    }
}
