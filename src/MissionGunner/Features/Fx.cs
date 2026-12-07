using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.Events;

namespace MissionGunner
{
    /// <summary>
    /// Feature 15: explosions.
    ///
    /// Ravenfield's explosion is a damage event with a prefab stuck on the projectile: a burst of
    /// particles that lives for a few hundred milliseconds, no light of its own, and nothing that
    /// happens outside the blast radius. A grenade and a tank shell look the same and neither one
    /// pushes the world back. This feature draws its own explosion on top of the vanilla one, in
    /// layers, each with the timing that makes it read as a blast rather than as a puff.
    ///
    ///   * Flash. A white-hot burst at the point of detonation, gone in a tenth of a second. It is
    ///     the frame that makes an explosion feel instant instead of fading in.
    ///   * Fireball. There is no ramp-up: the fireball is already at full size when it appears, then
    ///     expands and cools white -> yellow -> orange -> dark red, rising as it goes.
    ///   * Shockwave. A thin ring on the ground, expanding faster than the fireball and gone before
    ///     the smoke arrives, plus a camera-facing shell for a burst in the air.
    ///   * Sparks and debris. Streaks thrown out along their own velocity, and dark chunks on
    ///     ballistic arcs that settle on the ground.
    ///   * Smoke. The part that gives an explosion its weight: slow, expanding, drifting, and the
    ///     only layer still there a second later. It is what makes the blast leave something behind.
    ///   * Impact cloud. The dirt the blast itself throws: a dense knot at the point of impact with a
    ///     skirt of dust rolling out flat along the ground. It is what makes a blast read as having
    ///     hit something rather than as a ball of fire appearing beside it, and it is the last thing
    ///     to fade. An airburst gets none of it.
    ///   * Flash, shake, light. A close blast whites out the screen for a frame, and lights the ground
    ///     through the game's own muzzle flash light, so the scene is lit by the explosion instead of
    ///     only decorated by it. The camera is shaken only when the blast actually hits the player:
    ///     see <see cref="OnPlayerDamaged"/>.
    ///
    /// None of it uses a shader of its own. A mod cannot ship a shader asset, and a Unity build
    /// cannot compile one at run time, so the effects are geometry: quads in one mesh, drawn through
    /// the game's own particle shaders (<c>Particles/Additive</c> and <c>Particles/Alpha Blended</c>,
    /// both present in the build), with textures generated here at first use. Brightness above white
    /// comes from the particle shader's tint, which the game's bloom picks up, rather than from
    /// vertex colours: a mesh vertex colour is quantised to bytes and cannot go past 1.
    ///
    /// The explosion itself is found on <c>ActorManager.OnExplosion</c>, a public
    /// <c>UnityEvent&lt;ExplosionInfo&gt;</c> the game invokes in <c>ActorManager.Explode</c>. Every
    /// path into a blast goes through that one method - grenades, rockets, tank shells, C4,
    /// destructibles, scripts - so listening there catches all of them without a Harmony patch on a
    /// method with two overloads. Vehicle wrecks explode through <c>Vehicle.Explode</c> instead and
    /// are left to their own prefabs.
    /// </summary>
    internal static class Fx
    {
        internal static ConfigEntry<bool> Enabled;

        /// <summary>Enabled, and the "AHEADS: FX" mutator is ticked for this match.</summary>
        internal static bool On
        {
            get { return Enabled.Value && Mutators.Active(Mutators.Feature.Explosions); }
        }

        // The feel settings live on the mutator's settings button; these are their ids and defaults.
        internal const string ScaleId = "explosionScale";
        internal const string SmokeSecondsId = "smokeSeconds";
        internal const string ShakeId = "shake";
        internal const string FlashId = "screenFlash";

        internal const float DefaultScale = 1f;
        internal const float DefaultSmokeSeconds = 4.5f;
        internal const float DefaultShake = 1f;

        /// <summary>Multiplies every drawn size, so one setting resizes the whole effect.</summary>
        internal static float Scale
        {
            get { return Mutators.Range(Mutators.Feature.Explosions, ScaleId, DefaultScale); }
        }

        /// <summary>How long the smoke of a blast hangs in the air. 0 turns the smoke off.</summary>
        internal static float SmokeSeconds
        {
            get { return Mutators.Range(Mutators.Feature.Explosions, SmokeSecondsId, DefaultSmokeSeconds); }
        }

        /// <summary>
        /// How hard a blast that actually hits the player rocks the camera. 0 turns the shake off.
        /// A blast the player was not hit by does not shake the camera at all.
        /// </summary>
        internal static float Shake
        {
            get { return Mutators.Range(Mutators.Feature.Explosions, ShakeId, DefaultShake); }
        }

        internal static bool ScreenFlash
        {
            get { return Mutators.Bool(Mutators.Feature.Explosions, FlashId, true); }
        }

        // ------------------------------------------------------------------ timing

        private const float FlashSeconds = 0.13f;
        private const float CoreSeconds = 0.42f;
        private const float PuffSeconds = 1.15f;
        private const float ShockSeconds = 0.5f;
        private const float DustSeconds = 1.5f;
        private const float SparkSeconds = 1f;
        private const float DebrisSeconds = 2.2f;
        private const float SteamSeconds = 2.4f;

        // How close the white-out of a blast reaches. Beyond this the screen is untouched.
        private const float FlashNear = 26f;

        // Blasts further away than this are not drawn at all: the smoke would be a pixel.
        private const float DrawRange = 900f;

        // Bounds on the work one frame can be asked to do. A cluster of grenades must not turn into
        // thousands of quads.
        private const int MaxBlasts = 24;
        private const int MaxQuads = 4000;

        // Fire and sparks are grouped per blast rather than per particle, so this is the handful of
        // quads that share one seed and one age.
        private const int FirePuffs = 14;
        private const int SmokePuffs = 16;
        private const int ImpactPuffs = 16;
        private const int ImpactCorePuffs = 7;
        private const int SparkCount = 26;
        private const int DebrisPieces = 12;
        private const int SteamPuffs = 16;

        // ------------------------------------------------------------------ state

        private sealed class Blast
        {
            internal Vector3 Point;
            internal Vector3 Ground;      // the surface the ring sits on
            internal Vector3 Wind;        // metres per second the smoke drifts at
            internal float Radius;        // the game's own blast radius, metres
            internal float Power;         // 0 to 1, from the blast's damage
            internal float Height;        // how far the blast is above its ground
            internal float Start;
            internal int Seed;
            internal bool Water;
            internal Bounds Bounds;
        }

        private struct Quad
        {
            internal Vector3 Centre;
            internal Vector3 Right;   // half the quad, along its own x
            internal Vector3 Up;      // half the quad, along its own y
            internal Color Colour;
            internal float Distance;  // squared, for the smoke's back-to-front order
        }

        private static readonly List<Blast> Blasts = new List<Blast>();
        private static readonly List<Quad> Glow = new List<Quad>();
        private static readonly List<Quad> Rings = new List<Quad>();
        private static readonly List<Quad> SmokeQuads = new List<Quad>();

        private static ActorManager _manager;
        private static UnityAction<ExplosionInfo> _handler;
        private static int _seed;

        private static Camera _camera;
        private static Vector3 _camPosition;
        private static Vector3 _camRight;
        private static Vector3 _camUp;
        private static readonly UnityEngine.Plane[] Planes = new UnityEngine.Plane[6];

        private static Mesh _glowMesh;
        private static Mesh _ringMesh;
        private static Mesh _smokeMesh;

        private static Material _glowMaterial;
        private static Material _ringMaterial;
        private static Material _smokeMaterial;

        // True when the material had to fall back to a premultiplied-alpha shader, in which case the
        // vertex colours are multiplied through by their own alpha before they are written.
        private static bool _premultiply;

        private static bool _shaderLogged;
        private static bool _blastLogged;

        // The screen flash, decayed in Tick from whichever blast last lit the screen.
        private static float _flash;

        // Scratch buffers for the mesh, reused every frame: a blast is dozens of quads and there can
        // be several, so allocating fresh arrays per draw call would be megabytes of garbage a
        // second.
        private static Vector3[] _vertices = new Vector3[0];
        private static Color[] _colours = new Color[0];
        private static Vector2[] _uvs = new Vector2[0];
        private static int[] _triangles = new int[0];

        private static readonly Comparison<Quad> FarFirstOf = FarFirst;

        // ------------------------------------------------------------------ lifecycle

        /// <summary>Forgets everything: a new level has no blasts and a new manager.</summary>
        internal static void Reset()
        {
            Unsubscribe();
            Blasts.Clear();
            _flash = 0f;

            // The textures are generated, and the noise in two of them costs a few milliseconds.
            // Doing it here puts that cost in the level load, where it cannot be felt, instead of on
            // the first grenade of the match. The mutator is not necessarily read yet at this point,
            // so the master switch is what decides.
            if (!Enabled.Value)
            {
                return;
            }

            try
            {
                Prepare();
            }
            catch (Exception e)
            {
                MissionGunnerPlugin.Log.LogWarning("could not prepare the explosion FX: " + e.Message);
            }
        }

        /// <summary>Builds the textures and materials up front.</summary>
        private static void Prepare()
        {
            if (GlowMaterial() != null && RingMaterial() != null)
            {
                SmokeMaterial();
            }
        }

        /// <summary>
        /// Watches for blasts and ages the ones being drawn. Called from <see cref="HudRunner"/>'s
        /// Update.
        /// </summary>
        internal static void Tick()
        {
            if (!On)
            {
                Reset();
                return;
            }

            // The manager is rebuilt with every level, and its event dies with it. Watching the
            // reference each frame is what keeps the listener on the live one.
            var manager = ActorManager.instance;
            if (manager != _manager)
            {
                Unsubscribe();
                if (manager != null)
                {
                    _manager = manager;
                    _handler = Received;
                    manager.OnExplosion.AddListener(_handler);
                }
            }

            float now = Time.time;
            for (int i = Blasts.Count - 1; i >= 0; i--)
            {
                if (now - Blasts[i].Start > Life(Blasts[i]))
                {
                    Blasts.RemoveAt(i);
                }
            }

            if (_flash > 0.002f)
            {
                _flash = Mathf.Max(0f, _flash - Time.deltaTime * 3.2f);
            }
        }

        private static void Unsubscribe()
        {
            if (_manager != null && _handler != null && _manager.OnExplosion != null)
            {
                _manager.OnExplosion.RemoveListener(_handler);
            }

            _manager = null;
            _handler = null;
        }

        /// <summary>
        /// How long a blast keeps being drawn. Long enough for the last smoke puff to fade out on its
        /// own rather than be cut off mid-life: the puffs start up to a third of a second late and some
        /// of them live longer than the smoke setting, so the smoke is multiplied out here.
        /// </summary>
        private static float Life(Blast blast)
        {
            float smoke = SmokeSeconds;
            float longest = smoke > 0.05f
                ? Mathf.Max(smoke * 1.3f + 0.5f, ImpactLife() * 1.5f)
                : 0f;
            return Mathf.Max(DebrisSeconds, Mathf.Max(SteamSeconds + 0.8f, longest)) + 0.2f;
        }

        /// <summary>
        /// A blast went off. Everything it needs is read now: the event carries a struct that the
        /// game does not keep, and the effect is a pure function of the point, the radius and the
        /// time since it happened.
        /// </summary>
        private static void Received(ExplosionInfo info)
        {
            if (!On)
            {
                return;
            }

            var camera = PlayerView.Current();
            if (camera == null)
            {
                return;
            }

            var configuration = info.configuration;
            if (configuration == null)
            {
                return;
            }

            float radius = configuration.damageRange;
            if (radius < 1.5f)
            {
                return;
            }

            Vector3 point = info.point;
            float distance = Vector3.Distance(point, camera.transform.position);
            if (distance > DrawRange)
            {
                return;
            }

            // A blast under the sea is a column of steam, not a fireball.
            float depth;
            bool water = WaterLevel.IsInWater(point, out depth);

            float ground = GroundAt(point);
            float height = point.y - ground;
            float power = Mathf.Clamp01(configuration.damage / 400f);
            int seed = ++_seed;

            var blast = new Blast
            {
                Point = point,
                Ground = new Vector3(point.x, ground, point.z),
                Wind = WindFor(seed),
                Radius = Mathf.Clamp(radius, 1.5f, 60f),
                Power = power,
                Height = height,
                Start = Time.time,
                Seed = seed,
                Water = water
            };

            float reach = blast.Radius * 5f;
            blast.Bounds = new Bounds(point + Vector3.up * blast.Radius, Vector3.one * (reach * 2f));

            while (Blasts.Count >= MaxBlasts)
            {
                Blasts.RemoveAt(0);
            }

            Blasts.Add(blast);

            if (!_blastLogged)
            {
                _blastLogged = true;
                MissionGunnerPlugin.Log.LogInfo("explosion FX: first blast, radius " + blast.Radius.ToString("0.0") +
                                                " m, damage " + configuration.damage.ToString("0") +
                                                ", power " + blast.Power.ToString("0.00") +
                                                (water ? ", in water" : ", " + height.ToString("0.0") + " m above the ground"));
            }

            Light(blast, distance);
            FlashOnce(blast, distance);
        }

        /// <summary>The ground under a point, or the point itself where there is no ground.</summary>
        private static float GroundAt(Vector3 point)
        {
            RaycastHit hit;
            if (Physics.Raycast(point + Vector3.up * 0.5f, Vector3.down, out hit, 8f, ~0,
                    QueryTriggerInteraction.Ignore))
            {
                return hit.point.y;
            }

            return point.y;
        }

        private static Vector3 WindFor(int seed)
        {
            float angle = Noise(seed, 0, 11) * 6.2831853f;
            float speed = 0.25f + 0.9f * Noise(seed, 0, 12);
            return new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle)) * speed;
        }

        // ------------------------------------------------------------------ the blast itself

        /// <summary>
        /// Lights the ground through the game's own muzzle-flash light. One pooled light is all the
        /// game has, and an explosion taking it over for a moment is what makes the ground beside a
        /// blast brighten.
        /// </summary>
        private static void Light(Blast blast, float distance)
        {
            var manager = MuzzleFlashManager.instance;
            if (manager == null)
            {
                return;
            }

            try
            {
                MuzzleFlashManager.RegisterLightFlash(blast.Point, distance, false, blast.Radius * 2.5f);
            }
            catch (Exception)
            {
                // The light is a nicety; the feature draw is not worth losing over it.
            }
        }

        /// <summary>
        /// A hit that actually moved the player rocks the camera. Nothing else does.
        ///
        /// This used to be driven by distance from the blast, which is not the same thing: a shell
        /// that went off behind a wall, or at the far edge of its own reach, still threw the camera
        /// about. The game's own damage is the signal. <c>DamageInfo.balanceDamage</c> is the part of
        /// a hit that costs the player their footing, and the game applies it only to the people a
        /// blast actually reached; small arms leave it at zero, so a bullet hit - which already has
        /// its own red flash - does not shake the camera, and neither does a suppression near miss.
        ///
        /// Inside a vehicle the camera is mounted to the hull, not carried in the head: there the hit
        /// is felt through the armour, not in the camera, and a vehicle's own gun puts an explosion
        /// into the ground on every shot.
        /// </summary>
        internal static void OnPlayerDamaged(Actor actor, DamageInfo info)
        {
            if (!On || actor == null || actor != LocalPlayer.actor)
            {
                return;
            }

            float strength = Shake;
            float balance = Mathf.Max(0f, info.balanceDamage);
            if (strength <= 0.001f || balance <= 0.01f)
            {
                return;
            }

            if (actor.dead || actor.IsSeated())
            {
                return;
            }

            var parent = PlayerFpParent.instance;
            if (parent == null)
            {
                return;
            }

            // balanceDamage is hundreds at the point of a blast and clamped to 20 when it only leaks
            // through cover; 150 is the scale of a direct hit. ApplyScreenshake clamps 50 and 15
            // itself, and one iteration is 0.17 s.
            float power = Mathf.Clamp01(balance / 150f);
            float magnitude = Mathf.Clamp((3f + 27f * power) * strength, 0f, 50f);
            int iterations = Mathf.Clamp(1 + Mathf.RoundToInt(3f * power * strength), 1, 6);

            try
            {
                parent.ApplyScreenshake(magnitude, iterations);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>The white-out, only for a blast close enough to hurt.</summary>
        private static void FlashOnce(Blast blast, float distance)
        {
            if (!ScreenFlash || distance > FlashNear)
            {
                return;
            }

            float near = 1f - Mathf.Clamp01(distance / FlashNear);
            float strength = 0.55f * near * near * (0.6f + 0.4f * blast.Power);
            if (strength > _flash)
            {
                _flash = strength;
            }
        }

        // ------------------------------------------------------------------ drawing

        /// <summary>
        /// Builds and draws the blast geometry for this frame. Called from <see cref="HudRunner"/>'s
        /// LateUpdate, after the camera has moved, so the quads face where it is looking now.
        /// </summary>
        internal static void LateUpdate()
        {
            if (!On || Blasts.Count == 0)
            {
                return;
            }

            _camera = PlayerView.Current();
            if (_camera == null)
            {
                return;
            }

            var transform = _camera.transform;
            _camPosition = transform.position;
            _camRight = transform.right;
            _camUp = transform.up;

            GeometryUtility.CalculateFrustumPlanes(_camera, Planes);

            Glow.Clear();
            Rings.Clear();
            SmokeQuads.Clear();

            float now = Time.time;
            for (int i = 0; i < Blasts.Count; i++)
            {
                var blast = Blasts[i];

                // Off screen entirely: nothing this blast draws can be seen.
                if (!GeometryUtility.TestPlanesAABB(Planes, blast.Bounds))
                {
                    continue;
                }

                float age = now - blast.Start;
                float size = blast.Radius * Mathf.Max(0.35f, Scale);

                if (blast.Water)
                {
                    Steam(blast, age, size);
                }
                else
                {
                    Fireball(blast, age, size);
                    Shockwave(blast, age, size);
                    Sparks(blast, age, size);
                    Debris(blast, age, size);
                    Impact(blast, age, size);
                    Smoke(blast, age, size);
                }
            }

            if (SmokeQuads.Count > 1)
            {
                SmokeQuads.Sort(FarFirstOf);
            }

            Draw(Glow, ref _glowMesh, _glowMaterial);
            Draw(Rings, ref _ringMesh, _ringMaterial);
            Draw(SmokeQuads, ref _smokeMesh, _smokeMaterial);
        }

        /// <summary>The flash: one burst at the point, then the fireball growing out of it.</summary>
        private static void Fireball(Blast blast, float age, float size)
        {
            // The flash. Full brightness on the first frame and gone in a tenth of a second, which
            // is what makes the blast read as instant rather than as something fading in.
            float flash = Mathf.Clamp01(age / FlashSeconds);
            if (flash < 1f)
            {
                float alpha = (1f - flash) * (1f - flash);
                float half = size * (0.8f + 0.35f * flash);
                var white = new Color(1f, 0.99f, 0.95f, alpha);
                Billboard(Glow, blast.Point, half, white, 0f);
                Billboard(Glow, blast.Point + Vector3.up * (size * 0.12f), half * 0.62f, white, 0f);
            }

            // The core: three overlapping quads, cooler than the flash, so the middle of the ball
            // stays hot while its edges have already gone orange.
            float core = Mathf.Clamp01(age / CoreSeconds);
            if (core < 1f)
            {
                float half = size * (0.40f + 0.22f * Ease(core, 1.5f));
                for (int i = 0; i < 3; i++)
                {
                    var offset = new Vector3(
                        (Noise(i, blast.Seed, 2) - 0.5f) * size * 0.16f,
                        (Noise(i, blast.Seed, 3) - 0.5f) * size * 0.13f,
                        (Noise(i, blast.Seed, 4) - 0.5f) * size * 0.16f);

                    Color colour = Fire(core * 0.45f, Mathf.Pow(1f - core, 1.2f) * 0.95f);
                    Billboard(Glow, blast.Point + offset, half * (0.7f + 0.3f * Noise(i, blast.Seed, 5)),
                        colour, Noise(i, blast.Seed, 6) * 6.2831853f);
                }
            }

            // The burning ball: particles thrown out, each expanding and rising on its own. The ball
            // ends up about as wide as the blast radius it came from, which is what makes a shell
            // look bigger than a grenade without either one swallowing the screen.
            for (int i = 0; i < FirePuffs; i++)
            {
                float delay = Noise(i, blast.Seed, 1) * 0.18f;
                float t = Over(age, delay, delay + PuffSeconds * (0.7f + 0.5f * Noise(i, blast.Seed, 2)));
                if (t <= 0f || t >= 1f)
                {
                    continue;
                }

                Vector3 direction = Ball(i, blast.Seed, 0.35f);
                float reach = size * (0.10f + 0.30f * Ease(t, 1.7f)) * (0.6f + 0.7f * Noise(i, blast.Seed, 7));
                Vector3 centre = blast.Point
                                 + direction * reach
                                 + Vector3.up * (size * 0.22f * Ease(t, 1.6f));

                float half = size * Mathf.Lerp(
                    0.26f + 0.14f * Noise(i, blast.Seed, 8),
                    0.42f + 0.22f * Noise(i, blast.Seed, 9),
                    Ease(t, 0.7f));

                // A slow flicker, so the ball boils instead of sitting there as a painted blob.
                float flicker = 0.82f + 0.18f * Noise(i, Mathf.FloorToInt(age * 18f), 10);
                float alpha = Mathf.Pow(1f - t, 1.35f) * flicker * (0.6f + 0.4f * Noise(i, blast.Seed, 11));

                Billboard(Glow, centre, half, Fire(t, alpha), Noise(i, blast.Seed, 12) * 6.2831853f);
            }
        }

        /// <summary>The ring, and the dust it kicks off the ground.</summary>
        private static void Shockwave(Blast blast, float age, float size)
        {
            float t = Mathf.Clamp01(age / ShockSeconds);
            if (t < 1f)
            {
                // Fast at first and then slowing: a shock front, not a ripple on a pond.
                float reach = size * (0.35f + 2.6f * Ease(t, 2.4f));
                var colour = new Color(1f, 0.95f, 0.86f, 0.6f * Mathf.Pow(1f - t, 2f));
                Ring(Rings, blast.Ground + Vector3.up * 0.12f, reach, colour);

                // In the air a ground ring would be nonsense, so the shell is drawn around the blast
                // in the camera's plane instead.
                if (blast.Height > 1.5f)
                {
                    BillboardRing(Rings, blast.Point, size * (0.5f + 2.2f * Ease(t, 2.4f)), colour);
                }
            }

            float dust = Mathf.Clamp01(age / DustSeconds);
            if (dust < 1f && blast.Height < 3f)
            {
                // How far the dust rolls depends on the size of the blast: a grenade lifts a ring a
                // few metres across, a shell throws one the width of a street.
                float reach = size * (0.4f + (1.4f + 1.8f * blast.Power) * Ease(dust, 1.6f));
                var colour = new Color(0.78f, 0.70f, 0.58f, 0.22f * Mathf.Pow(1f - dust, 2.2f));
                Ring(Rings, blast.Ground + Vector3.up * 0.08f, reach, colour);
            }
        }

        /// <summary>Sparks, drawn as streaks along their own velocity.</summary>
        private static void Sparks(Blast blast, float age, float size)
        {
            for (int i = 0; i < SparkCount; i++)
            {
                float life = SparkSeconds * (0.4f + 0.6f * Noise(i, blast.Seed, 21));
                float t = age / life;
                if (t >= 1f)
                {
                    continue;
                }

                float speed = size * (1.5f + 3.2f * Noise(i, blast.Seed, 22));
                Vector3 velocity = Ball(i, blast.Seed, 0.15f) * speed;
                float time = t * life;
                Vector3 position = blast.Point + velocity * time + Vector3.down * (9f * time * time);

                float halfLength = Mathf.Min(0.9f, 0.055f * speed) * (1f - 0.55f * t);
                if (halfLength < 0.02f)
                {
                    continue;
                }

                Color colour = Color.Lerp(new Color(1f, 0.94f, 0.66f), new Color(1f, 0.34f, 0.06f), t);
                colour.a = Mathf.Pow(1f - t, 1.3f);

                Streak(Glow, position, velocity + Vector3.down * (18f * time), halfLength,
                    halfLength * 0.24f, colour);
            }
        }

        /// <summary>Chunks of whatever was in the way, on their way back down.</summary>
        private static void Debris(Blast blast, float age, float size)
        {
            for (int i = 0; i < DebrisPieces; i++)
            {
                float life = DebrisSeconds * (0.6f + 0.5f * Noise(i, blast.Seed, 31));
                float t = age / life;
                if (t >= 1f)
                {
                    continue;
                }

                Vector3 velocity = Ball(i, blast.Seed, 0.05f) * (size * (0.5f + 1.3f * Noise(i, blast.Seed, 32)))
                                  + Vector3.up * (size * (0.7f + 1.1f * Noise(i, blast.Seed, 33)));

                float time = t * life;
                Vector3 position = blast.Point + velocity * time + Vector3.down * (9f * time * time);

                // Settles on the ground instead of sinking through it.
                if (position.y < blast.Ground.y)
                {
                    position.y = blast.Ground.y;
                }

                float half = Mathf.Max(0.05f, size * (0.018f + 0.014f * Noise(i, blast.Seed, 34)));
                var colour = new Color(0.17f, 0.15f, 0.13f, 0.9f * Mathf.Pow(1f - t, 0.7f));
                Billboard(SmokeQuads, position, half, colour, Noise(i, blast.Seed, 35) * 6.2831853f + time * 2f);
            }
        }

        /// <summary>
        /// The smoke the impact itself throws: the flat, fast, ground-hugging cloud a shell kicking
        /// into dirt or a wall leaves behind. The rising smoke above it is the fireball cooling; this
        /// is the part that makes a blast look like it hit something.
        ///
        /// It is a knot of dense puffs at the point of impact with a skirt of finer dust rolling out
        /// along the ground. It stays low - nothing here climbs more than about half the blast
        /// radius - so it reads as dirt and dust rather than as more fire. An airburst has no ground
        /// to strike and gets none of it.
        /// </summary>
        private static void Impact(Blast blast, float age, float size)
        {
            float life = ImpactLife();
            if (life <= 0.05f || blast.Height > 2.5f)
            {
                return;
            }

            float ground = blast.Ground.y;

            // The knot: what the blast actually hit. Dense and warm at once, it swells and lifts
            // slowly, and it is what the eye reads as "that shell landed there".
            for (int i = 0; i < ImpactCorePuffs; i++)
            {
                float delay = 0.02f + 0.10f * Noise(i, blast.Seed, 71);
                float t = Over(age, delay, delay + life * (0.85f + 0.25f * Noise(i, blast.Seed, 72)));
                if (t <= 0f || t >= 1f)
                {
                    continue;
                }

                Vector3 direction = Ball(i, blast.Seed, 0.55f);
                Vector3 centre = blast.Point + direction * (size * 0.20f * Ease(t, 0.6f));
                centre.y = Mathf.Max(centre.y, ground + size * (0.05f + 0.44f * Ease(t, 1.5f)) + 0.15f);

                float half = size * Mathf.Lerp(0.30f + 0.10f * Noise(i, blast.Seed, 73),
                                               0.78f + 0.34f * Noise(i, blast.Seed, 74), Ease(t, 0.5f));

                Color colour = Color.Lerp(new Color(0.63f, 0.56f, 0.46f), new Color(0.52f, 0.50f, 0.46f),
                                          Mathf.Pow(t, 0.6f));
                colour.a = 0.62f * Mathf.Min(1f, t / 0.06f) * Mathf.Pow(1f - t, 1.7f);

                Billboard(SmokeQuads, centre, half, colour, Noise(i, blast.Seed, 75) * 6.2831853f
                                                                  + (t * life) * 0.5f);
            }

            // The skirt: the ground being swept. Thrown out flat and fast, thinning as it goes, so
            // the cloud has a wide base instead of standing on a stalk.
            for (int i = 0; i < ImpactPuffs; i++)
            {
                float delay = 0.02f + 0.18f * Noise(i, blast.Seed, 76);
                float t = Over(age, delay, delay + life * (0.70f + 0.45f * Noise(i, blast.Seed, 77)));
                if (t <= 0f || t >= 1f)
                {
                    continue;
                }

                float angle = Noise(i, blast.Seed, 78) * 6.2831853f;
                var sideways = new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle));

                // A shell throws its dust much further than a grenade: the reach comes from the
                // blast's own size, not from a fixed number of metres per second.
                float reach = size * (0.35f + (1.15f + 1.15f * blast.Power) * Ease(t, 1.8f)) *
                              (0.7f + 0.6f * Noise(i, blast.Seed, 79));

                Vector3 centre = blast.Ground
                                 + sideways * reach
                                 + Vector3.up * (size * (0.06f + 0.30f * Ease(t, 1.3f)))
                                 + blast.Wind * (t * life * 0.7f);

                float half = size * Mathf.Lerp(0.18f + 0.08f * Noise(i, blast.Seed, 80),
                                               0.60f + 0.30f * Noise(i, blast.Seed, 81), Ease(t, 0.6f));

                var colour = new Color(0.70f, 0.64f, 0.54f);
                colour.a = 0.45f * Mathf.Min(1f, t / 0.08f) * Mathf.Pow(1f - t, 2f);

                Billboard(SmokeQuads, centre, half, colour, Noise(i, blast.Seed, 82) * 6.2831853f);
            }
        }

        /// <summary>
        /// How long the impact cloud hangs. It is the last thing of a blast still visible, so it
        /// follows the smoke setting rather than a constant of its own: turning smoke off turns the
        /// impact cloud off with it.
        /// </summary>
        private static float ImpactLife()
        {
            float smoke = SmokeSeconds;
            if (smoke <= 0.05f)
            {
                return 0f;
            }

            return Mathf.Clamp(smoke * 0.95f, 0.8f, 4.5f);
        }

        /// <summary>
        /// The smoke. It starts where the fire was, expands and rises slowly, drifts on a wind of its
        /// own, and is the only layer still there a second later: this is what a blast leaves behind.
        /// </summary>
        private static void Smoke(Blast blast, float age, float size)
        {
            float life = SmokeSeconds;
            if (life <= 0.05f)
            {
                return;
            }

            for (int i = 0; i < SmokePuffs; i++)
            {
                float delay = 0.05f + 0.32f * Noise(i, blast.Seed, 41);
                float t = Over(age, delay, delay + life * (0.75f + 0.5f * Noise(i, blast.Seed, 42)));
                if (t <= 0f || t >= 1f)
                {
                    continue;
                }

                Vector3 direction = Ball(i, blast.Seed, 0.25f);
                Vector3 centre = blast.Point
                                 + direction * (size * 0.42f * Ease(t, 1.5f))
                                 + Vector3.up * (size * (0.22f + 1.05f * Ease(t, 1.35f)))
                                 + blast.Wind * (t * life);

                float half = size * Mathf.Lerp(
                    0.34f + 0.18f * Noise(i, blast.Seed, 43),
                    0.92f + 0.55f * Noise(i, blast.Seed, 44),
                    Ease(t, 0.55f));

                // Dark and warm at the start, grey and pale as it cools and thins.
                Color colour = Color.Lerp(new Color(0.30f, 0.23f, 0.18f), new Color(0.44f, 0.42f, 0.40f),
                    Mathf.Pow(t, 0.7f));

                // Fades in over the first frames and out over the rest of its life, never all at once.
                float fade = Mathf.Min(1f, t / 0.05f) * Mathf.Pow(1f - t, 1.1f);
                colour.a = 0.8f * fade;

                Billboard(SmokeQuads, centre, half, colour, Noise(i, blast.Seed, 45) * 6.2831853f
                                                          + (t * life) * (0.35f + 0.5f * Noise(i, blast.Seed, 46)));
            }
        }

        /// <summary>A blast in the water: a column of steam instead of a fireball.</summary>
        private static void Steam(Blast blast, float age, float size)
        {
            float ring = Mathf.Clamp01(age / (SteamSeconds * 0.7f));
            if (ring < 1f)
            {
                var colour = new Color(0.92f, 0.95f, 1f, 0.5f * Mathf.Pow(1f - ring, 2f));
                Ring(Rings, blast.Point + Vector3.up * 0.1f, size * (0.4f + 2.6f * Ease(ring, 2f)), colour);
            }

            for (int i = 0; i < SteamPuffs; i++)
            {
                float delay = 0.04f + 0.3f * Noise(i, blast.Seed, 51);
                float t = Over(age, delay, delay + SteamSeconds * (0.7f + 0.5f * Noise(i, blast.Seed, 52)));
                if (t <= 0f || t >= 1f)
                {
                    continue;
                }

                Vector3 direction = Ball(i, blast.Seed, 0.55f);
                float rise = size * (1.5f * Ease(t, 1.3f) - 0.5f * t * t);
                Vector3 centre = blast.Point + direction * (size * 0.3f * t) + Vector3.up * Mathf.Max(0f, rise);

                float half = size * Mathf.Lerp(0.25f, 0.7f + 0.4f * Noise(i, blast.Seed, 53), Ease(t, 0.6f));
                var colour = new Color(0.90f, 0.92f, 0.94f,
                    Mathf.Min(1f, t / 0.05f) * Mathf.Pow(1f - t, 1.4f) * 0.75f);

                Billboard(SmokeQuads, centre, half, colour, Noise(i, blast.Seed, 54) * 6.2831853f);
            }
        }

        // ------------------------------------------------------------------ quads

        /// <summary>A quad facing the camera, rotated about the view axis by <paramref name="roll"/>.</summary>
        private static void Billboard(List<Quad> list, Vector3 centre, float half, Color colour, float roll)
        {
            if (list.Count >= MaxQuads)
            {
                return;
            }

            float cos = Mathf.Cos(roll);
            float sin = Mathf.Sin(roll);

            list.Add(new Quad
            {
                Centre = centre,
                Right = (_camRight * cos + _camUp * sin) * half,
                Up = (_camUp * cos - _camRight * sin) * half,
                Colour = colour,
                Distance = (centre - _camPosition).sqrMagnitude
            });
        }

        /// <summary>A quad stretched along <paramref name="velocity"/>: a spark's streak.</summary>
        private static void Streak(List<Quad> list, Vector3 centre, Vector3 velocity, float halfLength,
            float halfWidth, Color colour)
        {
            if (list.Count >= MaxQuads)
            {
                return;
            }

            Vector3 axis = velocity.sqrMagnitude > 1e-6f ? velocity.normalized : _camUp;
            Vector3 right = Vector3.Cross(axis, _camPosition - centre);
            right = right.sqrMagnitude > 1e-8f ? right.normalized : _camRight;

            list.Add(new Quad
            {
                Centre = centre,
                Right = right * halfWidth,
                Up = axis * halfLength,
                Colour = colour,
                Distance = (centre - _camPosition).sqrMagnitude
            });
        }

        /// <summary>A flat ring on the ground plane.</summary>
        private static void Ring(List<Quad> list, Vector3 centre, float radius, Color colour)
        {
            if (list.Count >= MaxQuads)
            {
                return;
            }

            list.Add(new Quad
            {
                Centre = centre,
                Right = new Vector3(radius, 0f, 0f),
                Up = new Vector3(0f, 0f, radius),
                Colour = colour,
                Distance = (centre - _camPosition).sqrMagnitude
            });
        }

        /// <summary>A ring in the camera's plane: a shock shell seen from outside.</summary>
        private static void BillboardRing(List<Quad> list, Vector3 centre, float radius, Color colour)
        {
            if (list.Count >= MaxQuads)
            {
                return;
            }

            list.Add(new Quad
            {
                Centre = centre,
                Right = _camRight * radius,
                Up = _camUp * radius,
                Colour = colour,
                Distance = (centre - _camPosition).sqrMagnitude
            });
        }

        private static int FarFirst(Quad a, Quad b)
        {
            return b.Distance.CompareTo(a.Distance);
        }

        // ------------------------------------------------------------------ meshes

        private static void Draw(List<Quad> quads, ref Mesh mesh, Material material)
        {
            if (material == null || quads.Count == 0)
            {
                return;
            }

            if (mesh == null)
            {
                mesh = new Mesh { hideFlags = HideFlags.DontUnloadUnusedAsset };
                mesh.MarkDynamic();
            }

            Build(quads, mesh);

            // Identity: the vertices are already in world space. The bounds are the size of the
            // world, because one mesh holds blasts anywhere in it and the per-blast culling has
            // already happened above.
            mesh.bounds = new Bounds(Vector3.zero, Vector3.one * 1e6f);
            Graphics.DrawMesh(mesh, Matrix4x4.identity, material, 0, _camera, 0, null, false, false);
        }

        private static void Build(List<Quad> quads, Mesh mesh)
        {
            int count = quads.Count;
            Reserve(count);

            for (int i = 0; i < count; i++)
            {
                Quad quad = quads[i];
                int v = i * 4;
                int t = i * 6;

                _vertices[v] = quad.Centre - quad.Right - quad.Up;
                _vertices[v + 1] = quad.Centre - quad.Right + quad.Up;
                _vertices[v + 2] = quad.Centre + quad.Right + quad.Up;
                _vertices[v + 3] = quad.Centre + quad.Right - quad.Up;

                _uvs[v] = new Vector2(0f, 0f);
                _uvs[v + 1] = new Vector2(0f, 1f);
                _uvs[v + 2] = new Vector2(1f, 1f);
                _uvs[v + 3] = new Vector2(1f, 0f);

                Color colour = quad.Colour;
                if (_premultiply)
                {
                    // A premultiplied-alpha fallback shader: the colour has to carry its own
                    // coverage, or a fading quad darkens the scene instead of clearing.
                    colour.r *= colour.a;
                    colour.g *= colour.a;
                    colour.b *= colour.a;
                }

                _colours[v] = colour;
                _colours[v + 1] = colour;
                _colours[v + 2] = colour;
                _colours[v + 3] = colour;

                _triangles[t] = v;
                _triangles[t + 1] = v + 1;
                _triangles[t + 2] = v + 2;
                _triangles[t + 3] = v;
                _triangles[t + 4] = v + 2;
                _triangles[t + 5] = v + 3;
            }

            mesh.Clear();
            mesh.SetVertices(_vertices, 0, count * 4);
            mesh.SetColors(_colours, 0, count * 4);
            mesh.SetUVs(0, _uvs, 0, count * 4);
            mesh.SetTriangles(_triangles, 0, count * 6, 0, false);
        }

        /// <summary>Grows the scratch buffers to hold <paramref name="quads"/> quads, keeping them.</summary>
        private static void Reserve(int quads)
        {
            if (_vertices.Length >= quads * 4)
            {
                return;
            }

            // Grow by whole quads so the vertex and index buffers always cover the same count.
            int capacity = Mathf.NextPowerOfTwo(quads);
            int vertices = capacity * 4;
            _vertices = new Vector3[vertices];
            _colours = new Color[vertices];
            _uvs = new Vector2[vertices];
            _triangles = new int[capacity * 6];
        }

        // ------------------------------------------------------------------ the screen flash

        /// <summary>Draws the white-out. Called from <see cref="HudRunner"/>'s OnGUI.</summary>
        internal static void Draw()
        {
            if (!On || _flash <= 0.002f)
            {
                return;
            }

            if (GameManager.instance == null || PlayerView.Spectating() || GameManager.IsPaused())
            {
                return;
            }

            var previous = GUI.color;
            GUI.color = new Color(1f, 0.94f, 0.84f, _flash * _flash * 0.9f);
            GUI.DrawTexture(new Rect(0f, 0f, Screen.width, Screen.height), Texture2D.whiteTexture);
            GUI.color = previous;
        }

        // ------------------------------------------------------------------ materials and textures

        private static Material GlowMaterial()
        {
            if (_glowMaterial != null)
            {
                return _glowMaterial;
            }

            _glowMaterial = Particle("additive", new[]
            {
                "Particles/Additive", "Legacy Shaders/Particles/Additive", "Mobile/Particles/Additive"
            }, GlowTexture(), new Color(0.78f, 0.66f, 0.52f, 1f));

            return _glowMaterial;
        }

        private static Material RingMaterial()
        {
            if (_ringMaterial != null)
            {
                return _ringMaterial;
            }

            _ringMaterial = Particle("additive", new[]
            {
                "Particles/Additive", "Legacy Shaders/Particles/Additive", "Mobile/Particles/Additive"
            }, RingTexture(), new Color(0.85f, 0.80f, 0.72f, 1f));

            return _ringMaterial;
        }

        private static Material SmokeMaterial()
        {
            if (_smokeMaterial != null)
            {
                return _smokeMaterial;
            }

            _smokeMaterial = Particle("alpha", new[]
            {
                "Particles/Alpha Blended", "Legacy Shaders/Particles/Alpha Blended"
            }, PuffTexture(), new Color(0.5f, 0.5f, 0.5f, 1f));

            return _smokeMaterial;
        }

        /// <summary>
        /// A material from the first shader in <paramref name="names"/> this build has. The legacy
        /// particle shaders multiply their output by two, so the tint is halved here to keep the
        /// colour that was meant. A build without any of them falls back to a sprite shader, whose
        /// blending is premultiplied and needs the colours changed to match.
        /// </summary>
        private static Material Particle(string kind, string[] names, Texture2D texture, Color tint)
        {
            for (int i = 0; i < names.Length; i++)
            {
                var shader = Shader.Find(names[i]);
                if (shader != null)
                {
                    var material = new Material(shader) { hideFlags = HideFlags.DontUnloadUnusedAsset };
                    material.mainTexture = texture;
                    if (material.HasProperty("_TintColor"))
                    {
                        material.SetColor("_TintColor", tint);
                    }

                    if (material.HasProperty("_Color"))
                    {
                        material.SetColor("_Color", Color.white);
                    }

                    if (!_shaderLogged)
                    {
                        _shaderLogged = true;
                        MissionGunnerPlugin.Log.LogInfo("explosion FX uses the game's \"" + names[i] + "\" shader.");
                    }

                    return material;
                }
            }

            var fallback = Shader.Find("Sprites/Default") ?? Shader.Find("UI/Default");
            if (fallback == null)
            {
                MissionGunnerPlugin.Log.LogWarning("explosion FX found no shader to draw with.");
                return null;
            }

            _premultiply = true;
            var premultiplied = new Material(fallback) { hideFlags = HideFlags.DontUnloadUnusedAsset };
            premultiplied.mainTexture = texture;
            return premultiplied;
        }

        /// <summary>A soft round glow, white in the middle and out to nothing at the edge.</summary>
        private static Texture2D GlowTexture()
        {
            const int size = 128;
            var pixels = new Color32[size * size];

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float u = (x + 0.5f) / size * 2f - 1f;
                    float v = (y + 0.5f) / size * 2f - 1f;
                    float r = Mathf.Sqrt(u * u + v * v);

                    float a = Mathf.Pow(Mathf.Clamp01(1f - r), 2.4f);
                    a += 0.7f * Mathf.Pow(Mathf.Clamp01(1f - r * 2.3f), 4f);
                    a = Mathf.Clamp01(a);

                    byte value = (byte)Mathf.RoundToInt(a * 255f);
                    pixels[y * size + x] = new Color32(255, 255, 255, value);
                }
            }

            return Texture(pixels, size);
        }

        /// <summary>
        /// A billow: noise inside a round falloff, so the smoke has an irregular edge instead of
        /// reading as a row of soft discs.
        /// </summary>
        private static Texture2D PuffTexture()
        {
            const int size = 256;
            var pixels = new Color32[size * size];
            const int seed = 4711;

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float u = (x + 0.5f) / size;
                    float v = (y + 0.5f) / size;
                    float r = Mathf.Sqrt((u - 0.5f) * (u - 0.5f) + (v - 0.5f) * (v - 0.5f)) * 2f;

                    float falloff = Mathf.Clamp01(1f - r);
                    float cloud = Clouds(u * 3.4f, v * 3.4f, seed);

                    float a = falloff * falloff * (0.45f + 0.95f * cloud);
                    a *= Mathf.SmoothStep(0f, 0.22f, falloff);
                    a = Mathf.Clamp01(a);

                    // White with a slightly warm centre, so a puff lit from beneath does not read
                    // as flat grey.
                    byte tone = (byte)Mathf.RoundToInt(Mathf.Lerp(255f, 235f, Mathf.Clamp01(cloud)));
                    pixels[y * size + x] = new Color32(tone, tone, (byte)(tone - 8), (byte)Mathf.RoundToInt(a * 255f));
                }
            }

            return Texture(pixels, size);
        }

        /// <summary>A thin bright ring with a soft trailing edge, for the shockwave.</summary>
        private static Texture2D RingTexture()
        {
            const int size = 256;
            var pixels = new Color32[size * size];
            const int seed = 913;

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float u = (x + 0.5f) / size * 2f - 1f;
                    float v = (y + 0.5f) / size * 2f - 1f;
                    float r = Mathf.Sqrt(u * u + v * v);

                    // A gaussian band around r = 0.8, slightly broken up so it is not a perfect
                    // circle, and cut off before the edge of the texture.
                    float wobble = 0.045f * (Clouds(u * 4f + 3f, v * 4f, seed) - 0.5f) * 2f;
                    float d = (r - 0.8f - wobble) / 0.10f;
                    float a = Mathf.Exp(-0.5f * d * d);
                    a *= Mathf.Clamp01((1f - r) / 0.18f);

                    byte value = (byte)Mathf.RoundToInt(Mathf.Clamp01(a) * 255f);
                    pixels[y * size + x] = new Color32(255, 255, 255, value);
                }
            }

            return Texture(pixels, size);
        }

        private static Texture2D Texture(Color32[] pixels, int size)
        {
            var texture = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.DontUnloadUnusedAsset
            };

            texture.SetPixels32(pixels);
            texture.Apply(false, false);
            return texture;
        }

        /// <summary>Four octaves of smooth value noise, 0 to 1.</summary>
        private static float Clouds(float x, float y, int seed)
        {
            float total = 0f;
            float amplitude = 0.5f;
            float scale = 1f;
            float norm = 0f;

            for (int octave = 0; octave < 4; octave++)
            {
                total += amplitude * Value(x * scale, y * scale, seed + octave * 37);
                norm += amplitude;
                amplitude *= 0.5f;
                scale *= 2.07f;
            }

            return total / norm;
        }

        private static float Value(float x, float y, int seed)
        {
            int x0 = Mathf.FloorToInt(x);
            int y0 = Mathf.FloorToInt(y);
            float fx = x - x0;
            float fy = y - y0;

            fx = fx * fx * (3f - 2f * fx);
            fy = fy * fy * (3f - 2f * fy);

            float a = Hash(x0, y0, seed);
            float b = Hash(x0 + 1, y0, seed);
            float c = Hash(x0, y0 + 1, seed);
            float d = Hash(x0 + 1, y0 + 1, seed);

            return Mathf.Lerp(Mathf.Lerp(a, b, fx), Mathf.Lerp(c, d, fx), fy);
        }

        private static float Hash(int x, int y, int seed)
        {
            unchecked
            {
                uint h = (uint)(x * 374761393 + y * 668265263 + seed * 1013904223);
                h ^= h >> 13;
                h *= 1274126177u;
                h ^= h >> 16;
                return (h & 0xFFFFFF) / 16777216f;
            }
        }

        // ------------------------------------------------------------------ maths

        /// <summary>A stable pseudo-random number for one particle of one blast.</summary>
        private static float Noise(int index, int seed, int salt)
        {
            return Hash(index, salt, seed);
        }

        /// <summary>
        /// A direction on the sphere, biased upwards by <paramref name="up"/> (0 is even, 1 is
        /// straight up), so a blast throws its contents up rather than evenly into the ground.
        /// </summary>
        private static Vector3 Ball(int index, int seed, float up)
        {
            float angle = Noise(index, seed, 61) * 6.2831853f;
            float y = Mathf.Lerp(Noise(index, seed, 62) * 2f - 1f, Noise(index, seed, 63), up);
            y = Mathf.Clamp(y, -1f, 1f);

            float radius = Mathf.Sqrt(Mathf.Max(0f, 1f - y * y));
            return new Vector3(Mathf.Cos(angle) * radius, y, Mathf.Sin(angle) * radius);
        }

        /// <summary>The colour of burning gas as it cools, at 0 white-hot and 1 gone.</summary>
        private static Color Fire(float t, float alpha)
        {
            Color colour;
            if (t < 0.15f)
            {
                colour = Color.Lerp(new Color(1f, 0.99f, 0.93f), new Color(1f, 0.86f, 0.55f), t / 0.15f);
            }
            else if (t < 0.4f)
            {
                colour = Color.Lerp(new Color(1f, 0.86f, 0.55f), new Color(1f, 0.55f, 0.16f), (t - 0.15f) / 0.25f);
            }
            else if (t < 0.75f)
            {
                colour = Color.Lerp(new Color(1f, 0.55f, 0.16f), new Color(0.62f, 0.18f, 0.06f), (t - 0.4f) / 0.35f);
            }
            else
            {
                colour = Color.Lerp(new Color(0.62f, 0.18f, 0.06f), new Color(0.24f, 0.10f, 0.05f), (t - 0.75f) / 0.25f);
            }

            colour.a = alpha;
            return colour;
        }

        /// <summary>0 before <paramref name="start"/>, 1 after <paramref name="end"/>.</summary>
        private static float Over(float value, float start, float end)
        {
            if (end <= start)
            {
                return 1f;
            }

            return Mathf.Clamp01((value - start) / (end - start));
        }

        /// <summary>Fast at first and then slowing: how a blast is thrown out.</summary>
        private static float Ease(float t, float power)
        {
            return 1f - Mathf.Pow(1f - Mathf.Clamp01(t), power);
        }
    }
}
