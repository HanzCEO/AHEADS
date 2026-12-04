using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// The platoon map: the game's own expanding minimap, with the squads named on it.
    ///
    /// Ravenfield's map draws every friendly soldier as a dot and nothing else - a squad is six
    /// dots you cannot tell from any other six, and the only unit the map ever names is your
    /// own. A platoon fights by squads, and a player giving orders from the map is guessing which
    /// dots are which.
    ///
    /// While the map key is held (the game expands its minimap), each friendly squad is named at
    /// its leader's position with its callsign in NATO short form: Alpha-One is "A1", Bravo-One
    /// is "B1", Charlie-Two is "C2". The letter is the squad's place in its platoon, the number
    /// is the platoon - the same callsigns the radio uses (feature 10), so the map, the platoon
    /// net and the visor all call one squad one name. Your own squad is boxed rather than just
    /// lettered, and the player's own squad keeps its name even when the player leads it.
    ///
    /// Each label is placed through the map's own rectangle - the game's map is a RawImage on the
    /// HUD canvas, and the picture it shows does not always fill the screen edge to edge - and
    /// every callsign sits on a dark plate with a black outline, so one glance picks a squad out
    /// of any terrain. The squad's own order is marked too: where its leader is taking it is
    /// drawn as a gold diamond with the order in words under it (<see cref="SquadObjective"/>),
    /// which the compass also points at.
    ///
    /// This is IMGUI, so it draws over the game's map canvas - which is the point: the labels
    /// have to sit on the map picture. It is drawn only while the map is actually open, and
    /// only for squads on the player's own team: the map names friends the way a real one does,
    /// and enemy positions are what the rest of the mod (the visor, the radio) is for.
    /// </summary>
    internal static class SquadMap
    {
        internal static ConfigEntry<bool> Enabled;

        /// <summary>Enabled, and the "Platoon Coordination" box on The Brotherhood mutator is ticked.</summary>
        internal static bool On
        {
            get { return Enabled.Value && Mutators.Active(Mutators.Feature.Platoon); }
        }

        /// <summary>How open the map has to be before the labels appear, 0 to 1.</summary>
        private const float OpenEnough = 0.9f;

        /// <summary>Labels closer than this in screen pixels are spread apart, so two squads on one spot stay readable.</summary>
        private const float LabelGap = 40f;

        /// <summary>The order marker's colour: gold reads as "go here" against the team colours the rest of the map uses.</summary>
        private static readonly Color Gold = new Color(1f, 0.82f, 0.25f, 1f);

        private static GUIStyle _style;
        private static GUIStyle _ownStyle;
        private static GUIStyle _objectiveStyle;
        private static float _styleScale = -1f;
        private static System.Reflection.FieldInfo _openness;

        /// <summary>
        /// <c>MinimapUi.minimapOpenness</c>, 0 to 1: how far through its slide the map is. The
        /// labels are placed from the map camera's fixed projection, so during the slide they
        /// would sit over the wrong part of the screen; they wait for the map to be fully open.
        /// </summary>
        private static bool MapFullyOpen
        {
            get
            {
                if (_openness == null)
                {
                    _openness = AccessTools.Field(typeof(MinimapUi), "minimapOpenness");
                }

                if (_openness == null)
                {
                    return true; // older build without the field: assume the map is up
                }

                try
                {
                    return (float)_openness.GetValue(MinimapUi.instance) >= OpenEnough;
                }
                catch (System.Exception)
                {
                    return true;
                }
            }
        }

        internal static void Reset()
        {
            _style = null;
            _ownStyle = null;
            _objectiveStyle = null;
            _styleScale = -1f;
        }

        /// <summary>
        /// The map's rectangle in IMGUI pixels. The expanded map is a RawImage on the HUD canvas,
        /// not the screen itself: the canvas can be scaled, the map can be pinned to another
        /// parent (the loadout screen does that), and its picture does not have to fill the
        /// screen edge to edge. A world position only lands on the right patch of map through
        /// the image's own rect, which is the same space the game anchors its spawn point buttons
        /// to. Falls back to the full screen when there is no rect to read.
        /// </summary>
        private static Rect MapRect()
        {
            var image = MinimapUi.instance != null ? MinimapUi.instance.minimap : null;
            var rect = image != null ? image.rectTransform : null;
            if (rect == null)
            {
                return new Rect(0f, 0f, Screen.width, Screen.height);
            }

            Rect local = rect.rect;
            var scale = rect.lossyScale;
            var pivot = rect.position;

            // The canvas is screen-space, so the transform is already in screen pixels with y
            // running up from the bottom of the screen; the rect is the image around its pivot.
            float left = pivot.x + local.x * scale.x;
            float bottom = pivot.y + local.y * scale.y;
            float width = local.width * scale.x;
            float height = local.height * scale.y;

            if (width < 1f || height < 1f)
            {
                return new Rect(0f, 0f, Screen.width, Screen.height);
            }

            // IMGUI measures y down from the top of the screen.
            return new Rect(left, Screen.height - (bottom + height), width, height);
        }

        /// <summary>Called from <see cref="HudRunner"/>'s OnGUI, after the visor and the compass.</summary>
        internal static void Draw()
        {
            if (!On || PlayerView.Spectating() || MinimapUi.instance == null || MinimapCamera.instance == null)
            {
                return;
            }

            // Only while the map is really up: the game slides its own minimap open over a fifth
            // of a second, and a label flashing up during the slide reads as a glitch.
            if (!MapFullyOpen)
            {
                return;
            }

            var player = LocalPlayer.actor;
            var fps = LocalPlayer.controller;
            if (player == null || player.dead || fps == null || GameManager.IsPaused())
            {
                return;
            }

            float scale = Mathf.Clamp(Screen.height / 1080f, 0.75f, 2f);
            if (_styleScale != scale || !HudStyle.IsCurrent(_style) || !HudStyle.IsCurrent(_ownStyle) ||
                !HudStyle.IsCurrent(_objectiveStyle))
            {
                _styleScale = scale;
                _style = HudStyle.Label(16f * scale, TextAnchor.UpperLeft);
                _ownStyle = HudStyle.Label(16f * scale, TextAnchor.UpperLeft);
                _ownStyle.fontStyle = FontStyle.Bold;
                _objectiveStyle = HudStyle.Label(15f * scale, TextAnchor.UpperCenter);
                _objectiveStyle.fontStyle = FontStyle.Bold;
            }

            Rect map = MapRect();

            var squads = ActorManager.GetSquadsOnTeam(player.team);
            if (squads == null)
            {
                return;
            }

            // First pass: where each squad's label goes. Second pass: draw, pushing apart labels
            // that landed on the same patch of map.
            List<Label> labels = new List<Label>(squads.Count);
            for (int i = 0; i < squads.Count; i++)
            {
                var squad = squads[i];
                var leader = squad != null && !squad.disbanded ? squad.Leader() : null;
                var actor = leader != null ? leader.actor : null;
                if (actor == null || actor.dead)
                {
                    continue;
                }

                // The same projection the game's own map blits use; off-map squads (in a vehicle
                // beyond the frame, in transit) simply do not get a label this frame.
                Vector3 view = MinimapCamera.WorldToNormalizedPosition(actor.Position());
                if (view.z <= 0f || view.x < 0.02f || view.x > 0.98f || view.y < 0.02f || view.y > 0.98f)
                {
                    continue;
                }

                var label = new Label
                {
                    Code = Callsigns.Short(squad),
                    Position = new Vector2(view.x, 1f - view.y), // IMGUI y runs the other way
                    Colour = HudStyle.TeamColor(player.team),
                    Own = squad == fps.playerSquad
                };
                label.Colour.a = label.Own ? 1f : 0.92f;
                labels.Add(label);
            }

            float outline = HudStyle.Outline(scale);
            for (int i = 0; i < labels.Count; i++)
            {
                var label = labels[i];

                float x = map.x + label.Position.x * map.width;
                float y = map.y + label.Position.y * map.height;

                // Two squads close together on the map stack their labels: push this one down
                // the map until it is clear of the ones already placed.
                for (int j = 0; j < i; j++)
                {
                    if (Mathf.Abs(labels[j].Screen.x - x) < LabelGap * scale &&
                        Mathf.Abs(labels[j].Screen.y - y) < LabelGap * scale)
                    {
                        y = labels[j].Screen.y + LabelGap * scale;
                    }
                }

                label.Screen = new Vector2(x, y);

                // Every callsign sits on a dark plate sized to its own text, so it reads on any
                // terrain the map can show; the leader's own dot is the game's, at the plate's
                // left edge. The player's own squad is boxed in the team colour as well.
                var style = label.Own ? _ownStyle : _style;
                Vector2 size = style.CalcSize(new GUIContent(label.Code));
                Rect plate = new Rect(x - 3f * scale, y - 3f * scale, size.x + 6f * scale, size.y + 2f * scale);
                HudStyle.Bar(plate, new Color(0f, 0f, 0f, label.Own ? 0.6f : 0.45f), 0f);

                if (label.Own)
                {
                    Frame(plate, label.Colour, 1.5f * scale);
                }

                HudStyle.Text(new Rect(plate.x + 3f * scale, y - 2f * scale, size.x, size.y),
                    label.Code, style, label.Colour, outline);
            }

            // The order annotation: where the squad's leader is taking it, marked so the map can
            // be read as "we go there" in one glance. Drawn last so it sits over the callsigns
            // that crowd an objective, not under them.
            Vector3 objective;
            string order;
            if (SquadObjective.TryGet(out objective, out order))
            {
                Vector3 view = MinimapCamera.WorldToNormalizedPosition(objective);
                if (view.z > 0f)
                {
                    // Off-map objectives are held at the edge, the way the game clamps its own
                    // blits: the marker keeps saying which way out of the frame to go.
                    float ox = map.x + Mathf.Clamp(view.x, 0.02f, 0.98f) * map.width;
                    float oy = map.y + (1f - Mathf.Clamp(view.y, 0.02f, 0.98f)) * map.height;
                    DrawObjective(ox, oy, order, scale);
                }
            }
        }

        /// <summary>The order marker: a gold diamond on the spot, the order in words under it.</summary>
        private static void DrawObjective(float x, float y, string order, float scale)
        {
            float radius = 11f * scale;
            float row = Mathf.Max(1f, 1.5f * scale);
            float outline = HudStyle.Outline(scale);

            // A black diamond behind the gold one, so the marker reads on snow, sea and town alike.
            Diamond(x, y, radius + 2f * scale, row, new Color(0f, 0f, 0f, 0.8f));
            Diamond(x, y, radius, row, Gold);

            HudStyle.Text(new Rect(x - 120f * scale, y + radius + 3f * scale, 240f * scale, 18f * scale),
                order, _objectiveStyle, Gold, outline);
        }

        /// <summary>A filled diamond as stacked bars - the one way IMGUI's bars can draw one cheaply.</summary>
        private static void Diamond(float x, float y, float radius, float row, Color colour)
        {
            for (float d = 0f; d < radius; d += row)
            {
                float half = radius - d;
                if (half <= 0f)
                {
                    break;
                }

                HudStyle.Bar(new Rect(x - half, y - d - row, half * 2f, row), colour, 0f);
                if (d > 0f)
                {
                    HudStyle.Bar(new Rect(x - half, y + d, half * 2f, row), colour, 0f);
                }
            }
        }

        /// <summary>A thin frame of four bars, for the player's own squad's label.</summary>
        private static void Frame(Rect rect, Color colour, float thickness)
        {
            HudStyle.Bar(new Rect(rect.x - thickness, rect.y - thickness, rect.width + thickness * 2f, thickness), colour, 0f);
            HudStyle.Bar(new Rect(rect.x - thickness, rect.yMax, rect.width + thickness * 2f, thickness), colour, 0f);
            HudStyle.Bar(new Rect(rect.x - thickness, rect.y - thickness, thickness, rect.height + thickness * 2f), colour, 0f);
            HudStyle.Bar(new Rect(rect.xMax, rect.y - thickness, thickness, rect.height + thickness * 2f), colour, 0f);
        }

        private sealed class Label
        {
            internal string Code;
            internal Vector2 Position;
            internal Vector2 Screen;
            internal Color Colour;
            internal bool Own;
        }
    }
}
