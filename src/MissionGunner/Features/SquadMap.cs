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
        private const float LabelGap = 34f;

        private static GUIStyle _style;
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
            _styleScale = -1f;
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
            if (_styleScale != scale || !HudStyle.IsCurrent(_style))
            {
                _styleScale = scale;
                _style = HudStyle.Label(15f * scale, TextAnchor.UpperLeft);
            }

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

                Vector2 at = new Vector2(view.x, 1f - view.y); // IMGUI y runs the other way

                var label = new Label
                {
                    Code = Callsigns.Short(squad),
                    Position = at,
                    Colour = HudStyle.TeamColor(player.team),
                    Own = squad == fps.playerSquad
                };
                label.Colour.a = label.Own ? 0.95f : 0.7f;
                labels.Add(label);
            }

            for (int i = 0; i < labels.Count; i++)
            {
                var label = labels[i];

                float x = label.Position.x * Screen.width;
                float y = label.Position.y * Screen.height;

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

                // The leader's own dot is the game's; the label sits just beside it, in the
                // squad's name, boxed for the player's own squad so it stands out at a glance.
                if (label.Own)
                {
                    var box = new Color(0f, 0f, 0f, label.Colour.a * 0.45f);
                    GUI.color = box;
                    GUI.Box(new Rect(x - 4f * scale, y - 3f * scale, 34f * scale, 18f * scale), "");
                    GUI.color = Color.white;
                }

                HudStyle.Text(new Rect(x + 2f * scale, y - 2f * scale, 40f * scale, 16f * scale),
                    label.Code, _style, label.Colour, 0f);
            }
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
