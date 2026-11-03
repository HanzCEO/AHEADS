using System;
using System.Collections;
using System.Collections.Generic;
using BepInEx.Configuration;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Feature 11: suppression.
    ///
    /// Being shot at is information, and Ravenfield throws most of it away. A round that passes a
    /// metre from your head plays a flyby sound and nothing else, and a nearby blast only deafens
    /// you: five seconds of everything quieter, then eight seconds fading back, with nothing on
    /// screen. This feature turns both into something you can see, and gives bots the same
    /// information.
    ///
    ///   * Near misses. Every round in flight is a segment from where it was last frame to where it
    ///     is now. One passing within <see cref="NearMissRadius"/> of the player darkens the edges of
    ///     the screen, more the closer it went, and the dark bleeds away over about a second, so
    ///     sustained fire keeps it up.
    ///   * Concussion. A blast inside <see cref="ConcussionRadius"/> concusses you: the screen
    ///     flashes white, holds the frame it happened on as a blurred, smeared afterimage, and the
    ///     camera is knocked about - less than it used to be, and not at all with the player strapped
    ///     into a vehicle, where the camera is mounted to the hull. Hearing is left to the game's own
    ///     deafened mix, which a blast already triggers; this feature only makes the visual half of
    ///     it something you can feel. A second blast while the first is still burning in deepens it
    ///     instead of restarting it.
    ///   * Reluctance. Bots do not start an advance into ground enemy rounds have been crossing.
    ///     Each round leaves a short ray along the direction it is going, kept for
    ///     <see cref="RayMemory"/> seconds; a bot's path destination within <see cref="BotRadius"/>
    ///     of one is a spot under fire, and the bot holds where it is for up to <see cref="BotHold"/>
    ///     seconds before going anyway - delayed, not stopped. Cover moves, player orders and
    ///     scripted paths are never held, and a bot already in the beaten zone is left alone: the
    ///     point is not to walk into it.
    ///
    /// The vignette, the flash and the burn-in are IMGUI, like the rest of the mod's overlays, so they
    /// need no camera, prefab or shader. The two effects that cannot be faked with a quad - chromatic
    /// aberration and a saturation shift - go through the game's own post-processing stack instead
    /// (see <c>Suppression.PostFx.cs</c>).
    /// </summary>
    internal static partial class Suppression
    {
        internal static ConfigEntry<bool> Enabled;

        /// <summary>Enabled, and the "AHEADS: Suppression" mutator is ticked for this match.</summary>
        internal static bool On
        {
            get { return Enabled.Value && Mutators.Active(Mutators.Feature.Suppression); }
        }

        // The feel settings live on the mutator's settings button; these are their ids and defaults.
        internal const string VignetteId = "vignette";
        internal const string ConcussionId = "concussion";
        internal const string ConcussionSecondsId = "concussionSeconds";
        internal const string ShakeId = "screenshake";

        internal const float DefaultVignette = 0.55f;
        internal const float DefaultConcussion = 0.7f;
        internal const float DefaultConcussionSeconds = 4f;
        internal const float DefaultShake = 0.4f;

        /// <summary>How dark the screen edges go at full suppression, 0 to 1.</summary>
        internal static float VignetteStrength
        {
            get { return Mutators.Range(Mutators.Feature.Suppression, VignetteId, DefaultVignette); }
        }

        /// <summary>How hard a blast right on top of you hits, 0 to 1.</summary>
        internal static float ConcussionStrength
        {
            get { return Mutators.Range(Mutators.Feature.Suppression, ConcussionId, DefaultConcussion); }
        }

        /// <summary>How long the flash and the burnt-in afterimage take to clear, seconds.</summary>
        internal static float ConcussionSeconds
        {
            get { return Mutators.Range(Mutators.Feature.Suppression, ConcussionSecondsId, DefaultConcussionSeconds); }
        }

        /// <summary>
        /// How hard a nearby blast rocks the camera, 0 to 1. The camera is the player's head, and a
        /// shell going off two streets away should not throw it about; this is the one part of the
        /// concussion the player can turn down on its own, because it is the part that reads as a
        /// broken camera rather than as being hit.
        /// </summary>
        internal static float Shake
        {
            get { return Mutators.Range(Mutators.Feature.Suppression, ShakeId, DefaultShake); }
        }

        internal static ConfigEntry<float> NearMissRadius;
        internal static ConfigEntry<float> ConcussionRadius;
        internal static ConfigEntry<float> BotRadius;
        internal static ConfigEntry<float> BotHold;
        internal static ConfigEntry<float> BotDownSeconds;
        internal static ConfigEntry<bool> Diagnostic;

        // One near miss adds this much at point blank, none at the edge of the radius, and the whole
        // lot bleeds away in SuppressionSeconds.
        private const float NearMissStrength = 0.4f;
        private const float SuppressionSeconds = 1.1f;
        private const float FlashSeconds = 0.30f;

        // The game's own blast-blocking layer mask (ActorManager.EXPLOSION_BLOCKING_MASK).
        private const int ExplosionBlockingMask = 1;

        // A blast is as concussive as it is big. Its reach is this multiple of the game's own damage
        // radius, and ConcussionRadius is only a ceiling on that.
        private const float BlastReach = 1.5f;

        // Below this a blast has no shock wave worth feeling: it is a pop, a smoke canister, a flare
        // or a scripted effect.
        private const float MinBlastRange = 2f;
        private const float MinBlastDamage = 20f;

        // Overpressure falls away far faster than linearly.
        private const float FalloffPower = 1.8f;

        // Below this a blast is not worth a flash at all.
        private const float MinConcussion = 0.15f;

        // Bullet rays: how many are kept, how long one counts as live fire, how often one projectile
        // leaves one, and how far ahead of the round a ray reaches.
        private const int TraceCount = 1024;
        private const float RayMemory = 2.5f;
        private const float RayInterval = 0.2f;
        private const float RayReach = 30f;

        /// <summary>A round's path over the last moment, as a line in the world.</summary>
        private struct Trace
        {
            internal Vector3 A;
            internal Vector3 B;
            internal float Time;
            internal int Team;
        }

        private static readonly Trace[] Traces = new Trace[TraceCount];
        private static int _traceNext;
        private static int _traceCount;
        private static readonly Dictionary<int, float> LastTrace = new Dictionary<int, float>();
        private static float _nextPrune;

        private static float _suppression;
        private static float _concussion;
        private static float _flash;

        private static float _concussionPeak;
        private static float _concussionStarted;
        private static float _concussionSeconds = 1f;

        private static Texture2D _vignette;

        // The flashbang burn-in: the frame at the blast, kept as a small still and drawn back over
        // the world many times over, offset and scaled, while the concussion clears.
        private const int ImprintWidth = 480;
        private const float ImprintSmear = 240f;
        private const float ImprintZoom = 0.22f;
        private const int ImprintGhosts = 24;
        private const float ImprintTurn = 0.9f;

        // The copies accumulate: what the world is seen through is exp(-ImprintCoverage), so this is
        // a sum across copies, not the alpha of any one of them. 1.2 leaves about 30% of the world
        // showing at full strength, which is what makes it read as a still laid over a live world
        // rather than as a picture.
        private const float ImprintCoverage = 1.2f;

        private static Texture2D _imprint;
        private static float _imprintStrength;
        private static float _imprintStarted;
        private static float _imprintSeconds = 1f;
        private static float _imprintPeak;
        private static bool _capturing;
        private static int _suppressFrame = -1;

        private static int _loggedHolds;

        internal static void Reset()
        {
            Array.Clear(Traces, 0, Traces.Length);
            _traceNext = 0;
            _traceCount = 0;
            LastTrace.Clear();
            Bots.Clear();
            BotFire.Clear();
            _nextBotScan = 0f;
            _loggedDown = 0;
            _nextPrune = 0f;

            _suppression = 0f;
            _concussion = 0f;
            _flash = 0f;
            _concussionPeak = 0f;

            _loggedHolds = 0;

            _imprintStrength = 0f;
            _imprintPeak = 0f;
            _imprintStarted = 0f;
            _capturing = false;
            _suppressFrame = -1;
            if (_imprint != null)
            {
                UnityEngine.Object.Destroy(_imprint);
                _imprint = null;
            }

            ReleasePostFx();
        }

        /// <summary>Every frame, from <see cref="HudRunner.Update"/>: decays the effects.</summary>
        internal static void Tick()
        {
            float now = Time.time;
            float dt = Time.deltaTime;

            if (!On)
            {
                _suppression = 0f;
                _concussion = 0f;
                _flash = 0f;
                BotFire.Clear();
                ReleasePostFx();
                return;
            }

            _suppression = Mathf.Max(0f, _suppression - dt / SuppressionSeconds);
            _flash = Mathf.Max(0f, _flash - dt / FlashSeconds);

            UpdateConcussion(now);
            UpdatePostFx();
            UpdateBots(now, dt);

            // The still has faded out: release it, so the next blast takes a fresh one.
            if (_imprint != null && now >= _imprintStarted + _imprintSeconds)
            {
                UnityEngine.Object.Destroy(_imprint);
                _imprint = null;
                _imprintStrength = 0f;
            }

            if (now >= _nextPrune)
            {
                _nextPrune = now + 5f;
                Prune(now);
            }
        }

        private static void UpdateConcussion(float now)
        {
            if (now < _concussionStarted + _concussionSeconds)
            {
                float left = _concussionStarted + _concussionSeconds - now;
                _concussion = _concussionPeak * (left / _concussionSeconds);
            }
            else
            {
                _concussion = 0f;
            }
        }

        /// <summary>Drops the rays and per-bot state of rounds and bots that are long gone.</summary>
        private static void Prune(float now)
        {
            var stale = new List<int>();
            foreach (var pair in LastTrace)
            {
                if (now - pair.Value > 5f)
                {
                    stale.Add(pair.Key);
                }
            }

            for (int i = 0; i < stale.Count; i++)
            {
                LastTrace.Remove(stale[i]);
            }
        }

        // ------------------------------------------------------------------ player

        /// <summary>
        /// Called from the <c>Projectile.Update</c> postfix with the round's position before and
        /// after this frame's travel: one frame of a round's flight is a short segment, and a round
        /// that passes close to that segment passed close to the player.
        /// </summary>
        internal static void OnProjectileMoved(Projectile projectile, Vector3 from, Vector3 to)
        {
            if (!On || projectile == null)
            {
                return;
            }

            // A round that hit something this frame has already gone back to the pool.
            if (!projectile.isActiveAndEnabled)
            {
                return;
            }

            // A projectile nobody fired (a scripted one) is not incoming fire.
            var credit = projectile.killCredit;
            if (credit == null)
            {
                return;
            }

            int team = credit.team;

            if (team >= 0)
            {
                var player = LocalPlayer.actor;
                if (player != null && !player.dead && team != player.team)
                {
                    NearMiss(player, from, to);
                }

                Record(projectile, to, team);
            }
        }

        private static void NearMiss(Actor player, Vector3 from, Vector3 to)
        {
            float radius = NearMissRadius.Value;
            if (radius <= 0f || (to - from).sqrMagnitude < 0.0001f)
            {
                return;
            }

            Vector3 body = player.CenterPosition();
            Vector3 closest = SMath.LineSegmentVsPointClosest(from, to, body);
            float distance = Vector3.Distance(closest, body);

            if (distance > radius)
            {
                return;
            }

            float closeness = 1f - distance / radius;
            _suppression = Mathf.Clamp01(_suppression + NearMissStrength * closeness);
        }

        /// <summary>
        /// Called from the <c>ActorManager.Explode</c> prefix, before the blast's damage. The blast
        /// deafens through the game's own mix (see <c>FpsActorController.Deafen</c>, which the damage
        /// triggers); this only adds the visual half, and has to start before the damage so the frame
        /// it burns in is the one the blast landed on.
        /// </summary>
        internal static void OnExplosion(ExplosionInfo info)
        {
            if (!On)
            {
                return;
            }

            var player = LocalPlayer.actor;
            if (player == null || player.dead)
            {
                return;
            }

            float strength = BlastStrength(player, info);
            if (strength <= 0f)
            {
                return;
            }

            StartConcussion(strength);
        }

        /// <summary>
        /// How hard a blast hits the player, 0 when it does not hit at all.
        ///
        /// The reach comes from the explosion's own size, not from a flat radius. Every blast used to
        /// be judged against the same <see cref="ConcussionRadius"/>, so a smoke canister and an
        /// artillery shell concussed you from the same distance, and a grenade twenty metres away
        /// still flashed the screen. A blast is now as concussive as it is big: the game's own damage
        /// radius decides the reach, and the configured radius is only a ceiling on it.
        /// </summary>
        private static float BlastStrength(Actor player, ExplosionInfo info)
        {
            var configuration = info.configuration;
            if (configuration == null)
            {
                return 0f;
            }

            // The game's own measure of a blast's size - the radius inside which it damages anyone.
            float blast = Mathf.Max(configuration.damageRange, configuration.balanceRange);

            // A smoke canister, a flare, a fuel drum or a scripted effect has neither the radius nor
            // the damage to have a shock wave. Those are not blasts and do not flash the screen.
            if (blast < MinBlastRange ||
                Mathf.Max(configuration.damage, configuration.balanceDamage) < MinBlastDamage)
            {
                return 0f;
            }

            float ceiling = ConcussionRadius.Value;
            if (ceiling <= 0f)
            {
                return 0f;
            }

            float radius = Mathf.Min(blast * BlastReach, ceiling);
            Vector3 body = player.CenterPosition();
            float distance = Vector3.Distance(body, info.point);
            if (distance >= radius)
            {
                return 0f;
            }

            // The game's own cover rule, from ActorManager.Explode: a blast that is blocked both to
            // your feet and to your head is on the other side of a wall, and the game gives that no
            // health damage at all. It must not flash the screen either - this was the biggest
            // source of concussions that were not one, because it used to take only a third of it.
            var camera = PlayerView.Current();
            Vector3 feet = player.Position() + Vector3.up * 0.05f;
            Vector3 head = camera != null
                ? camera.transform.position
                : body + Vector3.up * 0.5f;

            if (Physics.Linecast(info.point, feet, ExplosionBlockingMask) &&
                Physics.Linecast(info.point, head, ExplosionBlockingMask))
            {
                return 0f;
            }

            // Overpressure falls away far faster than linearly. A linear ramp made a blast at the far
            // edge of its reach feel like one at your feet.
            float closeness = 1f - distance / radius;
            float strength = ConcussionStrength * Mathf.Pow(closeness, FalloffPower);

            return strength < MinConcussion ? 0f : strength;
        }

        private static void StartConcussion(float strength)
        {
            float now = Time.time;
            float seconds = Mathf.Max(0.5f, ConcussionSeconds);

            // Still burning in: only a deeper blast is worth starting it over for. A burning vehicle
            // pops every few frames, and each pop used to restart the whole flash, so a wreck kept
            // the screen washed out for as long as it burned.
            if (now < _concussionStarted + _concussionSeconds && strength <= _concussionPeak)
            {
                return;
            }

            // Take the deeper of the two and start the clock over, rather than letting a second,
            // weaker blast cut the first one short.
            _concussionPeak = Mathf.Max(_concussion, strength);
            _concussionStarted = now;
            _concussionSeconds = seconds;

            _flash = Mathf.Max(_flash, 0.15f + 0.85f * strength);

            UpdateConcussion(now);

            // The burn-in: the frame at the blast, kept and drawn back over the world. A second
            // blast while one is already showing deepens the one that is there rather than taking a
            // fresh still, because a still taken now would have the burn-in painted into it.
            bool showing = _imprint != null;
            _imprintStrength = showing || _capturing ? Mathf.Max(_imprintStrength, strength) : strength;
            _imprintPeak = _imprintStrength;
            _imprintSeconds = seconds;

            if (showing)
            {
                _imprintStarted = now;
            }
            else if (!_capturing && HudRunner.RunCoroutine(CaptureImprint()))
            {
                _capturing = true;

                // The still must not have this frame's flash painted into it, so the overlay sits
                // out the one frame that is captured.
                _suppressFrame = Time.frameCount;
            }

            ShakeCamera(strength);

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "suppression: concussed at " + strength.ToString("0.00") + " for " +
                    seconds.ToString("0.0") + "s");
            }
        }

        /// <summary>
        /// Knocks the camera about, unless the player is strapped into a vehicle.
        ///
        /// A vehicle camera is mounted to the hull, not carried in the player's head: shaking it
        /// there does not read as being hit, it reads as the game coming apart, and a vehicle's own
        /// gun puts an explosion into the ground every time it fires, so the player in a tank seat
        /// was being shaken by their own minigun. Inside armour the blast is felt through the hull,
        /// which is the flash and the afterimage, not the camera.
        /// </summary>
        private static void ShakeCamera(float strength)
        {
            float amount = Shake;
            if (amount <= 0.001f)
            {
                return;
            }

            var player = LocalPlayer.actor;
            if (player == null || player.IsSeated())
            {
                return;
            }

            var fps = LocalPlayer.controller;
            if (fps == null || fps.fpParent == null)
            {
                return;
            }

            try
            {
                // Half of what this used to be at every distance - the old 2 + 12 * strength was
                // already a hard shove at the edge of a blast's reach - and now a setting, because
                // "how much the camera moves" is a taste, not a simulation.
                float magnitude = (1f + 6f * strength) * amount;
                int iterations = 1 + Mathf.CeilToInt(1.6f * strength * amount);
                fps.fpParent.ApplyScreenshake(magnitude, iterations);
            }
            catch (Exception)
            {
            }
        }

        // ------------------------------------------------------------------ the burn-in

        /// <summary>
        /// Takes the frame the blast landed on, shrinks it to a small still and blurs it, for
        /// <see cref="Draw"/> to lay back over the world. It has to wait for the end of the frame:
        /// the screenshot is of a finished frame, and the game's own HUD is part of it.
        /// </summary>
        internal static IEnumerator CaptureImprint()
        {
            yield return new WaitForEndOfFrame();

            Texture2D shot = null;
            try
            {
                shot = ScreenCapture.CaptureScreenshotAsTexture();
            }
            catch (Exception e)
            {
                MissionGunnerPlugin.Log.LogWarning("suppression: could not capture the frame: " + e.Message);
            }

            if (shot != null)
            {
                if (_imprint != null)
                {
                    UnityEngine.Object.Destroy(_imprint);
                }

                _imprint = Shrink(shot, ImprintWidth);
                UnityEngine.Object.Destroy(shot);
            }

            _imprintStarted = Time.time;
            _capturing = false;

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    _imprint != null ? "suppression: burned in the frame at the blast"
                                     : "suppression: no burn-in (the frame could not be captured)");
            }
        }

        /// <summary>
        /// The frame at <paramref name="width"/> pixels wide, box-averaged down from the screen and
        /// then blurred, so it reads as a smear rather than as a photograph of the screen. Drawing it
        /// back stretched is the rest of the blur.
        /// </summary>
        private static Texture2D Shrink(Texture2D source, int width)
        {
            int sourceWidth = source.width;
            int sourceHeight = source.height;
            if (sourceWidth <= 0 || sourceHeight <= 0)
            {
                return null;
            }

            int height = Mathf.Max(1, Mathf.RoundToInt(width * (float)sourceHeight / sourceWidth));

            Color32[] from = source.GetPixels32();
            var to = new Color32[width * height];

            for (int y = 0; y < height; y++)
            {
                int y0 = y * sourceHeight / height;
                int y1 = Mathf.Max(y0 + 1, (y + 1) * sourceHeight / height);

                for (int x = 0; x < width; x++)
                {
                    int x0 = x * sourceWidth / width;
                    int x1 = Mathf.Max(x0 + 1, (x + 1) * sourceWidth / width);

                    int r = 0, g = 0, b = 0, count = 0;
                    for (int sy = y0; sy < y1; sy++)
                    {
                        int row = sy * sourceWidth;
                        for (int sx = x0; sx < x1; sx++)
                        {
                            Color32 pixel = from[row + sx];
                            r += pixel.r;
                            g += pixel.g;
                            b += pixel.b;
                            count++;
                        }
                    }

                    to[y * width + x] = new Color32((byte)(r / count), (byte)(g / count),
                                                    (byte)(b / count), 255);
                }
            }

            Blur(to, width, height, 2, 1);

            var texture = new Texture2D(width, height, TextureFormat.RGBA32, false);
            texture.SetPixels32(to);
            texture.Apply();
            texture.wrapMode = TextureWrapMode.Clamp;
            texture.filterMode = FilterMode.Bilinear;
            texture.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return texture;
        }

        /// <summary>A separable box blur, repeated, which is all a still this small needs.</summary>
        private static void Blur(Color32[] pixels, int width, int height, int radius, int passes)
        {
            var scratch = new Color32[pixels.Length];

            for (int pass = 0; pass < passes; pass++)
            {
                for (int y = 0; y < height; y++)
                {
                    int row = y * width;
                    for (int x = 0; x < width; x++)
                    {
                        int r = 0, g = 0, b = 0, count = 0;
                        int x0 = Mathf.Max(0, x - radius);
                        int x1 = Mathf.Min(width - 1, x + radius);
                        for (int sx = x0; sx <= x1; sx++)
                        {
                            Color32 pixel = pixels[row + sx];
                            r += pixel.r;
                            g += pixel.g;
                            b += pixel.b;
                            count++;
                        }

                        scratch[row + x] = new Color32((byte)(r / count), (byte)(g / count),
                                                       (byte)(b / count), 255);
                    }
                }

                for (int x = 0; x < width; x++)
                {
                    for (int y = 0; y < height; y++)
                    {
                        int r = 0, g = 0, b = 0, count = 0;
                        int y0 = Mathf.Max(0, y - radius);
                        int y1 = Mathf.Min(height - 1, y + radius);
                        for (int sy = y0; sy <= y1; sy++)
                        {
                            Color32 pixel = scratch[sy * width + x];
                            r += pixel.r;
                            g += pixel.g;
                            b += pixel.b;
                            count++;
                        }

                        pixels[y * width + x] = new Color32((byte)(r / count), (byte)(g / count),
                                                            (byte)(b / count), 255);
                    }
                }
            }
        }

        // ------------------------------------------------------------------ bots

        /// <summary>What one bot last thought about the spot it was told to go to.</summary>
        private sealed class BotState
        {
            internal Vector3 Destination;
            internal bool Tested;
            internal bool Suppressed;
            internal float TestedAt;
            internal float Since;
        }

        private static readonly Dictionary<int, BotState> Bots = new Dictionary<int, BotState>();

        /// <summary>
        /// How suppressed each bot is, 0 to 1. A bot with rounds cracking past it goes to ground:
        /// it stops where it is, gets low, and stays there until the fire lifts. This is the half of
        /// suppression that happens to a bot already on the move - <see cref="HoldsAdvance"/> only
        /// ever stopped a bot that had not started walking yet.
        /// </summary>
        private static readonly Dictionary<int, float> BotFire = new Dictionary<int, float>();

        private const float BotScanInterval = 0.15f;
        private const float BotFireSeconds = 1.6f;
        private const float BotDownThreshold = 0.3f;
        private static float _nextBotScan;

        /// <summary>
        /// Whether rounds are still cracking past this bot. A policy for <see cref="BotDirector"/>,
        /// which decides what to do with the answer.
        /// </summary>
        internal static bool BotSuppressed(AiActorController bot)
        {
            if (!On || bot == null || bot.actor == null)
            {
                return false;
            }

            float level;
            return BotFire.TryGetValue(Key(bot.actor.actorIndex, bot), out level) &&
                   level >= BotDownThreshold;
        }

        private static int Key(int actorIndex, AiActorController bot)
        {
            return actorIndex >= 0 ? actorIndex : bot.GetInstanceID();
        }

        /// <summary>
        /// Decays every bot's suppression and, a few times a second, looks for bots that enemy rounds
        /// are currently passing. A bot that has just gone to ground has its advance cancelled once,
        /// so it stops where it is instead of walking on into the fire.
        /// </summary>
        private static void UpdateBots(float now, float dt)
        {
            float decay = dt / Mathf.Max(0.1f, BotDownSeconds.Value);

            if (BotFire.Count > 0)
            {
                var keys = new List<int>(BotFire.Keys);
                for (int i = 0; i < keys.Count; i++)
                {
                    int key = keys[i];
                    float level = BotFire[key] - decay;
                    if (level <= 0f)
                    {
                        BotFire.Remove(key);
                    }
                    else
                    {
                        BotFire[key] = level;
                    }
                }
            }

            if (now < _nextBotScan)
            {
                return;
            }

            _nextBotScan = now + BotScanInterval;

            float radius = BotRadius.Value;
            if (radius <= 0f || ActorManager.instance == null || ActorManager.instance.actors == null)
            {
                return;
            }

            var actors = ActorManager.instance.actors;
            for (int i = 0; i < actors.Count; i++)
            {
                var actor = actors[i];
                if (actor == null || actor.dead || !actor.aiControlled)
                {
                    continue;
                }

                if (actor.IsSeated() || actor.IsSwimming() || actor.IsOnLadder() ||
                    actor.parachuteDeployed || actor.fallenOver)
                {
                    continue;
                }

                if (!InBeatenZone(actor.CenterPosition(), actor.team, radius))
                {
                    continue;
                }

                var bot = actor.controller as AiActorController;
                if (bot == null)
                {
                    continue;
                }

                int key = Key(actor.actorIndex, bot);
                float before;
                BotFire.TryGetValue(key, out before);
                BotFire[key] = 1f;

                // Going to ground is the moment the advance stops. Only on the crossing, or a bot
                // under sustained fire would cancel its path four times a second.
                if (before < BotDownThreshold)
                {
                    GoToGround(bot);
                }
            }
        }

        /// <summary>
        /// Stops a bot that has walked into fire: the path is cancelled where it stands. Everything
        /// one-shot - cover moves, player orders, scripted paths, vehicle entry, repairs - is left
        /// alone, because cancelling those would strand the squad.
        /// </summary>
        private static void GoToGround(AiActorController bot)
        {
            if (bot.actor == null || !bot.HasPath() || bot.IsMovingToCover() ||
                bot.isCompletingPlayerMoveOrder || bot.IsFollowingScriptedPath() ||
                bot.IsEnteringVehicle() || bot.IsRepairing())
            {
                return;
            }

            var squad = bot.GetSquad();
            if (squad != null && squad.pickingUpPassengers)
            {
                return;
            }

            bot.CancelPath(false);

            if (Diagnostic.Value && _loggedDown < 20)
            {
                _loggedDown++;
                MissionGunnerPlugin.Log.LogInfo(
                    "suppression: actor " + ActorKey(bot) + " went to ground under fire");
            }
        }

        private static int _loggedDown;

        private static BotState GetBot(int key)
        {
            BotState state;
            if (!Bots.TryGetValue(key, out state))
            {
                state = new BotState();
                Bots[key] = state;
            }

            return state;
        }

        /// <summary>
        /// Called from the <c>Goto</c> prefix before a bot starts a new path. True holds the request
        /// back: the destination is ground enemy rounds have been crossing, and the bot would rather
        /// not walk into it yet.
        /// </summary>
        internal static bool HoldsAdvance(AiActorController bot, Vector3 destination,
                                          bool isMovementOverride)
        {
            if (!On || isMovementOverride || bot == null || bot.actor == null)
            {
                return false;
            }

            float radius = BotRadius.Value;
            float hold = BotHold.Value;
            if (radius <= 0f || hold <= 0f)
            {
                return false;
            }

            var actor = bot.actor;
            if (actor.dead || actor.IsSeated() || actor.fallenOver || actor.IsSwimming() ||
                actor.IsOnLadder() || actor.parachuteDeployed)
            {
                return false;
            }

            // Cover, player orders and scripted moves are one-shot and must never be swallowed.
            if (bot.IsMovingToCover() || bot.isCompletingPlayerMoveOrder ||
                bot.IsFollowingScriptedPath())
            {
                return false;
            }

            // So are passenger pickups and repair trips: the squad asks for those once, and a hold
            // would leave it standing where it is.
            var squad = bot.GetSquad();
            if (squad != null)
            {
                if (squad.pickingUpPassengers)
                {
                    return false;
                }

                if (squad.order != null && squad.order.type == Order.OrderType.Repair &&
                    bot.targetRepairVehicle != null && !bot.IsRepairing())
                {
                    return false;
                }
            }

            int key = actor.actorIndex >= 0 ? actor.actorIndex : bot.GetInstanceID();
            var state = GetBot(key);
            float now = Time.time;

            // The AI asks for the same destination several times a frame, and every bot asks every
            // frame, so the answer is kept for a moment instead of walking the rays each time.
            if (!state.Tested || now - state.TestedAt > 0.25f ||
                (destination - state.Destination).sqrMagnitude > 0.25f)
            {
                state.Destination = destination;
                state.Suppressed = InBeatenZone(destination, actor.team, radius);
                state.Tested = true;
                state.TestedAt = now;
            }

            if (!state.Suppressed)
            {
                state.Since = 0f;
                return false;
            }

            if (state.Since <= 0f)
            {
                state.Since = now;
            }

            if (now - state.Since >= hold)
            {
                // Reluctant, not stubborn: the fire did not lift, so the order stands.
                return false;
            }

            if (Diagnostic.Value && _loggedHolds < 20)
            {
                _loggedHolds++;
                MissionGunnerPlugin.Log.LogInfo(
                    "suppression: actor " + key + " is holding off an advance into fire at " +
                    Format(destination));
            }

            return true;
        }

        /// <summary>A bot that has just respawned must not inherit the last holder's timer.</summary>
        internal static void OnSpawn(AiActorController bot)
        {
            if (bot == null || bot.actor == null)
            {
                return;
            }

            Bots.Remove(bot.actor.actorIndex);
        }

        private static bool InBeatenZone(Vector3 point, int team, float radius)
        {
            float now = Time.time;
            float squared = radius * radius;

            // Newest first: entries are written in time order, so the first stale one ends the walk.
            for (int i = 1; i <= _traceCount; i++)
            {
                int index = (_traceNext - i + TraceCount) % TraceCount;
                var trace = Traces[index];

                if (now - trace.Time > RayMemory)
                {
                    return false;
                }

                if (trace.Team < 0 || trace.Team == team)
                {
                    continue;
                }

                Vector3 closest = SMath.LineSegmentVsPointClosest(trace.A, trace.B, point);
                if ((closest - point).sqrMagnitude <= squared)
                {
                    return true;
                }
            }

            return false;
        }

        private static void Record(Projectile projectile, Vector3 position, int team)
        {
            if (team < 0)
            {
                return;
            }

            int id = projectile.GetInstanceID();
            float now = Time.time;

            float last;
            if (LastTrace.TryGetValue(id, out last) && now - last < RayInterval)
            {
                return;
            }

            LastTrace[id] = now;

            Vector3 velocity = projectile.velocity;
            float speed = velocity.magnitude;
            if (speed < 1f)
            {
                return;
            }

            // Where this round is going over the next moment, so a spot the fire is sweeping is
            // flagged as the rounds come, not after they have passed it.
            Vector3 reach = velocity / speed * Mathf.Min(speed * 0.25f, RayReach);

            Traces[_traceNext] = new Trace
            {
                A = position,
                B = position + reach,
                Time = now,
                Team = team
            };

            _traceNext = (_traceNext + 1) % TraceCount;
            if (_traceCount < TraceCount)
            {
                _traceCount++;
            }
        }

        // ------------------------------------------------------------------ the overlays

        /// <summary>Draws the burn-in, the vignette and the flash. Called from <see cref="HudRunner"/>'s OnGUI.</summary>
        internal static void Draw()
        {
            // The frame that was captured for the burn-in must not have the overlay in it.
            if (!On || Time.frameCount == _suppressFrame)
            {
                return;
            }

            float imprint = ImprintAlpha();
            float dark = Darkness();
            float flash = _flash * 0.55f;
            if (imprint <= 0.002f && dark <= 0.002f && flash <= 0.002f)
            {
                return;
            }

            // GameManager.instance is null in the main menu, and gameModeParameters is null until a
            // level starts; IsSpectating dereferences it, so guard both. The game's own HUD is
            // hidden while paused and on the deploy screen, and the overlay goes with it.
            if (GameManager.instance == null || GameManager.GameParameters() == null ||
                GameManager.IsSpectating() || IngameUI.instance == null || !IngameUI.IsVisible())
            {
                return;
            }

            var screen = new Rect(0f, 0f, Screen.width, Screen.height);
            var previous = GUI.color;

            if (imprint > 0.002f && _imprint != null)
            {
                DrawImprint(screen, imprint);
            }

            if (dark > 0.002f)
            {
                GUI.color = new Color(1f, 1f, 1f, dark);
                GUI.DrawTexture(screen, VignetteTexture());
            }

            if (flash > 0.002f)
            {
                GUI.color = new Color(1f, 0.96f, 0.9f, flash);
                GUI.DrawTexture(screen, Texture2D.whiteTexture);
            }

            GUI.color = previous;
        }

        private static float ImprintAlpha()
        {
            if (_imprint == null || _imprintPeak <= 0.002f || _imprintSeconds <= 0f)
            {
                return 0f;
            }

            float left = 1f - (Time.time - _imprintStarted) / _imprintSeconds;
            if (left <= 0f)
            {
                return 0f;
            }

            // Squared, so the still is at its strongest in the first moment and then clears quickly
            // enough that the world is readable again while the concussion is still going.
            return ImprintCoverage * _imprintPeak * left * left;
        }

        /// <summary>
        /// Lays the still back over the world as accumulated motion blur. The still is drawn
        /// <see cref="ImprintGhosts"/> times, each copy offset a little further along one slowly
        /// turning line and scaled a little further out from the centre, with a gaussian-ish weight.
        /// At this many copies the offsets overlap almost completely, so they accumulate into a
        /// continuous smear rather than reading as separate ghosts: the frame lags behind the world
        /// that keeps moving underneath it, and pulls outward as you come round.
        /// </summary>
        private static void DrawImprint(Rect screen, float alpha)
        {
            float now = Time.time;
            float left = Mathf.Clamp01(1f - (now - _imprintStarted) / _imprintSeconds);
            float scale = Mathf.Max(1f, Screen.height / 1080f);

            // The smear is at its longest right after the blast and pulls in as the world comes back.
            float spread = left * left;
            float smear = ImprintSmear * scale * spread;
            float zoom = ImprintZoom * spread;

            float angle = now * ImprintTurn;
            var direction = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));

            // Every copy is scaled up by at least this much, so that even the furthest-offset one
            // still reaches past every edge of the screen. The furthest any copy moves is half the
            // smear, along whichever axis is the shorter one.
            float baseScale = 1f + smear / Mathf.Min(screen.width, screen.height);

            float total = 0f;
            for (int i = 0; i < ImprintGhosts; i++)
            {
                total += GhostWeight(i);
            }

            for (int i = 0; i < ImprintGhosts; i++)
            {
                float t = T(i);
                var offset = direction * (t * smear);
                float grow = baseScale * (1f + Mathf.Abs(t) * 2f * zoom);

                // Scaled about the centre rather than grown in place, so the still is magnified
                // evenly instead of stretched along one axis.
                float width = screen.width * grow;
                float height = screen.height * grow;

                GUI.color = new Color(1f, 1f, 1f, alpha * GhostWeight(i) / total);
                GUI.DrawTexture(
                    new Rect(screen.center.x - width * 0.5f + offset.x,
                             screen.center.y - height * 0.5f + offset.y,
                             width, height),
                    _imprint);
            }
        }

        /// <summary>Where a copy sits along the smear, -0.5 (one end) to 0.5 (the other).</summary>
        private static float T(int i)
        {
            return ImprintGhosts == 1 ? 0f : (float)i / (ImprintGhosts - 1) - 0.5f;
        }

        /// <summary>A bell across the smear: heavy in the middle, fading to nothing at its ends.</summary>
        private static float GhostWeight(int i)
        {
            float t = T(i) * 2f;
            return Mathf.Exp(-t * t * 2.2f);
        }

        private static float Darkness()
        {
            float strength = VignetteStrength;
            return Mathf.Clamp01(_suppression * strength + _concussion * (0.35f + 0.65f * strength));
        }

        /// <summary>
        /// A screen-shaped vignette: clear in the middle, near-black red at the edges, made once and
        /// stretched to the window, so it follows the screen's aspect rather than a circle.
        /// </summary>
        private static Texture2D VignetteTexture()
        {
            if (_vignette != null)
            {
                return _vignette;
            }

            const int size = 256;
            const float inner = 0.55f;
            const float outer = 1.15f;

            var pixels = new Color32[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float u = (x + 0.5f) / size * 2f - 1f;
                    float v = (y + 0.5f) / size * 2f - 1f;
                    float distance = (float)Math.Sqrt(u * u + v * v);
                    float alpha = Mathf.Clamp01((distance - inner) / (outer - inner));
                    alpha = alpha * alpha * (3f - 2f * alpha);
                    pixels[y * size + x] = new Color32(14, 5, 3, (byte)Mathf.RoundToInt(alpha * 255f));
                }
            }

            _vignette = new Texture2D(size, size, TextureFormat.RGBA32, false);
            _vignette.SetPixels32(pixels);
            _vignette.Apply();
            _vignette.wrapMode = TextureWrapMode.Clamp;
            _vignette.filterMode = FilterMode.Bilinear;
            _vignette.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return _vignette;
        }

        private static int ActorKey(AiActorController bot)
        {
            return bot.actor != null ? bot.actor.actorIndex : -1;
        }

        private static string Format(Vector3 position)
        {
            return position.x.ToString("0") + "," + position.y.ToString("0") + "," +
                   position.z.ToString("0");
        }
    }
}
