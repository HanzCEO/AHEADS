using System;
using UnityEngine;

namespace MissionGunner
{
    internal static partial class Lltb
    {
        private static Texture2D[] _menuIcons;
        private static Texture2D _menuWheel;
        private static Texture2D _menuHighlight;

        private static void EnsureMenuTextures()
        {
            if (_menuWheel != null) { return; }

            const int wheelSize = 512;
            var wheel = new MenuTexture(wheelSize);
            for (int i = 0; i < MenuActions.Length; i++)
            {
                float angle = i * MenuSectorAngle;
                wheel.Wedge(angle, MenuHalfGap, MenuInnerRadius, MenuOuterRadius, TacticalOverlay.Glass);
                wheel.Wedge(angle, MenuHalfGap + 0.007f, MenuOuterRadius - 0.006f, MenuOuterRadius,
                    TacticalOverlay.Hairline);
            }
            wheel.Disk(Vector2.zero, 0.399f, new Color32(17, 23, 26, 178));
            wheel.RadialFade(0.70f);

            // The native overlay rotates a single polygonal texture to the active wedge.
            var highlight = new MenuTexture(wheelSize);
            highlight.Wedge(0f, MenuHalfGap, MenuInnerRadius, MenuOuterRadius, new Color32(157, 103, 64, 138));
            highlight.Wedge(0f, MenuHalfGap + 0.006f, MenuOuterRadius - 0.011f, MenuOuterRadius,
                TacticalOverlay.Accent);
            highlight.RadialFade(0.30f);

            _menuIcons = new Texture2D[DefaultMenuActions.Length];
            for (int i = 0; i < _menuIcons.Length; i++) { _menuIcons[i] = BuildMenuIcon((MenuAction)i); }
            _menuHighlight = highlight.Bake();
            _menuWheel = wheel.Bake();
        }

        private static Vector2 WheelDirection(float angle)
        {
            float radians = angle * Mathf.Deg2Rad;
            return new Vector2(Mathf.Sin(radians), Mathf.Cos(radians));
        }

        private static float WedgeInsetAngle(float radius, float halfGap)
        {
            // Both corners sit the same perpendicular distance from the sector boundary.
            return Mathf.Asin(halfGap / radius) * Mathf.Rad2Deg;
        }

        private static Texture2D BuildMenuIcon(MenuAction action)
        {
            var icon = new MenuTexture(64);
            switch (action)
            {
                case MenuAction.Cover:
                    icon.Stroke(new Vector2(-0.60f, 0.52f), new Vector2(0f, 0.73f), new Vector2(0.60f, 0.52f),
                        new Vector2(0.53f, -0.14f), new Vector2(0.34f, -0.43f), new Vector2(0f, -0.68f),
                        new Vector2(-0.34f, -0.43f), new Vector2(-0.53f, -0.14f), new Vector2(-0.60f, 0.52f));
                    icon.Stroke(new Vector2(-0.24f, -0.02f), new Vector2(0f, 0.21f), new Vector2(0.24f, -0.02f));
                    break;
                case MenuAction.Support:
                    icon.Stroke(new Vector2(-0.64f, 0.15f), new Vector2(0.64f, 0.15f));
                    icon.Stroke(new Vector2(-0.39f, 0.15f), new Vector2(-0.39f, 0.43f), new Vector2(0.34f, 0.43f));
                    icon.Stroke(new Vector2(-0.42f, -0.48f), new Vector2(0f, 0.15f), new Vector2(0.42f, -0.48f));
                    break;
                case MenuAction.Break:
                    icon.Stroke(new Vector2(-0.19f, 0.54f), new Vector2(-0.69f, 0.04f), new Vector2(-0.19f, -0.46f));
                    icon.Stroke(new Vector2(-0.69f, 0.04f), new Vector2(0.45f, 0.04f));
                    icon.Stroke(new Vector2(0.37f, 0.51f), new Vector2(0.68f, 0.51f));
                    icon.Stroke(new Vector2(0.37f, -0.43f), new Vector2(0.68f, -0.43f));
                    break;
                case MenuAction.Regroup:
                    icon.Stroke(new Vector2(-0.63f, 0.35f), new Vector2(-0.28f, 0f), new Vector2(-0.63f, -0.35f));
                    icon.Stroke(new Vector2(0.63f, 0.35f), new Vector2(0.28f, 0f), new Vector2(0.63f, -0.35f));
                    icon.Disk(Vector2.zero, 0.12f, Color.white);
                    break;
                case MenuAction.HoldHere:
                    icon.Stroke(new Vector2(-0.65f, 0.28f), new Vector2(-0.28f, 0.65f), new Vector2(0.28f, 0.65f),
                        new Vector2(0.65f, 0.28f), new Vector2(0.65f, -0.28f), new Vector2(0.28f, -0.65f),
                        new Vector2(-0.28f, -0.65f), new Vector2(-0.65f, -0.28f), new Vector2(-0.65f, 0.28f));
                    icon.Stroke(new Vector2(-0.15f, -0.21f), new Vector2(-0.15f, 0.21f));
                    icon.Stroke(new Vector2(0.15f, -0.21f), new Vector2(0.15f, 0.21f));
                    break;
                case MenuAction.HoldThere:
                    icon.Stroke(new Vector2(0f, -0.69f), new Vector2(-0.48f, -0.03f), new Vector2(-0.49f, 0.35f),
                        new Vector2(-0.31f, 0.59f), new Vector2(0f, 0.70f), new Vector2(0.31f, 0.59f),
                        new Vector2(0.49f, 0.35f), new Vector2(0.48f, -0.03f), new Vector2(0f, -0.69f));
                    icon.Disk(new Vector2(0f, 0.24f), 0.14f, Color.white);
                    break;
            }
            return icon.Bake();
        }

        /// <summary>Scan-converts polygon layers at twice the output resolution for smooth edges.</summary>
        private sealed class MenuTexture
        {
            private readonly int _size;
            private readonly int _sampleSize;
            private readonly Color32[] _samples;

            internal MenuTexture(int size)
            {
                _size = size;
                _sampleSize = size * 2;
                _samples = new Color32[_sampleSize * _sampleSize];
            }

            internal void Disk(Vector2 center, float radius, Color32 color)
            {
                var points = new Vector2[64];
                for (int i = 0; i < points.Length; i++)
                {
                    points[i] = center + WheelDirection(360f * i / points.Length) * radius;
                }
                Fill(points, color);
            }

            internal void Wedge(float angle, float halfGap, float inner, float outer, Color32 color)
            {
                const int steps = 12;
                var points = new Vector2[(steps + 1) * 2];
                float innerSweep = MenuSectorAngle * 0.5f - WedgeInsetAngle(inner, halfGap);
                float outerSweep = MenuSectorAngle * 0.5f - WedgeInsetAngle(outer, halfGap);
                for (int i = 0; i <= steps; i++)
                {
                    float progress = (float)i / steps;
                    points[i] = WheelDirection(angle + Mathf.Lerp(-outerSweep, outerSweep, progress)) * outer;
                    points[points.Length - 1 - i] = WheelDirection(angle + Mathf.Lerp(-innerSweep, innerSweep, progress)) * inner;
                }
                Fill(points, color);
            }

            internal void Stroke(params Vector2[] points)
            {
                const float halfWidth = 0.052f;
                for (int i = 1; i < points.Length; i++)
                {
                    Vector2 from = points[i - 1];
                    Vector2 to = points[i];
                    Vector2 along = (to - from).normalized;
                    Vector2 normal = new Vector2(-along.y, along.x) * halfWidth;
                    Fill(new[] { from + normal, to + normal, to - normal, from - normal }, Color.white);
                    Disk(from, halfWidth, Color.white);
                }
                Disk(points[points.Length - 1], halfWidth, Color.white);
            }

            internal void RadialFade(float innerAlpha)
            {
                for (int y = 0; y < _sampleSize; y++)
                {
                    float dy = (y + 0.5f) * 2f / _sampleSize - 1f;
                    for (int x = 0; x < _sampleSize; x++)
                    {
                        int i = y * _sampleSize + x;
                        var pixel = _samples[i];
                        if (pixel.a == 0) { continue; }
                        float dx = (x + 0.5f) * 2f / _sampleSize - 1f;
                        float squaredRadius = dx * dx + dy * dy;
                        if (squaredRadius < MenuInnerRadius * MenuInnerRadius) { continue; }
                        float t = Mathf.InverseLerp(MenuInnerRadius, MenuOuterRadius, Mathf.Sqrt(squaredRadius));
                        pixel.a = (byte)Mathf.RoundToInt(pixel.a * Mathf.Lerp(innerAlpha, 1f, t));
                        _samples[i] = pixel;
                    }
                }
            }

            private void Fill(Vector2[] points, Color32 color)
            {
                float low = 1f;
                float high = -1f;
                foreach (var point in points)
                {
                    low = Mathf.Min(low, point.y);
                    high = Mathf.Max(high, point.y);
                }

                // Pair successive edge crossings so the same filler handles the concave wedges.
                var crossings = new float[points.Length];
                for (int row = SampleEdge(low); row < SampleEdge(high); row++)
                {
                    float y = (row + 0.5f) * 2f / _sampleSize - 1f;
                    int count = 0;
                    for (int i = 0, previous = points.Length - 1; i < points.Length; previous = i++)
                    {
                        Vector2 a = points[previous];
                        Vector2 b = points[i];
                        if ((a.y > y) == (b.y > y)) { continue; }
                        crossings[count++] = a.x + (b.x - a.x) * (y - a.y) / (b.y - a.y);
                    }
                    Array.Sort(crossings, 0, count);
                    for (int i = 0; i + 1 < count; i += 2)
                    {
                        int end = SampleEdge(crossings[i + 1]);
                        for (int x = SampleEdge(crossings[i]); x < end; x++)
                        {
                            _samples[row * _sampleSize + x] = color;
                        }
                    }
                }
            }

            private int SampleEdge(float edge)
            {
                return Mathf.Clamp(Mathf.CeilToInt((edge + 1f) * _sampleSize * 0.5f - 0.5f), 0, _sampleSize);
            }

            internal Texture2D Bake()
            {
                var pixels = new Color32[_size * _size];
                for (int y = 0; y < _size; y++)
                {
                    for (int x = 0; x < _size; x++)
                    {
                        int i = y * 2 * _sampleSize + x * 2;
                        Color32 a = _samples[i];
                        Color32 b = _samples[i + 1];
                        Color32 c = _samples[i + _sampleSize];
                        Color32 d = _samples[i + _sampleSize + 1];
                        int alpha = a.a + b.a + c.a + d.a;
                        if (alpha == 0) { continue; }

                        // Average in premultiplied space so transparent samples do not darken the edge.
                        pixels[y * _size + x] = new Color32(
                            (byte)((a.r * a.a + b.r * b.a + c.r * c.a + d.r * d.a) / alpha),
                            (byte)((a.g * a.a + b.g * b.a + c.g * c.a + d.g * d.a) / alpha),
                            (byte)((a.b * a.a + b.b * b.a + c.b * c.a + d.b * d.a) / alpha),
                            (byte)((alpha + 2) / 4));
                    }
                }

                var texture = new Texture2D(_size, _size, TextureFormat.RGBA32, false)
                {
                    hideFlags = HideFlags.HideAndDontSave,
                    filterMode = FilterMode.Bilinear,
                    wrapMode = TextureWrapMode.Clamp
                };
                texture.SetPixels32(pixels);
                texture.Apply(false, true);
                return texture;
            }
        }
    }
}
