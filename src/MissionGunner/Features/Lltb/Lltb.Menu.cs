using System;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;

namespace MissionGunner
{
    internal static partial class Lltb
    {
        internal static Mutators.Setting<KeyboardShortcut> CommandMenuKey;
        internal static Mutators.Setting<string> CommandMenuLayout;

        private enum MenuAction { Cover, Support, Break, Regroup, HoldHere, HoldThere }
        private static readonly MenuAction[] DefaultMenuActions =
            { MenuAction.Cover, MenuAction.Support, MenuAction.Break, MenuAction.Regroup, MenuAction.HoldHere, MenuAction.HoldThere };
        private static readonly MenuAction[] MenuActions = (MenuAction[])DefaultMenuActions.Clone();
        private static readonly string[] MenuNames =
            { "Cover Me", "Support\nPosition", "Break\nContact", "Consolidate", "Hold Here", "Hold There" };
        private static readonly string[] MenuHints =
        {
            "Riflemen cover\nyour advance", "Post the automatic\nrifleman", "Withdraw under\ncovering fire",
            "Return to\nformation", "Hold current\npositions", "Hold the ground\nyou aimed at"
        };
        private static readonly float MenuSectorAngle = 360f / MenuActions.Length;
        private const float MenuInnerRadius = 0.43f;
        private const float MenuOuterRadius = 0.97f;
        private const float MenuHalfGap = 0.018f;
        private static FpsActorController _menuController;
        private static bool _savedCursorOverride;
        private static bool _commandMenuOpen;
        private static int _menuHover = -1;
        private static int _menuPending = -1;
        private static string _menuLayout;
        private static GUIStyle _menuStyle;
        private static GUIStyle _menuTitleStyle;
        private static GUIStyle _menuHintStyle;
        private static float _menuStyleScale;

        private static void TickCommandMenu()
        {
            var fps = LocalPlayer.controller;
            var actor = LocalPlayer.actor;
            bool valid = On && CommandsEnabled != null && CommandsEnabled.Value &&
                GameManager.instance != null && !GameManager.IsPaused() && !GameManager.gameplayIsFrozen &&
                fps != null && fps.inputEnabled && actor != null && !actor.dead && !PlayerView.Spectating() &&
                !SquadMap.CommanderMapOpen &&
                (LoadoutUi.instance == null || !LoadoutUi.IsOpen());

            if (!valid || (_commandMenuOpen && fps != _menuController))
            {
                CloseCommandMenu();
                return;
            }

            if (_commandMenuOpen)
            {
                if (Input.GetKeyDown(KeyCode.Escape) || CommandMenuPressed())
                {
                    CloseCommandMenu();
                    return;
                }
                if (_menuPending >= 0 && !Input.GetMouseButton(0))
                {
                    MenuAction action = MenuActions[_menuPending];
                    CloseCommandMenu();
                    RunMenuAction(action);
                }
                return;
            }

            if (!fps.IsCursorFree() && CommandMenuPressed())
            {
                ParseMenuLayout();
                _menuController = fps;
                _savedCursorOverride = fps.unlockCursorRavenscriptOverride;
                fps.unlockCursorRavenscriptOverride = true;
                _commandMenuOpen = true;
                _menuHover = -1;
                _menuPending = -1;
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
            }
        }

        private static bool CommandMenuPressed()
        {
            if (CommandMenuKey == null) { return false; }
            var shortcut = CommandMenuKey.Value;
            var input = UnityInput.Current;
            if (shortcut.MainKey == KeyCode.None || !input.GetKeyDown(shortcut.MainKey)) { return false; }

            // Require the configured chord while allowing unrelated movement or stance keys.
            foreach (var modifier in shortcut.Modifiers)
            {
                if (!input.GetKey(modifier)) { return false; }
            }
            return true;
        }

        private static void CloseCommandMenu()
        {
            if (_menuController != null && _commandMenuOpen)
            {
                _menuController.unlockCursorRavenscriptOverride = _savedCursorOverride;
            }
            _menuController = null;
            _commandMenuOpen = false;
            _menuHover = -1;
            _menuPending = -1;
        }

        private static void ParseMenuLayout()
        {
            string layout = CommandMenuLayout != null ? CommandMenuLayout.Value : null;
            if (layout == _menuLayout) { return; }
            _menuLayout = layout;
            string[] parts = (layout ?? "").Split(',');
            for (int i = 0; i < MenuActions.Length; i++)
            {
                MenuAction action;
                MenuActions[i] = i < parts.Length &&
                    Enum.TryParse<MenuAction>(parts[i].Trim(), true, out action) && Enum.IsDefined(typeof(MenuAction), action)
                    ? action : DefaultMenuActions[i];
            }
        }

        private static void RunMenuAction(MenuAction action)
        {
            switch (action)
            {
                case MenuAction.Cover: CoverMe(); break;
                case MenuAction.Support: AssignSupport(); break;
                case MenuAction.Break: BreakContact(); break;
                case MenuAction.HoldHere:
                    AssignPosition(LocalPlayer.actor.Position(), null, true);
                    break;
                case MenuAction.HoldThere:
                    Vector3 mark;
                    if (CanOrderPosition() && AimMark(out mark)) { AssignPosition(mark, null, false); }
                    break;
                case MenuAction.Regroup:
                    if (_drill == Drill.Cover) { BeginPeel(); }
                    else if (_drill != Drill.None && _drill != Drill.Consolidate) { BeginConsolidation(); }
                    else if (_drill == Drill.None)
                    {
                        _drillSquad = PlayerSquad();
                        if (_drillSquad != null) { BeginConsolidation(); }
                    }
                    break;
            }
        }

        private static void DrawCommandMenu(float scale)
        {
            if (!_commandMenuOpen || Event.current == null) { return; }
            float diameter = Mathf.Min(456f * scale, Mathf.Min(Screen.width, Screen.height) * 0.86f);
            Vector2 center = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
            float radius = diameter * 0.5f;
            _menuHover = MenuHit((Event.current.mousePosition - center) / radius);

            if (Event.current.type == EventType.MouseDown && Event.current.button == 0)
            {
                if (_menuHover >= 0) { _menuPending = _menuHover; }
                Event.current.Use();
            }
            if (Event.current.type != EventType.Repaint) { return; }
            EnsureMenuTextures();
            float menuScale = diameter / 456f;
            if (!HudStyle.IsCurrent(_menuStyle) || _menuStyleScale != menuScale)
            {
                _menuStyleScale = menuScale;
                _menuStyle = HudStyle.Label(15f * menuScale, TextAnchor.MiddleCenter);
                _menuStyle.fontStyle = FontStyle.Bold;
                _menuTitleStyle = HudStyle.Label(24f * menuScale, TextAnchor.MiddleCenter);
                _menuTitleStyle.fontStyle = FontStyle.Bold;
                _menuHintStyle = HudStyle.Label(13f * menuScale, TextAnchor.MiddleCenter);
            }

            Color previousColor = GUI.color;
            Matrix4x4 previousMatrix = GUI.matrix;
            try
            {
                GUI.color = new Color(0.018f, 0.025f, 0.032f, 0.42f);
                GUI.DrawTexture(new Rect(0f, 0f, Screen.width, Screen.height), Texture2D.whiteTexture);
                GUI.color = Color.white;
                Rect wheel = CenteredMenuRect(center, diameter, diameter);
                GUI.DrawTexture(wheel, _menuWheel);
                if (_menuHover >= 0)
                {
                    GUIUtility.RotateAroundPivot(_menuHover * MenuSectorAngle, center);
                    GUI.DrawTexture(wheel, _menuHighlight);
                    GUI.matrix = previousMatrix;
                }

                for (int i = 0; i < MenuActions.Length; i++)
                {
                    Vector2 direction = WheelDirection(i * MenuSectorAngle);
                    Vector2 at = center + new Vector2(direction.x, -direction.y) * radius * 0.715f;
                    int action = (int)MenuActions[i];
                    GUI.color = i == _menuHover ? MenuAccent : new Color32(163, 182, 192, 255);
                    GUI.DrawTexture(CenteredMenuRect(at + Vector2.up * (-17f * menuScale),
                        37f * menuScale, 37f * menuScale), _menuIcons[action]);
                    GUI.color = i == _menuHover ? Color.white : (Color)new Color32(223, 232, 236, 255);
                    GUI.Label(CenteredMenuRect(at + Vector2.up * (17f * menuScale),
                        128f * menuScale, 40f * menuScale), MenuNames[action], _menuStyle);
                }

                GUI.color = Color.white;
                GUI.Label(CenteredMenuRect(center + Vector2.up * (-18f * menuScale),
                    145f * menuScale, 34f * menuScale), "SQUAD", _menuTitleStyle);
                GUI.color = new Color32(174, 194, 202, 255);
                string hint = _menuHover >= 0 ? MenuHints[(int)MenuActions[_menuHover]] : "Select an order";
                GUI.Label(CenteredMenuRect(center + Vector2.up * (17f * menuScale),
                    145f * menuScale, 40f * menuScale), hint, _menuHintStyle);
            }
            finally
            {
                GUI.matrix = previousMatrix;
                GUI.color = previousColor;
            }
        }

        private static Rect CenteredMenuRect(Vector2 center, float width, float height)
        {
            return new Rect(center.x - width * 0.5f, center.y - height * 0.5f, width, height);
        }

        private static int MenuHit(Vector2 offset)
        {
            if (offset.sqrMagnitude < MenuInnerRadius * MenuInnerRadius ||
                offset.sqrMagnitude > MenuOuterRadius * MenuOuterRadius) { return -1; }

            float angle = Mathf.Atan2(offset.x, -offset.y) * Mathf.Rad2Deg;
            float sectorAngle = Mathf.Repeat(angle + MenuSectorAngle * 0.5f, 360f);
            float withinSector = Mathf.Repeat(sectorAngle, MenuSectorAngle);
            float gapAngle = WedgeInsetAngle(Mathf.Sqrt(offset.sqrMagnitude), MenuHalfGap);
            if (withinSector < gapAngle || withinSector > MenuSectorAngle - gapAngle) { return -1; }
            return Mathf.FloorToInt(sectorAngle / MenuSectorAngle);
        }
    }
}
