using System;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.UI;

namespace MissionGunner
{
    internal static partial class Lltb
    {
        internal static Mutators.Setting<KeyboardShortcut> CommandMenuKey;
        internal const string OverrideCommandId = "overrideNativeCommand";
        internal static bool OverrideVanillaCommand
        {
            get
            {
                var player = LocalPlayer.actor;
                return player != null && !player.dead && On && CommandsEnabled != null && CommandsEnabled.Value &&
                    Mutators.Bool(Mutators.Feature.Brotherhood, OverrideCommandId, false) &&
                    HudLayers.NativeScreen == HudScreen.Gameplay;
            }
        }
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
        private static int _cancelCommandMenuFrame = -1;
        private static string _menuLayout;
        private static CommandMenuView _commandView;
        internal static bool CommandPaletteOpen { get { return _commandMenuOpen; } }

        private static void TickCommandMenu()
        {
            var fps = LocalPlayer.controller;
            HudScreen screen = HudLayers.Foreground;
            bool valid = On && CommandsEnabled != null && CommandsEnabled.Value &&
                fps != null && fps.inputEnabled && (screen == HudScreen.Gameplay || screen == HudScreen.CommandPalette);

            if (!valid || (_commandMenuOpen && (fps != _menuController || _commandView == null || _commandView.Overlay.Root == null)))
            {
                CloseCommandMenu();
                return;
            }

            if (_commandMenuOpen)
            {
                if (Input.GetKeyDown(KeyCode.Escape) || CommandMenuPressed())
                {
                    _cancelCommandMenuFrame = Time.frameCount;
                    CloseCommandMenu();
                    return;
                }
                _menuHover = _commandView.Update(Input.mousePosition);
                if (Input.GetMouseButtonDown(0)) { _menuPending = _menuHover; }
                if (_menuPending >= 0 && !Input.GetMouseButton(0))
                {
                    if (_menuHover == _menuPending)
                    {
                        MenuAction action = MenuActions[_menuPending];
                        CloseCommandMenu();
                        RunMenuAction(action);
                    }
                    _menuPending = -1;
                }
                return;
            }

            if (!Inventory.BackpackClosedThisFrame && !fps.IsCursorFree() && CommandMenuPressed())
            {
                ParseMenuLayout();
                if (_commandView == null || _commandView.Overlay.Root == null) { _commandView = new CommandMenuView(); }
                _commandView.Open();
                _menuController = fps;
                _savedCursorOverride = fps.unlockCursorRavenscriptOverride;
                fps.unlockCursorRavenscriptOverride = true;
                _commandMenuOpen = true;
                _menuHover = -1;
                _menuPending = -1;
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
                _menuHover = _commandView.Update(Input.mousePosition);
            }
        }

        private static bool CommandMenuPressed()
        {
            if (OverrideVanillaCommand && SteelInput.GetInput(SteelInput.KeyBinds.Call).GetButtonDown()) { return true; }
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

        internal static void CloseCommandMenu()
        {
            if (_menuController != null && _commandMenuOpen)
            {
                _menuController.unlockCursorRavenscriptOverride = _savedCursorOverride;
            }
            _menuController = null;
            _commandMenuOpen = false;
            _menuHover = -1;
            _menuPending = -1;
            if (_commandView != null) { _commandView.Overlay.Hide(); }
        }

        internal static bool CancelCommandMenuFromPause()
        {
            if (_cancelCommandMenuFrame == Time.frameCount) { return true; }
            if (!_commandMenuOpen) { return false; }
            _cancelCommandMenuFrame = Time.frameCount;
            CloseCommandMenu();
            return true;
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

        private sealed class CommandMenuView
        {
            internal readonly TacticalOverlay Overlay = new TacticalOverlay("MissionGunner.CommandPalette",
                HudLayers.CommandPaletteOrder, false);
            private readonly RawImage _wheel;
            private readonly RawImage _highlight;
            private readonly RawImage[] _icons = new RawImage[MenuActions.Length];
            private readonly Text[] _labels = new Text[MenuActions.Length];
            private readonly Text _title;
            private readonly Text _hint;
            private readonly Image _rule;
            private readonly Text _cancel;
            private Rect _previousSafe;
            private Vector2 _center;
            private float _radius;
            private int _highlighted = -1;
            private float _highlightAlpha;

            internal CommandMenuView()
            {
                EnsureMenuTextures();
                var root = Overlay.Root;
                var tint = TacticalOverlay.Gradient(root, "Scene tint", new Color32(9, 15, 18, 92));
                TacticalOverlay.Stretch(tint.rectTransform);
                _wheel = Picture("Wedges", _menuWheel);
                _highlight = Picture("Active wedge", _menuHighlight);
                _highlight.rectTransform.pivot = Vector2.one * 0.5f;
                for (int i = 0; i < _icons.Length; i++)
                {
                    _icons[i] = Picture("Command glyph", null);
                    _labels[i] = TacticalOverlay.Label(root, "Order", 16, TacticalOverlay.Paper,
                        TextAnchor.MiddleCenter, true);
                }
                _title = TacticalOverlay.SingleLine(root, "Title", 22, TacticalOverlay.Paper,
                    TextAnchor.MiddleCenter, true);
                _title.text = "Squad orders";
                _rule = TacticalOverlay.Block(root, "Divider", TacticalOverlay.Hairline);
                _hint = TacticalOverlay.Label(root, "Description", 14, TacticalOverlay.Muted, TextAnchor.MiddleCenter);
                _cancel = TacticalOverlay.SingleLine(root, "Close shortcut", 14, TacticalOverlay.Muted, TextAnchor.MiddleCenter);
                _cancel.text = "ESC  Close";
            }

            private RawImage Picture(string name, Texture texture)
            {
                var image = TacticalOverlay.Node(Overlay.Root, name).gameObject.AddComponent<RawImage>();
                image.texture = texture;
                image.raycastTarget = false;
                return image;
            }

            internal void Open()
            {
                Overlay.Open();
                _highlighted = -1;
                _highlightAlpha = 0f;
                for (int i = 0; i < _icons.Length; i++)
                {
                    int action = (int)MenuActions[i];
                    _icons[i].texture = _menuIcons[action];
                    _labels[i].text = MenuNames[action];
                }
            }

            internal int Update(Vector2 screen)
            {
                Overlay.Update(800f, 620f);
                var safe = Overlay.Safe;
                if (safe != _previousSafe)
                {
                    _previousSafe = safe;
                    Layout(safe);
                }
                int hover = MenuHit((Overlay.Pointer(screen) - _center) / _radius);
                if (hover >= 0 && hover != _highlighted)
                {
                    _highlighted = hover;
                    _highlightAlpha = 0.45f;
                    _highlight.rectTransform.localRotation = Quaternion.Euler(0f, 0f, -hover * MenuSectorAngle);
                }
                _highlightAlpha = Mathf.MoveTowards(_highlightAlpha, hover >= 0 ? 1f : 0f, 12f * Time.unscaledDeltaTime);
                _highlight.color = new Color(1f, 1f, 1f, _highlightAlpha);
                for (int i = 0; i < _icons.Length; i++)
                {
                    _icons[i].color = i == hover ? TacticalOverlay.Accent : TacticalOverlay.Muted;
                    _labels[i].color = i == hover ? Color.white : (Color)TacticalOverlay.Paper;
                }
                _hint.text = hover >= 0 ? MenuHints[(int)MenuActions[hover]] : "Select an order";
                return hover;
            }

            private void Layout(Rect safe)
            {
                _center = safe.center;
                _radius = Mathf.Min(236f, safe.width * 0.43f, safe.height * 0.39f);
                float unit = _radius / 236f;
                float diameter = _radius * 2f;
                TacticalOverlay.Place(_wheel.rectTransform, CenteredMenuRect(_center, diameter, diameter));
                _highlight.rectTransform.anchoredPosition = new Vector2(_center.x, -_center.y);
                _highlight.rectTransform.sizeDelta = new Vector2(diameter, diameter);
                for (int i = 0; i < _icons.Length; i++)
                {
                    Vector2 direction = WheelDirection(i * MenuSectorAngle);
                    Vector2 at = _center + new Vector2(direction.x, -direction.y) * _radius * 0.72f;
                    TacticalOverlay.Place(_icons[i].rectTransform, CenteredMenuRect(at - Vector2.up * (18f * unit),
                        35f * unit, 35f * unit));
                    TacticalOverlay.Place(_labels[i].rectTransform, CenteredMenuRect(at + Vector2.up * (17f * unit),
                        129f * unit, 42f * unit));
                }
                TacticalOverlay.Place(_title.rectTransform, CenteredMenuRect(_center - Vector2.up * (22f * unit),
                    158f * unit, 35f * unit));
                TacticalOverlay.Place(_rule.rectTransform, CenteredMenuRect(_center - Vector2.up * (1f * unit),
                    76f * unit, 1f));
                TacticalOverlay.Place(_hint.rectTransform, CenteredMenuRect(_center + Vector2.up * (24f * unit),
                    147f * unit, 44f * unit));
                TacticalOverlay.Place(_cancel.rectTransform, CenteredMenuRect(_center + Vector2.up * (_radius + 27f * unit),
                    132f * unit, 28f * unit));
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
