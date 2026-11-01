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
    /// reads it back asynchronously, and maps every pixel through a heat palette; the result is
    /// blitted back in place of the frame. Everything drawn after the camera - the game's own HUD and
    /// this visor - is untouched, so the overlay still sits on top of the thermal picture.
    ///
    /// The picture is deliberately small (<see cref="ThermalWidth"/> pixels across, 384 by default).
    /// Real thermal sights are low resolution and grainy, and a small buffer is what keeps the CPU
    /// pass to about a millisecond. It is blitted back up with bilinear filtering.
    ///
    /// Reading the frame back is the expensive part, so it is done with <see cref="AsyncGPUReadback"/>
    /// and never waited on: the picture shown is the one that finished, so thermal lags the world by a
    /// frame or two. If the readback is unavailable or errors, it falls back to a blocking read.
    /// </summary>
    internal static partial class Visor
    {
        private const int MinThermalWidth = 160;
        private const int MaxThermalWidth = 960;
        private const int MaxHotSpots = 96;

        // Where the luminance half of the picture tops out: the palette's cold end. A body's heat is
        // added on top of it, so only something hot reaches the warm half. The visible brightness of
        // the world is not its temperature - a sunlit sky is not hot and a shadowed engine is - so
        // the frame only ever sets the cold wash, never the heat.
        private const int ColdCeiling = 95;

        // Vignette: the corners of the picture are darkened by this much out of 1024, and never past
        // MinShade, so the palette is never pushed below its darkest entry.
        private const int VignetteFalloff = 150;
        private const int MinShade = 700;

        /// <summary>A body's heat, in screen space, for the palette pass to add.</summary>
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

        private static RenderTexture _small;
        private static Texture2D _picture;
        private static Texture2D _readback;
        private static Color32[] _pixels;
        private static byte[] _bytes;
        private static byte[] _heat;
        private static int[] _darkX;
        private static Color32[] _palette;
        private static byte[] _curve;
        private static int _width;
        private static int _height;

        private static bool _pending;
        private static bool _ready;
        private static bool _fallback;
        private static bool _warned;
        private static uint _noise = 22222u;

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
                // Whatever is in _picture is from the last time thermal was on, possibly a different
                // level. Do not show it for a frame while the first capture of this one is in flight.
                _ready = false;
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
            _hotSpotCount = 0;
        }

        /// <summary>
        /// Keeps the render hook on whichever camera the player is looking through, and off when
        /// thermal is off. Runs every frame: the player changes camera on death, in a vehicle and in
        /// photo mode, and a component left on a camera that is no longer rendering would do nothing.
        /// </summary>
        internal static void TickThermal()
        {
            Camera camera = null;
            if (ThermalOn && GameManager.instance != null && LocalPlayer.controller != null)
            {
                camera = LocalPlayer.GetCurrentCameraIncludeSpectator();
            }

            if (camera == _hookedCamera && _hook != null)
            {
                return;
            }

            Detach();

            if (camera == null)
            {
                return;
            }

            _hook = camera.GetComponent<VisorThermalCamera>();
            if (_hook == null)
            {
                _hook = camera.gameObject.AddComponent<VisorThermalCamera>();
            }

            _hookedCamera = camera;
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
            Repaint();

            _picture.SetPixels32(_pixels);
            _picture.Apply(false, false);
            _ready = true;
        }

        // ------------------------------------------------------------------ the palette pass

        /// <summary>
        /// Turns the captured frame into a heat picture. Luminance becomes the cold wash of the
        /// picture, a body's heat is added where the visor knows one is, and the total is put through
        /// a contrast curve and the palette. Everything is integer work over preallocated buffers, so
        /// a pass costs no allocations and no square roots.
        ///
        /// The luminance half is kept inside the palette's cold end (<see cref="ColdCeiling"/>)
        /// rather than spanning the whole palette. Without that, a bright sky or a sunlit wall maps
        /// to white and a man in front of it disappears; a thermal sight shows a cool world and hot
        /// bodies, and that is the contrast this reproduces.
        /// </summary>
        private static void Repaint()
        {
            byte[] source = _bytes;
            byte[] heat = _heat;
            Color32[] output = _pixels;
            Color32[] palette = _palette;
            byte[] curve = _curve;
            int[] darkX = _darkX;

            BuildCurve();
            BuildHeat();

            int width = _width;
            int height = _height;

            for (int y = 0, i = 0; y < height; y++)
            {
                float ny = (y + 0.5f) / height * 2f - 1f;
                int darkY = Mathf.RoundToInt(ny * ny * VignetteFalloff);

                for (int x = 0; x < width; x++, i++)
                {
                    int o = i << 2;

                    // 0.21, 0.72, 0.07: how bright the frame is, which is all a heat picture can
                    // be made from without a shader.
                    int luminance = (source[o] * 54 + source[o + 1] * 183 + source[o + 2] * 19) >> 8;

                    int level = (curve[luminance] * ColdCeiling >> 8) + heat[i];
                    if (level > 255)
                    {
                        level = 255;
                    }

                    int shade = 1024 - darkX[x] - darkY;
                    if (shade < MinShade)
                    {
                        shade = MinShade;
                    }

                    int index = (level * shade) >> 10;

                    _noise = _noise * 1664525u + 1013904223u;
                    index += (int)((_noise >> 26) & 15u) - 8;
                    if (index < 0)
                    {
                        index = 0;
                    }
                    else if (index > 255)
                    {
                        index = 255;
                    }

                    output[i] = palette[index];
                }
            }
        }

        /// <summary>Heat to level, with the gain and contrast the mutator asks for.</summary>
        private static void BuildCurve()
        {
            float gain = Mathf.Max(ThermalGain, 0.1f);
            const float contrast = 1.35f;

            for (int i = 0; i < 256; i++)
            {
                float value = Mathf.Clamp01(i / 255f * gain);
                value = Mathf.Clamp01((value - 0.5f) * contrast + 0.5f);
                _curve[i] = (byte)Mathf.RoundToInt(value * 255f);
            }
        }

        /// <summary>
        /// Rasterises each body's heat into the boost buffer once, so the palette pass only ever adds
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
                        // the core is at full strength, and only the rim falls away. The core is the
                        // inner 45% of the radius, so it is 45% squared of the way out by area.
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
        /// Forgets where the bodies were. Called at the top of each refresh, so a frame where thermal
        /// has just been switched off does not keep the last set of spots.
        /// </summary>
        private static void ClearHotSpots()
        {
            _hotSpotCount = 0;
        }

        /// <summary>
        /// Collects where the bodies are, in screen space, for <see cref="BuildHeat"/>. Called from
        /// the same refresh as the markers, so it costs nothing per frame.
        /// </summary>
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

        /// <summary>The heat palette: cold is black, then ironbow, then white-hot.</summary>
        private static readonly Color32[] Stops =
        {
            new Color32(3, 3, 7, 255),
            new Color32(12, 9, 30, 255),
            new Color32(44, 15, 60, 255),
            new Color32(90, 19, 56, 255),
            new Color32(144, 31, 30, 255),
            new Color32(194, 67, 18, 255),
            new Color32(231, 125, 24, 255),
            new Color32(250, 185, 56, 255),
            new Color32(255, 231, 139, 255),
            new Color32(255, 255, 246, 255)
        };

        private static Color32[] BuildPalette()
        {
            var palette = new Color32[256];
            int last = Stops.Length - 1;

            for (int i = 0; i < 256; i++)
            {
                float position = i / 255f * last;
                int lower = Mathf.Clamp(Mathf.FloorToInt(position), 0, last - 1);
                float t = position - lower;
                palette[i] = Color32.Lerp(Stops[lower], Stops[lower + 1], t);
            }

            return palette;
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
            _curve = new byte[256];
            _palette = BuildPalette();

            for (int x = 0; x < width; x++)
            {
                float nx = (x + 0.5f) / width * 2f - 1f;
                _darkX[x] = Mathf.RoundToInt(nx * nx * VignetteFalloff);
            }

            _pending = false;
            _ready = false;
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
            _curve = null;
            _palette = null;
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
}
