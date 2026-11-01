using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace MissionGunner
{
    /// <summary>
    /// Feature 12, second half: thermal vision.
    ///
    /// The mod cannot ship a shader - a BepInEx plugin is a DLL, and Unity will not compile shader
    /// source at runtime - so the heat picture is made on the CPU instead. A component on the live
    /// camera copies its finished frame into a small render target in <see cref="OnRenderImage"/>,
    /// reads it back asynchronously, maps every pixel to a grey level, and blits the result back in
    /// place of the frame. Everything drawn after the camera - the game's own HUD and this visor -
    /// is untouched, so the overlay still sits on top of the thermal picture.
    ///
    /// It is black and white, like a thermal sight: cold is black, warm is grey, hot is white.
    ///
    /// The picture is deliberately small (<see cref="ThermalWidth"/> pixels across, 384 by default).
    /// Real thermal sights are low resolution and grainy, and a small buffer is what keeps the CPU
    /// pass to about a millisecond. It is blitted back up with bilinear filtering.
    ///
    /// Every frame is auto-levelled: the darkest and brightest few percent of the frame are found
    /// and the rest is stretched between them before the heat is added. Without that, a night map
    /// and a noon map map to two completely different pictures and one of them is a black screen.
    ///
    /// Reading the frame back is the expensive part, so it is done with <see cref="AsyncGPUReadback"/>
    /// and never waited on: the picture shown is the one that finished, so thermal lags the world by a
    /// frame or two. If the readback is unavailable or errors, it falls back to a blocking read.
    ///
    /// The weapon is drawn by a second camera that renders after the world, so it needs its own pass;
    /// see <see cref="CaptureGun"/> and <see cref="DrawGun"/>.
    /// </summary>
    internal static partial class Visor
    {
        private const int MinThermalWidth = 160;
        private const int MaxThermalWidth = 960;
        private const int MaxHotSpots = 96;

        // Where the luminance half of the picture tops out. A body's heat is added on top of it, so
        // only something hot reaches white. The visible brightness of the world is not its
        // temperature - a sunlit sky is not hot and a shadowed engine is - so the frame only ever
        // sets the cold wash, never the heat.
        private const int ColdCeiling = 120;

        // A weapon in the hands is warm, not hot: this much is added to every pixel of the weapon
        // pass so it reads as carried rather than as part of the cold world.
        private const int GunWarmth = 55;

        // Vignette: the corners of the picture are darkened by this much out of 1024, and never past
        // MinShade, so the palette is never pushed below black.
        private const int VignetteFalloff = 150;
        private const int MinShade = 700;

        /// <summary>A body's heat, in screen space, for the grey pass to add.</summary>
        private struct HotSpot
        {
            internal float X;         // 0 to 1 across the screen, from the left
            internal float Y;         // 0 to 1 up the screen, from the bottom
            internal float RadiusX;   // half the body's width, as a fraction of the screen width
            internal float RadiusY;   // half the body's height, as a fraction of the screen height
            internal float Strength;  // 0 to 1
        }

        private static readonly HotSpot[] HotSpots = new HotSpot[MaxHotSpots];
        private static int _hotSpotCount;

        private static bool _thermal;
        private static Camera _hookedCamera;
        private static VisorThermalCamera _hook;
        private static Camera _hookedGun;
        private static VisorThermalGunCamera _gunHook;

        // The world pass.
        private static RenderTexture _small;
        private static Texture2D _picture;
        private static Texture2D _readback;
        private static Color32[] _pixels;
        private static byte[] _bytes;
        private static byte[] _heat;
        private static int[] _darkX;
        private static int[] _histogram;
        private static int _width;
        private static int _height;

        // The weapon pass. It keeps its own buffers because it runs at a different moment and may be
        // a different size, and its output is composited in OnGUI rather than blitted.
        private static RenderTexture _gunSmall;
        private static Texture2D _gunPicture;
        private static Color32[] _gunPixels;
        private static byte[] _gunBytes;
        private static int _gunWidth;
        private static int _gunHeight;
        private static bool _gunReady;
        private static bool _gunDraw;
        private static bool _gunPending;
        private static bool _gunFallback;

        private static bool _pending;
        private static bool _ready;
        private static bool _fallback;
        private static bool _warned;
        private static uint _noise = 22222u;

        // The auto-level window found on the last world frame, reused by the weapon pass so the two
        // agree about what "dark" and "bright" mean this frame.
        private static int _low = 0;
        private static int _high = 255;

        /// <summary>Thermal vision is switched on and the visor is actually running.</summary>
        internal static bool ThermalOn
        {
            get { return _thermal && On; }
        }

        internal static void ToggleThermal()
        {
            _thermal = !_thermal;

            if (_thermal)
            {
                // Whatever is in the buffers is from the last time thermal was on, possibly a
                // different level. Do not show it for a frame while the first capture is in flight.
                _ready = false;
                _gunReady = false;
            }

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo("visor: thermal " + (_thermal ? "on" : "off"));
            }
        }

        internal static void ResetThermal()
        {
            _thermal = false;
            Detach();
            Release();
            ReleaseGun();
            _hotSpotCount = 0;
        }

        /// <summary>
        /// Keeps the render hooks on whichever cameras the player is looking through, and off when
        /// thermal is off. Runs every frame: the player changes camera on death, in a vehicle and in
        /// photo mode, and a component left on a camera that is no longer rendering would do nothing.
        /// </summary>
        internal static void TickThermal()
        {
            Camera world = null;
            Camera gun = null;

            if (ThermalOn && GameManager.instance != null && LocalPlayer.controller != null)
            {
                world = LocalPlayer.GetCurrentCameraIncludeSpectator();

                var viewmodel = LocalPlayer.controller.fpViewModelCamera;
                if (viewmodel != null && viewmodel.isActiveAndEnabled && viewmodel != world)
                {
                    gun = viewmodel;
                }
            }

            if (world != _hookedCamera)
            {
                Detach();

                if (world != null)
                {
                    _hook = world.GetComponent<VisorThermalCamera>();
                    if (_hook == null)
                    {
                        _hook = world.gameObject.AddComponent<VisorThermalCamera>();
                    }

                    _hookedCamera = world;
                }
            }

            if (gun != _hookedGun)
            {
                DetachGun();

                if (gun != null)
                {
                    _gunHook = gun.GetComponent<VisorThermalGunCamera>();
                    if (_gunHook == null)
                    {
                        _gunHook = gun.gameObject.AddComponent<VisorThermalGunCamera>();
                    }

                    _hookedGun = gun;
                }
            }

            // A weapon seen from outside the body, or no weapon at all: nothing to composite.
            if (gun == null)
            {
                _gunReady = false;
            }
        }

        private static void Detach()
        {
            if (_hook != null)
            {
                UnityEngine.Object.Destroy(_hook);
            }

            _hook = null;
            _hookedCamera = null;
        }

        private static void DetachGun()
        {
            if (_gunHook != null)
            {
                UnityEngine.Object.Destroy(_gunHook);
            }

            _gunHook = null;
            _hookedGun = null;
        }

        /// <summary>
        /// Called from the hook's <see cref="VisorThermalCamera.OnRenderImage"/>. Captures the frame
        /// and puts the last finished heat picture in its place. A null destination is the camera
        /// rendering straight to the screen, which is a normal case and not an error.
        /// </summary>
        internal static void RenderThermal(RenderTexture source, RenderTexture destination)
        {
            if (source == null)
            {
                return;
            }

            if (!ThermalOn)
            {
                Graphics.Blit(source, destination);
                return;
            }

            Capture(source);

            if (_ready && _picture != null)
            {
                Graphics.Blit(_picture, destination);
            }
            else
            {
                Graphics.Blit(source, destination);
            }
        }

        /// <summary>
        /// Called from the weapon camera's hook. The weapon camera is left exactly as it was; its
        /// image is copied out only so the greyscale version of it can be composited over the top in
        /// OnGUI, where alpha blending comes for free. Blitting a half-transparent image here instead
        /// would paint over the world the weapon is drawn on top of.
        /// </summary>
        internal static void RenderThermalGun(RenderTexture source, RenderTexture destination)
        {
            if (source == null)
            {
                return;
            }

            Graphics.Blit(source, destination);

            if (!ThermalOn)
            {
                return;
            }

            CaptureGun(source);
        }

        // ------------------------------------------------------------------ capture

        private static void Capture(RenderTexture source)
        {
            if (!EnsureBuffers())
            {
                return;
            }

            if (_fallback)
            {
                CaptureBlocking(source);
                return;
            }

            if (_pending)
            {
                return;
            }

            Graphics.Blit(source, _small);

            _pending = true;
            try
            {
                AsyncGPUReadback.Request(_small, 0, TextureFormat.RGBA32, OnReadback);
            }
            catch (Exception e)
            {
                _pending = false;
                _fallback = true;
                Warn("asynchronous readback unavailable, falling back to a blocking one: " + e.Message);
            }
        }

        private static void OnReadback(AsyncGPUReadbackRequest request)
        {
            _pending = false;

            // The buffers are released when the scene changes or the resolution does, and a request
            // already in flight still lands afterwards.
            if (_bytes == null || _picture == null)
            {
                return;
            }

            if (request.hasError)
            {
                _fallback = true;
                Warn("the thermal readback failed; using a blocking read instead");
                return;
            }

            var data = request.GetData<byte>();
            if (data.Length < _bytes.Length)
            {
                Warn("the thermal readback returned " + data.Length + " bytes, expected " +
                     _bytes.Length);
                return;
            }

            data.CopyTo(_bytes);
            Finish();
        }

        /// <summary>The slow path: read the small target straight back into a texture and go.</summary>
        private static void CaptureBlocking(RenderTexture source)
        {
            Graphics.Blit(source, _small);

            var previous = RenderTexture.active;
            RenderTexture.active = _small;
            _readback.ReadPixels(new Rect(0f, 0f, _width, _height), 0, 0, false);
            RenderTexture.active = previous;

            // GetPixels32 allocates, which is why this path is only the fallback.
            var pixels = _readback.GetPixels32();
            for (int i = 0; i < pixels.Length; i++)
            {
                var pixel = pixels[i];
                int o = i * 4;
                _bytes[o] = pixel.r;
                _bytes[o + 1] = pixel.g;
                _bytes[o + 2] = pixel.b;
                _bytes[o + 3] = pixel.a;
            }

            Finish();
        }

        private static void Finish()
        {
            RepaintWorld();

            _picture.SetPixels32(_pixels);
            _picture.Apply(false, false);
            _ready = true;
        }

        private static void CaptureGun(RenderTexture source)
        {
            if (!EnsureGunBuffers(source))
            {
                return;
            }

            if (_gunFallback || _gunPending)
            {
                return;
            }

            Graphics.Blit(source, _gunSmall);

            _gunPending = true;
            try
            {
                AsyncGPUReadback.Request(_gunSmall, 0, TextureFormat.RGBA32, OnGunReadback);
            }
            catch (Exception e)
            {
                _gunPending = false;
                _gunFallback = true;
                Warn("weapon readback unavailable: " + e.Message);
            }
        }

        private static void OnGunReadback(AsyncGPUReadbackRequest request)
        {
            _gunPending = false;

            if (_gunBytes == null || _gunPicture == null)
            {
                return;
            }

            if (request.hasError)
            {
                _gunFallback = true;
                Warn("the weapon readback failed; the weapon stays in ordinary colours");
                return;
            }

            var data = request.GetData<byte>();
            if (data.Length < _gunBytes.Length)
            {
                return;
            }

            data.CopyTo(_gunBytes);
            FinishGun();
        }

        private static void FinishGun()
        {
            _gunDraw = RepaintGun();

            _gunPicture.SetPixels32(_gunPixels);
            _gunPicture.Apply(false, false);
            _gunReady = _gunDraw;
        }

        // ------------------------------------------------------------------ the grey pass

        /// <summary>
        /// Turns the captured frame into a black-and-white heat picture. The frame is auto-levelled
        /// first, then its luminance sets the cold wash, a body's heat is added where the visor knows
        /// one is, and the total is darkened at the edges and grained.
        /// </summary>
        private static void RepaintWorld()
        {
            byte[] source = _bytes;
            byte[] heat = _heat;
            Color32[] output = _pixels;
            int[] darkX = _darkX;

            Level(source, _width * _height);
            BuildHeat();

            int width = _width;
            int height = _height;
            float gain = Mathf.Max(ThermalGain, 0.1f);

            for (int y = 0, i = 0; y < height; y++)
            {
                float ny = (y + 0.5f) / height * 2f - 1f;
                int darkY = Mathf.RoundToInt(ny * ny * VignetteFalloff);

                for (int x = 0; x < width; x++, i++)
                {
                    int o = i << 2;
                    int luminance = (source[o] * 54 + source[o + 1] * 183 + source[o + 2] * 19) >> 8;

                    int level = Stretch(luminance) * ColdCeiling / 255;
                    level = Mathf.RoundToInt(level * gain) + heat[i];

                    int shade = 1024 - darkX[x] - darkY;
                    if (shade < MinShade)
                    {
                        shade = MinShade;
                    }

                    int value = (level * shade) >> 10;
                    value = Grain(value);
                    output[i] = new Color32((byte)value, (byte)value, (byte)value, 255);
                }
            }
        }

        /// <summary>
        /// The same mapping for the weapon, keeping the source alpha so the weapon can be composited
        /// over the world rather than over the whole screen.
        ///
        /// Returns false when the image cannot be composited safely: a weapon camera that renders on
        /// a solid background would paint over the world if it were drawn, so a frame that is both
        /// nearly opaque and nearly black is treated as one and left alone.
        /// </summary>
        private static bool RepaintGun()
        {
            byte[] source = _gunBytes;
            Color32[] output = _gunPixels;

            int width = _gunWidth;
            int height = _gunHeight;
            int count = width * height;
            if (count <= 0)
            {
                return false;
            }

            int opaque = 0;
            long sum = 0;

            for (int i = 0; i < count; i++)
            {
                int o = i << 2;
                sum += (source[o] * 54 + source[o + 1] * 183 + source[o + 2] * 19) >> 8;
                if (source[o + 3] >= 128)
                {
                    opaque++;
                }
            }

            float coverage = opaque / (float)count;
            int mean = (int)(sum / count);

            // A weapon camera either renders the weapon on a transparent background (the usual
            // case) or on top of the world it has already been composited into. Anything else is a
            // camera we cannot read, and guessing would black the screen out.
            bool transparent = coverage < 0.9f;
            if (!transparent && mean < 8)
            {
                Warn("the weapon camera renders on a black background; leaving the weapon as it is");
                return false;
            }

            float gain = Mathf.Max(ThermalGain, 0.1f);

            for (int i = 0; i < count; i++)
            {
                int o = i << 2;
                int luminance = (source[o] * 54 + source[o + 1] * 183 + source[o + 2] * 19) >> 8;

                int level = Stretch(luminance) * ColdCeiling / 255;
                level = Mathf.RoundToInt(level * gain) + GunWarmth;

                int value = Grain(level);
                byte alpha = transparent ? source[o + 3] : (byte)255;
                output[i] = new Color32((byte)value, (byte)value, (byte)value, alpha);
            }

            return true;
        }

        /// <summary>
        /// Finds the darkest and brightest 2% of the frame and stretches the rest between them, so a
        /// night map and a noon map both come out readable. The window is widened when the frame is
        /// nearly flat, or the grain would be amplified into noise.
        /// </summary>
        private static void Level(byte[] source, int count)
        {
            if (count <= 0 || _histogram == null)
            {
                return;
            }

            Array.Clear(_histogram, 0, _histogram.Length);

            for (int i = 0; i < count; i++)
            {
                int o = i << 2;
                int luminance = (source[o] * 54 + source[o + 1] * 183 + source[o + 2] * 19) >> 8;
                _histogram[luminance]++;
            }

            int lowTarget = count / 50;
            int highTarget = count - count / 50;

            int running = 0;
            int low = 0;
            int high = 255;

            for (int i = 0; i < 256; i++)
            {
                running += _histogram[i];
                if (running >= lowTarget)
                {
                    low = i;
                    break;
                }
            }

            running = 0;
            for (int i = 0; i < 256; i++)
            {
                running += _histogram[i];
                if (running >= highTarget)
                {
                    high = i;
                    break;
                }
            }

            // A flat frame (fog, a night sky) has almost no range; stretching it would turn grain
            // into static. Keep a floor on the width instead.
            if (high - low < 48)
            {
                int middle = (high + low) / 2;
                low = Mathf.Clamp(middle - 24, 0, 255);
                high = Mathf.Clamp(middle + 24, 1, 255);
            }

            _low = low;
            _high = high;
        }

        /// <summary>Maps a luminance to 0-255 across the auto-level window.</summary>
        private static int Stretch(int luminance)
        {
            int span = _high - _low;
            if (span <= 0)
            {
                return luminance;
            }

            int value = (luminance - _low) * 255 / span;
            return Mathf.Clamp(value, 0, 255);
        }

        /// <summary>A little sensor noise, so a flat wall does not look like a flat wall.</summary>
        private static int Grain(int value)
        {
            _noise = _noise * 1664525u + 1013904223u;
            value += (int)((_noise >> 26) & 15u) - 8;
            return Mathf.Clamp(value, 0, 255);
        }

        /// <summary>
        /// Rasterises each body's heat into the boost buffer once, so the grey pass only ever adds
        /// one number per pixel. The spots come from the same actors the markers draw.
        /// </summary>
        private static void BuildHeat()
        {
            Array.Clear(_heat, 0, _heat.Length);
            if (_hotSpotCount == 0)
            {
                return;
            }

            for (int s = 0; s < _hotSpotCount; s++)
            {
                var spot = HotSpots[s];

                int radiusX = Mathf.RoundToInt(spot.RadiusX * _width);
                int radiusY = Mathf.RoundToInt(spot.RadiusY * _height);
                if (radiusX < 1)
                {
                    radiusX = 1;
                }

                if (radiusY < 1)
                {
                    radiusY = 1;
                }

                int centreX = Mathf.RoundToInt(spot.X * _width);
                int centreY = Mathf.RoundToInt(spot.Y * _height);

                int top = Mathf.Max(centreY - radiusY, 0);
                int bottom = Mathf.Min(centreY + radiusY, _height - 1);
                int left = Mathf.Max(centreX - radiusX, 0);
                int right = Mathf.Min(centreX + radiusX, _width - 1);

                int peak = Mathf.RoundToInt(Mathf.Clamp01(spot.Strength) * 255f);

                // The body is an upright ellipse, not a disc: a person is taller than they are wide,
                // and a round blob reads as a lamp rather than a man. Both offsets are normalised to
                // 0-1024 against their own radius, so the two axes can be compared without a square
                // root; the test is then dx*dx + dy*dy <= 1024*1024.
                const int Unit = 1024;
                const int Limit = Unit * Unit;

                // The inner 45% of the radius is still the hot core: 45% squared, by area.
                const int CoreLimit = Limit * 45 * 45 / 10000;

                for (int y = top; y <= bottom; y++)
                {
                    long dy = (long)(y - centreY) * Unit / radiusY;
                    long dySquared = dy * dy;
                    if (dySquared > Limit)
                    {
                        continue;
                    }

                    int row = y * _width;

                    for (int x = left; x <= right; x++)
                    {
                        long dx = (long)(x - centreX) * Unit / radiusX;
                        long distanceSquared = dx * dx + dySquared;
                        if (distanceSquared > Limit)
                        {
                            continue;
                        }

                        // A body is not a point source: a real thermal sight shows a fairly even hot
                        // core with soft edges, not a gradient from a bright middle. Anything inside
                        // the core is at full strength, and only the rim falls away.
                        int value = distanceSquared <= CoreLimit
                            ? peak
                            : peak - (int)((long)peak * (distanceSquared - CoreLimit) /
                                           (Limit - CoreLimit));

                        int index = row + x;
                        int total = _heat[index] + value;
                        _heat[index] = total > 255 ? (byte)255 : (byte)total;
                    }
                }
            }
        }

        /// <summary>
        /// Collects where the bodies are, in screen space, for <see cref="BuildHeat"/>. Called from
        /// the same refresh as the markers, so it costs nothing per frame.
        /// </summary>
        private static void ClearHotSpots()
        {
            _hotSpotCount = 0;
        }

        private static void CollectHotSpots(Camera camera)
        {
            Vector3 eye = camera.transform.position;
            float halfHeight = Screen.height * 0.5f;

            CollectHotSpots(camera, eye, halfHeight, Spotted, 0.62f);
            CollectHotSpots(camera, eye, halfHeight, Team, 0.4f);
        }

        private static void CollectHotSpots(Camera camera, Vector3 eye, float halfHeight,
                                            System.Collections.Generic.List<Actor> actors,
                                            float strength)
        {
            float tangent = Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad);

            for (int i = 0; i < actors.Count && _hotSpotCount < MaxHotSpots; i++)
            {
                var actor = actors[i];
                if (actor == null || actor.dead)
                {
                    continue;
                }

                Vector3 at = actor.CenterPosition();
                Vector3 point = camera.WorldToScreenPoint(at);
                if (point.z <= 0.01f)
                {
                    continue;
                }

                float distance = Vector3.Distance(eye, at);
                float perMetre = halfHeight / (tangent * Mathf.Max(distance, 1f));

                // A standing man is about 1.8 m tall and 0.6 m across. A crew in a vehicle reads as
                // one wider, hotter mass, which is also how a vehicle looks through a thermal sight.
                bool seated = actor.IsSeated();
                float halfWide = seated ? 1.3f : 0.32f;
                float halfTall = seated ? 1.1f : 0.95f;

                HotSpots[_hotSpotCount] = new HotSpot
                {
                    X = Mathf.Clamp01(point.x / Screen.width),
                    Y = Mathf.Clamp01(point.y / Screen.height),
                    RadiusX = Mathf.Clamp(perMetre * halfWide / Screen.width, 0.004f, 0.5f),
                    RadiusY = Mathf.Clamp(perMetre * halfTall / Screen.height, 0.006f, 0.5f),
                    Strength = strength
                };
                _hotSpotCount++;
            }
        }

        // ------------------------------------------------------------------ the weapon overlay

        /// <summary>
        /// Draws the greyscale weapon over the screen. Called first in <see cref="Visor.Draw"/>, so
        /// the visor's own markers still land on top of it. IMGUI blends by alpha, which is what
        /// makes this work: the weapon's own pixels are opaque and its background is not.
        /// </summary>
        internal static void DrawGun()
        {
            if (!ThermalOn || !_gunReady || _gunPicture == null)
            {
                return;
            }

            var previous = GUI.color;
            GUI.color = Color.white;
            GUI.DrawTexture(new Rect(0f, 0f, Screen.width, Screen.height), _gunPicture,
                            ScaleMode.StretchToFill, true);
            GUI.color = previous;
        }

        // ------------------------------------------------------------------ buffers

        private static bool EnsureBuffers()
        {
            if (Screen.width <= 0 || Screen.height <= 0)
            {
                return false;
            }

            int width = Mathf.Clamp(ThermalWidth.Value, MinThermalWidth, MaxThermalWidth);
            int height = Mathf.Clamp(Mathf.RoundToInt(width * (float)Screen.height / Screen.width),
                                     64, MaxThermalWidth);

            if (_picture != null && _width == width && _height == height)
            {
                return true;
            }

            Release();

            _width = width;
            _height = height;

            _small = new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32,
                                       RenderTextureReadWrite.sRGB);
            _small.filterMode = FilterMode.Bilinear;
            _small.wrapMode = TextureWrapMode.Clamp;
            _small.Create();

            _picture = new Texture2D(width, height, TextureFormat.RGBA32, false);
            _picture.filterMode = FilterMode.Bilinear;
            _picture.wrapMode = TextureWrapMode.Clamp;
            _picture.hideFlags = HideFlags.DontUnloadUnusedAsset;

            _readback = new Texture2D(width, height, TextureFormat.RGBA32, false);
            _readback.hideFlags = HideFlags.DontUnloadUnusedAsset;

            _pixels = new Color32[width * height];
            _bytes = new byte[width * height * 4];
            _heat = new byte[width * height];
            _darkX = new int[width];
            _histogram = new int[256];

            for (int x = 0; x < width; x++)
            {
                float nx = (x + 0.5f) / width * 2f - 1f;
                _darkX[x] = Mathf.RoundToInt(nx * nx * VignetteFalloff);
            }

            _pending = false;
            _ready = false;
            return true;
        }

        private static bool EnsureGunBuffers(RenderTexture source)
        {
            int width = Mathf.Clamp(ThermalWidth.Value, MinThermalWidth, MaxThermalWidth);
            int height = Mathf.Clamp(Mathf.RoundToInt(width * (float)source.height / source.width),
                                     64, MaxThermalWidth);

            if (_gunPicture != null && _gunWidth == width && _gunHeight == height)
            {
                return true;
            }

            ReleaseGun();

            _gunWidth = width;
            _gunHeight = height;

            _gunSmall = new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32,
                                          RenderTextureReadWrite.sRGB);
            _gunSmall.filterMode = FilterMode.Bilinear;
            _gunSmall.wrapMode = TextureWrapMode.Clamp;
            _gunSmall.Create();

            _gunPicture = new Texture2D(width, height, TextureFormat.RGBA32, false);
            _gunPicture.filterMode = FilterMode.Bilinear;
            _gunPicture.wrapMode = TextureWrapMode.Clamp;
            _gunPicture.hideFlags = HideFlags.DontUnloadUnusedAsset;

            _gunPixels = new Color32[width * height];
            _gunBytes = new byte[width * height * 4];

            _gunPending = false;
            _gunReady = false;
            return true;
        }

        private static void Release()
        {
            _ready = false;
            _pending = false;
            _width = 0;
            _height = 0;

            if (_small != null)
            {
                _small.Release();
                UnityEngine.Object.Destroy(_small);
                _small = null;
            }

            if (_picture != null)
            {
                UnityEngine.Object.Destroy(_picture);
                _picture = null;
            }

            if (_readback != null)
            {
                UnityEngine.Object.Destroy(_readback);
                _readback = null;
            }

            _pixels = null;
            _bytes = null;
            _heat = null;
            _darkX = null;
            _histogram = null;
        }

        private static void ReleaseGun()
        {
            _gunReady = false;
            _gunPending = false;
            _gunWidth = 0;
            _gunHeight = 0;

            if (_gunSmall != null)
            {
                _gunSmall.Release();
                UnityEngine.Object.Destroy(_gunSmall);
                _gunSmall = null;
            }

            if (_gunPicture != null)
            {
                UnityEngine.Object.Destroy(_gunPicture);
                _gunPicture = null;
            }

            _gunPixels = null;
            _gunBytes = null;
        }

        private static void Warn(string message)
        {
            if (_warned)
            {
                return;
            }

            _warned = true;
            MissionGunnerPlugin.Log.LogWarning("visor: " + message);
        }
    }

    /// <summary>
    /// The thermal hook itself. It exists only while thermal vision is on, so the ordinary render
    /// path is untouched the rest of the time.
    /// </summary>
    internal sealed class VisorThermalCamera : MonoBehaviour
    {
        private void OnRenderImage(RenderTexture source, RenderTexture destination)
        {
            Visor.RenderThermal(source, destination);
        }
    }

    /// <summary>
    /// The weapon camera's hook. It never changes what the weapon camera renders; it only copies the
    /// image out, so the greyscale version can be laid over the screen afterwards.
    /// </summary>
    internal sealed class VisorThermalGunCamera : MonoBehaviour
    {
        private void OnRenderImage(RenderTexture source, RenderTexture destination)
        {
            Visor.RenderThermalGun(source, destination);
        }
    }
}
