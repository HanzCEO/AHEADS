using System;
using UnityEngine;

namespace MissionGunner
{
    internal static partial class Lltb
    {
        /// <summary>Draws the squad status, the spawn hold notice and the chat box.</summary>
        internal static void Draw()
        {
            if (!Enabled.Value || GameManager.instance == null)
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
        }

        private static void DrawDeployStatus(float scale)
        {
            // The loadout screen has its own layout; the spawn-hold notice belongs behind it.
            if (LoadoutUi.instance != null && LoadoutUi.IsOpen())
            {
                return;
            }

            float width = 380f * scale;
            float height = 28f * scale;
            float y = (Compass.Enabled.Value ? 68f : 12f) * scale;
            var rect = new Rect((Screen.width - width) * 0.5f, y, width, height);

            var previous = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.55f);
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = previous;

            string text = _deployHave >= _deployNeed
                ? "DEPLOYING SQUAD..."
                : "WAITING FOR SQUAD  " + _deployHave + "/" + _deployNeed;

            GUI.Label(rect, text, _deployStyle);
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

            // Same width as the radio, stacked directly on top of it. When the radio is empty the
            // bar sits where the radio would have started, so it never jumps across the screen.
            float width = ChatWidth * scale;
            float height = SquadBarHeight * scale;
            float bottom = Screen.height - ChatBottomMargin * scale;
            float chatTop = lines > 0 ? bottom - ChatHeight(scale, lines) : bottom;
            var rect = new Rect(16f * scale, chatTop - SquadBarGap * scale - height, width, height);

            var previous = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.5f);
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = previous;

            string text = "SQUAD " + squad.members.Count + "/" +
                          Mathf.Clamp(SquadSize.Value, 2, 8) +
                          "  |  ROLE: " + RoleName(_playerRole) +
                          "  |  LEADER: " + LeaderName(squad);

            GUI.Label(rect, text, _statusStyle);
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
            return (ChatHeaderHeight + lines * ChatLineHeight + ChatPadding * 2f) * scale;
        }

        private static void DrawChat(float scale, int lines)
        {
            if (lines <= 0)
            {
                return;
            }

            int start = Lines.Count - lines;

            float width = ChatWidth * scale;
            float lineHeight = ChatLineHeight * scale;
            float headerHeight = ChatHeaderHeight * scale;
            float padding = ChatPadding * scale;
            float height = ChatHeight(scale, lines);

            var box = new Rect(16f * scale, Screen.height - height - ChatBottomMargin * scale,
                               width, height);

            var previous = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.58f);
            GUI.DrawTexture(box, Texture2D.whiteTexture);
            GUI.color = previous;

            GUI.Label(new Rect(box.x + padding, box.y + padding, box.width - padding * 2f,
                               headerHeight),
                      "SQUAD NET", _chatHeaderStyle);

            for (int i = 0; i < lines; i++)
            {
                var line = Lines[start + i];

                GUI.color = line.Color;
                GUI.Label(new Rect(box.x + padding,
                                   box.y + padding + headerHeight + i * lineHeight,
                                   box.width - padding * 2f, lineHeight),
                          line.Text, _chatStyle);
            }

            GUI.color = previous;
        }

        private static void EnsureStyles(float scale)
        {
            if (Mathf.Abs(scale - _styleScale) < 0.01f && _deployStyle != null)
            {
                return;
            }

            _styleScale = scale;

            _deployStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleCenter,
                fontStyle = FontStyle.Bold,
                fontSize = Mathf.RoundToInt(14f * scale)
            };
            _deployStyle.normal.textColor = new Color(1f, 0.92f, 0.65f, 1f);

            _statusStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleCenter,
                fontStyle = FontStyle.Bold,
                fontSize = Mathf.RoundToInt(13f * scale)
            };
            _statusStyle.normal.textColor = new Color(0.82f, 0.94f, 1f, 1f);

            _chatStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleLeft,
                fontSize = Mathf.RoundToInt(13f * scale),
                wordWrap = false,
                clipping = TextClipping.Clip
            };
            _chatStyle.normal.textColor = Color.white;

            _chatHeaderStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleLeft,
                fontStyle = FontStyle.Bold,
                fontSize = Mathf.RoundToInt(12f * scale)
            };
            _chatHeaderStyle.normal.textColor = new Color(0.55f, 1f, 0.65f, 1f);
        }
    }
}
