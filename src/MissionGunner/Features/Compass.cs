using System;
using BepInEx.Configuration;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Feature 6: a compass bearing strip at the top centre of the screen.
    ///
    /// The strip is deliberately actor-driven rather than camera-driven. <see cref="Track"/> can
    /// point it at any <see cref="Actor"/>, and the needle follows that actor's body facing. That
    /// keeps the readout useful for other features: the squad callouts in feature 7 speak in the
    /// same world bearings, and the strip can follow a squad leader when the player is not the one
    /// doing the looking.
    ///
    /// Unity's world axes are the compass axes here: +Z is north (0 degrees), +X is east
    /// (90 degrees), so <see cref="BearingOf"/> is the signed angle from north in the horizontal
    /// plane. No scene setup, prefab or camera reference is needed; the strip is drawn with IMGUI
    /// so it also works on maps that replace the whole UI.
    /// </summary>
    internal static class Compass
    {
        internal static ConfigEntry<bool> Enabled;

        /// <summary>Enabled, and the "Compass" box on the "AHEADS: Vision Pro" mutator is ticked.</summary>
        internal static bool On
        {
            get { return Enabled.Value && Mutators.Active(Mutators.Feature.Compass); }
        }

        internal static Mutators.Setting<float> StripWidth;

        private static Actor _target;

        private static GUIStyle _degreeStyle;
        private static GUIStyle _cardinalStyle;
        private static GUIStyle _objectiveStyle;
        private static float _styleScale = -1f;
        private static Texture2D _objectiveTriangle;

        private static readonly string[] Cardinals =
        {
            "N", "NE", "E", "SE", "S", "SW", "W", "NW"
        };

        /// <summary>Points the strip at an actor. Pass null to fall back to the local player.</summary>
        internal static void Track(Actor actor)
        {
            _target = actor;
        }

        /// <summary>The actor whose facing the strip currently follows.</summary>
        internal static Actor TrackedActor()
        {
            if (_target != null && !_target.dead)
            {
                return _target;
            }

            var player = LocalPlayer.actor;
            if (player != null && !player.dead)
            {
                return player;
            }

            return null;
        }

        internal static void Reset()
        {
            _target = null;
        }

        /// <summary>Compass heading of an actor's facing, 0-360 degrees.</summary>
        internal static float Heading(Actor actor)
        {
            if (actor == null)
            {
                return 0f;
            }

            // The actor's transform yaw is only written when the body turns to walk, so a player
            // standing still and looking around never rotates it - the strip looked frozen. The
            // controller's facing is updated every frame and is the direction the actor is
            // actually looking or aiming in, which is what a compass should read.
            var controller = actor.controller;
            if (controller != null)
            {
                var facing = controller.FacingDirection();
                facing.y = 0f;

                if (facing.sqrMagnitude > 0.0001f)
                {
                    return Mathf.Repeat(Mathf.Atan2(facing.x, facing.z) * Mathf.Rad2Deg, 360f);
                }
            }

            return Mathf.Repeat(actor.transform.eulerAngles.y, 360f);
        }

        /// <summary>Bearing from one world position to another, 0-360 degrees.</summary>
        internal static float BearingOf(Vector3 from, Vector3 to)
        {
            var delta = to - from;
            delta.y = 0f;

            if (delta.sqrMagnitude < 0.0001f)
            {
                return 0f;
            }

            // Atan2(x, z) makes +Z (Unity forward) north and +X east, matching the strip labels.
            return Mathf.Repeat(Mathf.Atan2(delta.x, delta.z) * Mathf.Rad2Deg, 360f);
        }

        /// <summary>Eight-point cardinal name for a bearing.</summary>
        internal static string Cardinal(float bearing)
        {
            int index = Mathf.RoundToInt(Mathf.Repeat(bearing, 360f) / 45f) % Cardinals.Length;
            return Cardinals[index];
        }

        /// <summary>Draws the strip. Called from <see cref="HudRunner"/>'s OnGUI.</summary>
        internal static void Draw()
        {
            if (!On)
            {
                return;
            }

            var actor = TrackedActor();
            if (actor == null)
            {
                return;
            }

            // GameManager.instance is null in the main menu, and gameModeParameters is null until a
            // level starts; IsSpectating dereferences it, so guard both.
            if (GameManager.instance == null || GameManager.GameParameters() == null ||
                GameManager.IsSpectating())
            {
                return;
            }

            float scale = Mathf.Clamp(Screen.height / 1080f, 0.75f, 2f);
            EnsureStyles(scale);

            float width = StripWidth.Value * scale;
            float height = 62f * scale;
            float x = (Screen.width - width) * 0.5f;
            float y = 10f * scale;

            var strip = new Rect(x, y, width, height);

            // No backing plate: the strip is drawn straight over the world, like the rest of the
            // game's HUD. Ticks and labels carry a black outline so they stay legible on bright sky.
            DrawTicks(strip, actor, scale);
            DrawCentreMarker(strip, scale);

            // The order marker: where the player's own squad is being taken, pointed at whether
            // or not it is inside the visible 120 degrees, so the player knows where to look and
            // go without hunting for the spoken bearing.
            Vector3 objective;
            string order;
            if (SquadObjective.TryGet(out objective, out order))
            {
                DrawObjectiveMarker(strip, actor, objective, order, scale);
            }

            HudStyle.Text(new Rect(x, y + 38f * scale, width, 20f * scale),
                          (Mathf.RoundToInt(Heading(actor)) % 360) + "\u00B0",
                          _degreeStyle, Color.white, HudStyle.Outline(scale));
        }

        private static void DrawTicks(Rect strip, Actor actor, float scale)
        {
            float heading = Heading(actor);

            // Only the visible 120 degrees are walked, so the loop cost is fixed regardless of
            // how the strip is configured.
            int start = Mathf.FloorToInt(heading - 60f);
            int end = Mathf.CeilToInt(heading + 60f);

            float outline = HudStyle.Outline(scale);

            for (int degrees = start; degrees <= end; degrees++)
            {
                float relative = Mathf.DeltaAngle(heading, degrees);
                if (relative < -60f || relative > 60f)
                {
                    continue;
                }

                float t = (relative + 60f) / 120f;
                float px = strip.x + t * strip.width;

                bool cardinal = Mathf.Approximately(Mathf.Repeat(degrees, 90f), 0f);
                bool major = Mathf.Approximately(Mathf.Repeat(degrees, 15f), 0f);
                bool medium = Mathf.Approximately(Mathf.Repeat(degrees, 5f), 0f);
                bool label = Mathf.Approximately(Mathf.Repeat(degrees, 45f), 0f);

                float tickHeight = (cardinal ? 20f : (major ? 15f : (medium ? 10f : 6f))) * scale;
                float tickWidth = (cardinal ? 3f : (major ? 2.25f : (medium ? 1.5f : 1.1f))) * scale;

                // Minor ticks only get the one-pixel border; a full outline on every degree would
                // turn the strip into a black band.
                HudStyle.Bar(new Rect(px - tickWidth * 0.5f, strip.y, tickWidth, tickHeight),
                             new Color(1f, 1f, 1f,
                                       cardinal ? 1f : (major ? 0.9f : (medium ? 0.7f : 0.45f))),
                             medium ? outline : 1f);

                if (label)
                {
                    HudStyle.Text(new Rect(px - 24f * scale, strip.y + 21f * scale, 48f * scale,
                                           16f * scale),
                                  Cardinal(degrees), _cardinalStyle, Color.white, outline);
                }
            }
        }

        private static void DrawCentreMarker(Rect strip, float scale)
        {
            HudStyle.Bar(new Rect(strip.center.x - 1.5f * scale, strip.y, 3f * scale, 22f * scale),
                         new Color(1f, 0.32f, 0.22f, 1f), HudStyle.Outline(scale));
        }

        /// <summary>
        /// The order marker: a gold triangle under the strip pointing up at the objective's
        /// bearing, with the order and its distance under that. The bearing is read against the
        /// strip's own heading, so the marker stays put when another feature tracks a squad
        /// leader; the distance is the player's, because it is the player who has to walk it.
        /// </summary>
        private static void DrawObjectiveMarker(Rect strip, Actor actor, Vector3 objective, string order, float scale)
        {
            var player = LocalPlayer.actor;
            Vector3 from = player != null && !player.dead ? player.Position()
                : actor != null ? actor.Position() : objective;

            float relative = Mathf.DeltaAngle(Heading(actor), BearingOf(from, objective));

            // Clamped to the strip's edge when the objective is outside the visible 120 degrees,
            // so the marker keeps saying which way to turn rather than vanishing.
            float t = Mathf.Clamp((relative + 60f) / 120f, 0f, 1f);
            float x = strip.x + t * strip.width;
            float y = strip.yMax + 2f * scale;

            var gold = new Color(1f, 0.82f, 0.25f, 1f);
            float outline = HudStyle.Outline(scale);
            TriangleUp(x, y, scale, gold, outline);

            string text = Mathf.RoundToInt(Vector3.Distance(from, objective)) + "m";
            if (!string.IsNullOrEmpty(order))
            {
                text = order + " " + text;
            }

            HudStyle.Text(new Rect(x - 110f * scale, y + 13f * scale, 220f * scale, 16f * scale),
                text, _objectiveStyle, gold, outline);
        }

        private static void TriangleUp(float x, float top, float scale, Color colour, float outline)
        {
            if (Event.current.type != EventType.Repaint) { return; }
            if (_objectiveTriangle == null)
            {
                const int size = 64;
                var pixels = new Color32[size * size];
                for (int row = 0; row < size; row++)
                {
                    // Unity textures start at the bottom. The straight sides meet at the top centre.
                    float halfWidth = (size - row - 0.5f) * 0.5f;
                    for (int column = 0; column < size; column++)
                    {
                        float distance = Mathf.Abs(column + 0.5f - size * 0.5f);
                        byte alpha = (byte)Mathf.RoundToInt(255f * Mathf.Clamp01(halfWidth - distance + 0.5f));
                        pixels[row * size + column] = new Color32(255, 255, 255, alpha);
                    }
                }

                _objectiveTriangle = new Texture2D(size, size, TextureFormat.RGBA32, true)
                {
                    name = "Mission Gunner Objective Triangle",
                    hideFlags = HideFlags.HideAndDontSave,
                    filterMode = FilterMode.Trilinear,
                    wrapMode = TextureWrapMode.Clamp
                };
                _objectiveTriangle.SetPixels32(pixels);
                _objectiveTriangle.Apply(true, true);
            }

            float half = 10f * scale;
            float height = 12f * scale;
            var previous = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.8f);
            GUI.DrawTexture(new Rect(x - half - outline, top - outline, (half + outline) * 2f,
                height + outline * 2f), _objectiveTriangle);
            GUI.color = colour;
            GUI.DrawTexture(new Rect(x - half, top, half * 2f, height), _objectiveTriangle);
            GUI.color = previous;
        }

        private static void EnsureStyles(float scale)
        {
            if (Mathf.Abs(scale - _styleScale) < 0.01f && HudStyle.IsCurrent(_degreeStyle) &&
                HudStyle.IsCurrent(_objectiveStyle))
            {
                return;
            }

            _styleScale = scale;
            _degreeStyle = HudStyle.Label(20f * scale, TextAnchor.MiddleCenter);
            _cardinalStyle = HudStyle.Label(14f * scale, TextAnchor.MiddleCenter);
            _objectiveStyle = HudStyle.Label(13f * scale, TextAnchor.MiddleCenter);
            _objectiveStyle.fontStyle = FontStyle.Bold;
        }
    }
}
