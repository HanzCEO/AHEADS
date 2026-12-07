using System;
using System.Collections;
using BepInEx.Configuration;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Player suppression and concussion. The HUD draws the vignette, flash and afterimage.
    /// Chromatic aberration and colour grading use the game's post-processing stack.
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

        internal const float DefaultVignette = 0.76f;
        internal const float DefaultConcussion = 0.7f;
        internal const float DefaultConcussionSeconds = 4f;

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

        internal static Mutators.Setting<float> NearMissRadius;
        internal static Mutators.Setting<float> ConcussionRadius;
        internal static Mutators.Setting<float> BotRadius;
        internal static Mutators.Setting<float> BotHold;
        internal static Mutators.Setting<float> BotDownSeconds;
        internal static Mutators.Setting<bool> Diagnostic;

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

        private static SuppressionResponse _incomingFire;
        private static Vector3 _startleDirection;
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
        private static int _imprintGeneration;
        private static bool _running;

        internal static void Reset()
        {
            _running = false;
            ResetFire();
            ClearPlayerEffects();
        }

        internal static void OnPlayerSpawn(Actor actor)
        {
            if (actor == LocalPlayer.actor) { ClearPlayerEffects(); }
        }

        private static void ClearPlayerEffects()
        {
            _incomingFire = default(SuppressionResponse);
            _startleDirection = Vector3.zero;
            _concussion = 0f;
            _flash = 0f;
            _concussionPeak = 0f;
            _concussionStarted = float.NegativeInfinity;
            _imprintStrength = 0f;
            _imprintPeak = 0f;
            _imprintStarted = 0f;
            _capturing = false;
            _imprintGeneration++;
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
                if (_running) { Reset(); }
                return;
            }

            _running = true;
            UpdateBots(now);

            var player = LocalPlayer.actor;
            if (player == null || player.dead)
            {
                if (_incomingFire.Startle > 0f || _incomingFire.Pressure > 0f ||
                    _concussion > 0f || _imprint != null || _capturing)
                {
                    ClearPlayerEffects();
                }
                return;
            }

            _incomingFire.Advance(now, dt);
            _flash = Mathf.Max(0f, _flash - dt / FlashSeconds);

            UpdateConcussion(now);

            // The still has faded out: release it, so the next blast takes a fresh one.
            if (_imprint != null && now >= _imprintStarted + _imprintSeconds)
            {
                UnityEngine.Object.Destroy(_imprint);
                _imprint = null;
                _imprintStrength = 0f;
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

        // ------------------------------------------------------------------ player

        private static void NearMiss(Shot shot, Vector3 from, Vector3 travel, bool stopped)
        {
            var player = LocalPlayer.actor;
            float radius = NearMissRadius.Value;
            if (shot.StartledPlayer || radius <= 0f || player == null || player.dead ||
                player.team == shot.Team || player.IsSeated())
            {
                return;
            }

            Vector3 eye = Concealment.EyePosition(player);
            float along = Vector3.Dot(eye - from, travel) / travel.sqrMagnitude;
            // Wait until the round reaches closest approach, or reaches a surface and stops.
            if (along < 0f || (!stopped && along > 1f))
            {
                return;
            }

            Vector3 closest = from + travel * Mathf.Clamp01(along);
            float distanceSquared = (closest - eye).sqrMagnitude;
            if (distanceSquared >= radius * radius || !Exposed(closest, eye, travel, stopped && along >= 0.99f))
            {
                return;
            }

            shot.StartledPlayer = true;
            float strength = SuppressionResponse.Proximity(Mathf.Sqrt(distanceSquared), radius);
            if (_incomingFire.RegisterMiss(strength, Time.time))
            {
                _startleDirection = (closest - eye).normalized;
            }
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

            _running = true;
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
            else if (!_capturing && HudLayers.ShowsGameplayHud(HudLayers.Foreground) &&
                     HudRunner.RunCoroutine(CaptureImprint(_imprintGeneration)))
            {
                _capturing = true;

                // The still must not have this frame's flash painted into it, so the overlay sits
                // out the one frame that is captured.
                _suppressFrame = Time.frameCount;
            }

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "suppression: concussed at " + strength.ToString("0.00") + " for " +
                    seconds.ToString("0.0") + "s");
            }
        }

        // ------------------------------------------------------------------ the burn-in

        /// <summary>
        /// Takes the frame the blast landed on, shrinks it to a small still and blurs it, for
        /// <see cref="Draw"/> to lay back over the world. It has to wait for the end of the frame:
        /// the screenshot is of a finished frame, and the game's own HUD is part of it.
        /// </summary>
        internal static IEnumerator CaptureImprint(int generation)
        {
            yield return new WaitForEndOfFrame();

            if (generation != _imprintGeneration) { yield break; }
            if (!On || !HudLayers.ShowsGameplayHud(HudLayers.Foreground))
            {
                _capturing = false;
                yield break;
            }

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

        // ------------------------------------------------------------------ the overlays

        /// <summary>Draws the burn-in, the vignette and the flash. Called from <see cref="HudRunner"/>'s OnGUI.</summary>
        internal static void Draw()
        {
            // The frame that was captured for the burn-in must not have the overlay in it.
            if (!On || Time.frameCount == _suppressFrame || Event.current.type != EventType.Repaint)
            {
                return;
            }

            float imprint = ImprintAlpha();
            float vignetteStrength = VignetteStrength;
            float dark = Mathf.Clamp01(0.92f * _incomingFire.Pressure * vignetteStrength +
                _concussion * (0.35f + 0.65f * vignetteStrength));
            float pulse = 0.68f * _incomingFire.Startle * vignetteStrength;
            float flash = _flash * 0.55f;
            if (imprint <= 0.002f && dark <= 0.002f && pulse <= 0.002f && flash <= 0.002f)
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

            if (pulse > 0.002f)
            {
                var camera = PlayerView.Current();
                Vector3 side = camera != null ? camera.transform.InverseTransformDirection(_startleDirection) : Vector3.zero;
                float shift = 0.13f * _incomingFire.Startle;
                GUI.color = new Color(1f, 1f, 1f, pulse);
                GUI.DrawTextureWithTexCoords(screen, VignetteTexture(),
                    new Rect(side.x * shift, side.y * shift, 1f, 1f));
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
    }
}
