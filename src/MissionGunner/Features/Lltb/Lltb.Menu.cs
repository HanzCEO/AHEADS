using System;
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
            { "COVER ME", "SUPPORT\nPOSITION", "BREAK\nCONTACT", "CONSOLIDATE", "HOLD HERE", "HOLD THERE" };
        private static readonly Texture2D[] MenuTextures = new Texture2D[MenuActions.Length + 1];
        private static readonly float MenuSectorAngle = 360f / MenuActions.Length;
        private static FpsActorController _menuController;
        private static bool _savedCursorOverride;
        private static bool _commandMenuOpen;
        private static int _menuHover = -1;
        private static int _menuPending = -1;
        private static string _menuLayout;
        private static GUIStyle _menuStyle;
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
                if (Input.GetKeyDown(KeyCode.Escape) || CommandMenuKey.Value.IsDown())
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

            if (!fps.IsCursorFree() && CommandMenuKey != null && CommandMenuKey.Value.IsDown())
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
            float diameter = Mathf.Min(360f * scale, Mathf.Min(Screen.width, Screen.height) * 0.8f);
            Vector2 center = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
            Vector2 offset = Event.current.mousePosition - center;
            float radius = diameter * 0.5f;
            _menuHover = -1;
            if (offset.magnitude >= radius * 0.28f && offset.magnitude <= radius)
            {
                float angle = Mathf.Atan2(offset.x, -offset.y) * Mathf.Rad2Deg;
                _menuHover = MenuSector(angle);
            }

            if (Event.current.type == EventType.MouseDown && Event.current.button == 0)
            {
                if (_menuHover >= 0) { _menuPending = _menuHover; }
                Event.current.Use();
            }
            if (Event.current.type != EventType.Repaint) { return; }
            EnsureMenuTextures();
            GUI.DrawTexture(new Rect(center.x - radius, center.y - radius, diameter, diameter),
                MenuTextures[_menuHover + 1]);
            if (_menuStyle == null || !HudStyle.IsCurrent(_menuStyle) || _menuStyleScale != scale)
            {
                _menuStyleScale = scale;
                _menuStyle = HudStyle.Label(14f * scale, TextAnchor.MiddleCenter);
                _menuStyle.fontStyle = FontStyle.Bold;
            }

            for (int i = 0; i < MenuActions.Length; i++)
            {
                float angle = i * MenuSectorAngle * Mathf.Deg2Rad;
                Vector2 at = center + new Vector2(Mathf.Sin(angle), -Mathf.Cos(angle)) * radius * 0.65f;
                HudStyle.Text(new Rect(at.x - 75f * scale, at.y - 19f * scale, 150f * scale, 38f * scale),
                    MenuNames[(int)MenuActions[i]], _menuStyle, Color.white, 1f);
            }
            HudStyle.Text(new Rect(center.x - 50f * scale, center.y - 12f * scale, 100f * scale, 24f * scale),
                "SQUAD", _menuStyle, Color.white, 1f);
        }

        private static int MenuSector(float angle)
        {
            return Mathf.FloorToInt(Mathf.Repeat(angle + MenuSectorAngle * 0.5f, 360f) / MenuSectorAngle);
        }

        private static void EnsureMenuTextures()
        {
            if (MenuTextures[0] != null) { return; }
            const int size = 256;
            for (int selected = -1; selected < MenuActions.Length; selected++)
            {
                var pixels = new Color32[size * size];
                for (int y = 0; y < size; y++)
                {
                    for (int x = 0; x < size; x++)
                    {
                        float dx = x - size * 0.5f;
                        float dy = y - size * 0.5f;
                        float distance = Mathf.Sqrt(dx * dx + dy * dy) / (size * 0.5f);
                        if (distance > 0.99f) { continue; }
                        float angle = Mathf.Atan2(dx, dy) * Mathf.Rad2Deg;
                        int sector = MenuSector(angle);
                        bool border = distance > 0.975f || (distance > 0.28f &&
                            Mathf.Abs(Mathf.DeltaAngle(sector * MenuSectorAngle, angle)) > MenuSectorAngle * 0.5f - 2f);
                        Color32 color = distance < 0.28f ? new Color32(18, 24, 29, 235) :
                            border ? new Color32(180, 195, 200, 230) :
                            sector == selected ? new Color32(75, 125, 105, 235) : new Color32(22, 33, 39, 220);
                        pixels[y * size + x] = color;
                    }
                }
                var texture = new Texture2D(size, size, TextureFormat.RGBA32, false);
                texture.hideFlags = HideFlags.HideAndDontSave;
                texture.SetPixels32(pixels);
                texture.Apply();
                MenuTextures[selected + 1] = texture;
            }
        }
    }
}
