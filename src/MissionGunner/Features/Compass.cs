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
        internal static ConfigEntry<float> StripWidth;

        private static Actor _target;

        private static GUIStyle _degreeStyle;
        private static GUIStyle _cardinalStyle;
        private static float _styleScale = -1f;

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
            if (!Enabled.Value)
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

            // No backing plate: the strip is drawn straight over the world so it does not box in
            // the view. The labels carry a dark shadow instead so they stay legible on bright sky.
            DrawCentreMarker(strip, scale);
            DrawTicks(strip, actor, scale);

            LabelWithShadow(new Rect(x, y + 38f * scale, width, 20f * scale),
                            (Mathf.RoundToInt(Heading(actor)) % 360) + "\u00B0",
                            _degreeStyle);
        }

        private static void DrawTicks(Rect strip, Actor actor, float scale)
        {
            float heading = Heading(actor);

            // Only the visible 120 degrees are walked, so the loop cost is fixed regardless of
            // how the strip is configured.
            int start = Mathf.FloorToInt(heading - 60f);
            int end = Mathf.CeilToInt(heading + 60f);

            var previous = GUI.color;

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

                GUI.color = new Color(1f, 1f, 1f,
                                      cardinal ? 0.95f : (major ? 0.82f : (medium ? 0.6f : 0.34f)));
                GUI.DrawTexture(new Rect(px - tickWidth * 0.5f, strip.y, tickWidth, tickHeight),
                                Texture2D.whiteTexture);

                if (label)
                {
                    LabelWithShadow(new Rect(px - 24f * scale, strip.y + 21f * scale, 48f * scale,
                                             14f * scale),
                                    Cardinal(degrees), _cardinalStyle);
                }
            }

            GUI.color = previous;
        }

        private static void DrawCentreMarker(Rect strip, float scale)
        {
            var previous = GUI.color;
            GUI.color = new Color(1f, 0.32f, 0.22f, 0.95f);
            GUI.DrawTexture(new Rect(strip.center.x - 1.5f * scale, strip.y, 3f * scale, 22f * scale),
                            Texture2D.whiteTexture);
            GUI.color = previous;
        }

        /// <summary>
        /// Draws a label with a one-pixel black shadow. Without a backing plate this is what keeps
        /// the white numbers readable against a bright sky.
        /// </summary>
        private static void LabelWithShadow(Rect rect, string text, GUIStyle style)
        {
            var previous = GUI.color;

            GUI.color = new Color(0f, 0f, 0f, 0.7f);
            GUI.Label(new Rect(rect.x + 1f, rect.y + 1f, rect.width, rect.height), text, style);

            GUI.color = previous;
            GUI.Label(rect, text, style);
        }

        private static void EnsureStyles(float scale)
        {
            if (Mathf.Abs(scale - _styleScale) < 0.01f && _degreeStyle != null)
            {
                return;
            }

            _styleScale = scale;

            _degreeStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleCenter,
                fontStyle = FontStyle.Bold,
                fontSize = Mathf.RoundToInt(19f * scale)
            };
            _degreeStyle.normal.textColor = Color.white;

            _cardinalStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleCenter,
                fontStyle = FontStyle.Bold,
                fontSize = Mathf.RoundToInt(12f * scale)
            };
            _cardinalStyle.normal.textColor = new Color(1f, 0.92f, 0.65f, 1f);
        }
    }
}
