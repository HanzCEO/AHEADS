using UnityEngine;
using UnityEngine.UI;

namespace MissionGunner
{
    /// <summary>
    /// The shared look of the mod's IMGUI overlays, matched to Ravenfield's own HUD rather than to
    /// IMGUI's defaults: the game's UI font, white text with a hard black outline, team-coloured
    /// names, and no background panels.
    /// </summary>
    internal static class HudStyle
    {
        internal static readonly Color32 EquipmentAccent = new Color32(228, 187, 118, 255);
        private static Font _font;

        /// <summary>
        /// The font the game's own HUD text uses, borrowed from <see cref="IngameUI"/>. Null until
        /// a level has loaded its HUD; styles built before then fall back to IMGUI's font and are
        /// rebuilt once this turns up (see <see cref="IsCurrent"/>).
        /// </summary>
        internal static Font GameFont()
        {
            if (_font != null)
            {
                return _font;
            }

            var ui = IngameUI.instance;
            if (ui == null)
            {
                return null;
            }

            _font = FontOf(ui.overlayText) ?? FontOf(ui.squadInfoText) ?? FontOf(ui.activeWeaponNameText);
            return _font;
        }

        private static Font FontOf(Text text)
        {
            return text != null && text.font != null ? text.font : null;
        }

        /// <summary>Whether a cached style still uses the current game font.</summary>
        internal static bool IsCurrent(GUIStyle style)
        {
            return style != null && style.font == GameFont();
        }

        internal static GUIStyle Label(float size, TextAnchor alignment)
        {
            var style = new GUIStyle(GUI.skin.label)
            {
                font = GameFont(),
                fontSize = Mathf.RoundToInt(size),
                alignment = alignment,
                wordWrap = false,
                richText = false,
                clipping = TextClipping.Overflow,
                padding = new RectOffset(0, 0, 0, 0),
                margin = new RectOffset(0, 0, 0, 0)
            };
            style.normal.textColor = Color.white;
            return style;
        }

        /// <summary>Outline thickness in pixels for the current HUD scale.</summary>
        internal static float Outline(float scale)
        {
            return Mathf.Max(1f, Mathf.Round(scale));
        }

        /// <summary>
        /// Draws text the way the game's UI <c>Outline</c> component does: black copies on every
        /// side, then the text itself on top.
        /// </summary>
        internal static void Text(Rect rect, string text, GUIStyle style, Color color, float outline)
        {
            var previous = GUI.color;

            GUI.color = new Color(0f, 0f, 0f, color.a * 0.85f);
            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dy = -1; dy <= 1; dy++)
                {
                    if (dx == 0 && dy == 0)
                    {
                        continue;
                    }

                    GUI.Label(new Rect(rect.x + dx * outline, rect.y + dy * outline, rect.width, rect.height),
                              text, style);
                }
            }

            GUI.color = color;
            GUI.Label(rect, text, style);
            GUI.color = previous;
        }

        /// <summary>A solid bar with a black border, for compass ticks and markers.</summary>
        internal static void Bar(Rect rect, Color color, float outline)
        {
            var previous = GUI.color;

            GUI.color = new Color(0f, 0f, 0f, color.a * 0.7f);
            GUI.DrawTexture(new Rect(rect.x - outline, rect.y - outline,
                                     rect.width + outline * 2f, rect.height + outline * 2f),
                            Texture2D.whiteTexture);

            GUI.color = color;
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = previous;
        }

        /// <summary>A team's name colour, as the game's own HUD and scoreboard use it.</summary>
        internal static Color TeamColor(int team)
        {
            return ColorScheme.InterfaceColor(team, ColorVariant.Bright);
        }
    }
}
