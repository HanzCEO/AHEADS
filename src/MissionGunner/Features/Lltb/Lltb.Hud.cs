using System;
using UnityEngine;

namespace MissionGunner
{
    internal static partial class Lltb
    {
        /// <summary>Draws the squad status, the spawn hold notice and the chat box.</summary>
        internal static void Draw()
        {
            if (!On || GameManager.instance == null)
            {
                return;
            }

            float scale = Mathf.Clamp(Screen.height / 1080f, 0.75f, 2f);
            EnsureStyles(scale);

            int lines = ChatLineCount();

            if (_deployPending)
            {
                DrawDeployStatus(scale);
            }
            else if (LocalPlayer.controller != null && LocalPlayer.actor != null &&
                     !LocalPlayer.actor.dead)
            {
                DrawSquadStatus(scale, lines);
            }

            DrawChat(scale, lines);
            DrawCommandMenu(scale);
        }

        private static void DrawDeployStatus(float scale)
        {
            // The loadout screen has its own layout; the spawn-hold notice belongs behind it.
            if (LoadoutUi.instance != null && LoadoutUi.IsOpen())
            {
                return;
            }

            // Centred under the compass, like the game's own overlay text ("BLUE CAPTURED ...").
            float y = (Compass.On ? 76f : 16f) * scale;
            var rect = new Rect(0f, y, Screen.width, 30f * scale);

            string text = _deployHave >= _deployNeed
                ? "DEPLOYING SQUAD"
                : "WAITING FOR SQUAD " + _deployHave + "/" + _deployNeed;

            HudStyle.Text(rect, text, _deployStyle, Color.white, HudStyle.Outline(scale));
        }

        private static void DrawSquadStatus(float scale, int lines)
        {
            if (LocalPlayer.controller == null || LocalPlayer.actor == null ||
                LocalPlayer.actor.dead)
            {
                return;
            }

            var squad = LocalPlayer.squad;
            if (squad == null)
            {
                return;
            }

            // Stacked directly on top of the radio. When the radio is empty the bar sits where the
            // radio would have started, so it never jumps across the screen.
            float height = SquadBarHeight * scale;
            float bottom = Screen.height - ChatBottomMargin * scale;
            float chatTop = lines > 0 ? bottom - ChatHeight(scale, lines) : bottom;
            var rect = new Rect(16f * scale, chatTop - SquadBarGap * scale - height, ChatWidth * scale, height);

            // Upper case with dashes, in the game's own "SQUAD - FOLLOW" style.
            string text = "FIRE TEAM " + squad.members.Count + "/" + SquadSizeValue +
                          " - " + RoleName(_playerRole).ToUpperInvariant() +
                          " - LEADER: " + LeaderName(squad).ToUpperInvariant();

            // The drill a player has called, and how long the riflemen still hold for.
            string drill = DrillStatus();
            if (drill != null)
            {
                text += " - " + drill;
            }

            HudStyle.Text(rect, text, _statusStyle, Color.white, HudStyle.Outline(scale));
        }

        private static int ChatLineCount()
        {
            if (!_active || Lines.Count == 0)
            {
                return 0;
            }

            // The loadout screen has its own layout; do not draw the radio over it.
            if (LoadoutUi.instance != null && LoadoutUi.IsOpen())
            {
                return 0;
            }

            return Mathf.Min(VisibleChatLines, Lines.Count);
        }

        private static float ChatHeight(float scale, int lines)
        {
            return lines * ChatLineHeight * scale;
        }

        /// <summary>
        /// The radio, drawn like Ravenfield's own bot chat: no panel, one "Name: message" line per
        /// entry with the name in the speaker's team colour, the message in white, and a black
        /// outline on both. Lines fade out over their last second instead of vanishing.
        /// </summary>
        private static void DrawChat(float scale, int lines)
        {
            if (lines <= 0)
            {
                return;
            }

            int start = Lines.Count - lines;
            float lineHeight = ChatLineHeight * scale;
            float outline = HudStyle.Outline(scale);
            float x = 16f * scale;
            float top = Screen.height - ChatBottomMargin * scale - ChatHeight(scale, lines);

            for (int i = 0; i < lines; i++)
            {
                var line = Lines[start + i];
                float age = Time.time - line.Time;
                float alpha = Mathf.Clamp01((ChatDuration.Value - age) / ChatFadeSeconds);
                float y = top + i * lineHeight;

                string name = line.Speaker + ": ";
                float nameWidth = _chatStyle.CalcSize(new GUIContent(name)).x;

                var nameColor = line.SpeakerColor;
                nameColor.a = alpha;

                HudStyle.Text(new Rect(x, y, nameWidth, lineHeight), name, _chatStyle, nameColor, outline);
                HudStyle.Text(new Rect(x + nameWidth, y, ChatWidth * scale - nameWidth, lineHeight),
                              line.Message, _chatStyle, new Color(1f, 1f, 1f, alpha), outline);
            }
        }

        private static void EnsureStyles(float scale)
        {
            if (Mathf.Abs(scale - _styleScale) < 0.01f && HudStyle.IsCurrent(_chatStyle))
            {
                return;
            }

            _styleScale = scale;
            _deployStyle = HudStyle.Label(22f * scale, TextAnchor.MiddleCenter);
            _statusStyle = HudStyle.Label(16f * scale, TextAnchor.MiddleLeft);
            _chatStyle = HudStyle.Label(ChatFontSize * scale, TextAnchor.MiddleLeft);
        }
    }
}
