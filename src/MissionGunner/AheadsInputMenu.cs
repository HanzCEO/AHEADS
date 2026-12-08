using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace MissionGunner
{
    internal sealed class AheadsInputMenu : MonoBehaviour
    {
        private sealed class Row
        {
            internal AheadsInput.Mapping Mapping;
            internal Image Surface;
            internal Text Name;
            internal Text Warning;
            internal Text Binding;
            internal Button Unbind;
            internal Button Default;
        }

        private static readonly KeyCode[] Keys = (KeyCode[])Enum.GetValues(typeof(KeyCode));
        private static AheadsInputMenu _instance;
        private static int _closedFrame = -1;
        private readonly List<Row> _rows = new List<Row>();
        private Options _options;
        private Button _entry;
        private TacticalOverlay _overlay;
        private Image _panel;
        private Text _heading;
        private Text _description;
        private Button _back;
        private ScrollRect _scroll;
        private RectTransform _content;
        private Scrollbar _bar;
        private Image _capture;
        private Image _captureArea;
        private Text _captureText;
        private Button _cancel;
        private AheadsInput.Mapping _listening;
        private int _startFrame;
        private KeyCode _alone;
        private bool _open;
        private bool _dirty;

        internal static bool BlocksPause { get { return _closedFrame == Time.frameCount || IsOpen; } }
        private static bool IsOpen { get { return _instance != null && _instance._open; } }

        [HarmonyPatch(typeof(Options), "OpenTab")]
        private static class InputTab
        {
            private static void Postfix(Options __instance)
            {
                if (__instance.inputOptions == null) { return; }
                if (!__instance.inputOptions.enabled)
                {
                    if (IsOpen) { _instance.Hide(); }
                    return;
                }
                if (_instance != null && _instance._options == __instance) { return; }
                var menu = __instance.gameObject.AddComponent<AheadsInputMenu>();
                menu._options = __instance;
                _instance = menu;
                menu.AddEntry();
            }
        }

        internal static void DestroyMenu()
        {
            if (_instance != null)
            {
                _instance.Hide();
                Destroy(_instance);
            }
        }

        private void AddEntry()
        {
            var parent = (RectTransform)_options.inputOptions.transform;
            _entry = MakeButton(parent, "AHEADS", Show);
            var rect = (RectTransform)_entry.transform;
            rect.anchorMin = rect.anchorMax = rect.pivot = Vector2.one;
            rect.anchoredPosition = new Vector2(-18f, -16f);
            rect.sizeDelta = new Vector2(156f, 36f);
        }

        private void Show()
        {
            if (_overlay == null || _overlay.Root == null) { Build(); }
            var cancelNativeBind = AccessTools.Method(typeof(SteelInputBinder), "CancelRebind");
            if (cancelNativeBind != null)
            {
                foreach (var native in _options.inputOptions.GetComponentsInChildren<SteelInputBinder>())
                {
                    cancelNativeBind.Invoke(native, null);
                }
            }
            _open = true;
            _dirty = true;
            _overlay.Open();
            _content.anchoredPosition = Vector2.zero;
            RefreshRows();
        }

        private void Hide()
        {
            if (_open) { _closedFrame = Time.frameCount; }
            _open = false;
            _listening = null;
            if (_capture != null) { _capture.gameObject.SetActive(false); }
            if (_overlay != null) { _overlay.Hide(); }
        }

        private void OnDestroy()
        {
            if (_overlay != null) { _overlay.Destroy(); }
            if (_entry != null) { Destroy(_entry.gameObject); }
            if (_instance == this) { _instance = null; }
        }

        private void Build()
        {
            _overlay = new TacticalOverlay("AHEADS input settings", HudLayers.InventoryOrder + 100, true);
            var root = _overlay.Root;
            var scrim = TacticalOverlay.Block(root, "Settings backdrop", new Color32(5, 10, 12, 225), true);
            TacticalOverlay.Stretch(scrim.rectTransform);
            _panel = TacticalOverlay.Block(root, "AHEADS input bindings", new Color32(21, 29, 32, 255));
            var parent = _panel.rectTransform;
            _heading = TacticalOverlay.SingleLine(parent, "AHEADS inputs", 30, TacticalOverlay.Paper, TextAnchor.MiddleLeft, true);
            _heading.text = "AHEADS inputs";
            _description = TacticalOverlay.Label(parent, "Instructions", 15, TacticalOverlay.Muted, TextAnchor.MiddleLeft);
            _description.text = "Select a binding to change it. Shared keys are allowed and changes save immediately.";
            _back = MakeButton(parent, "Back to Inputs", Hide);

            var surface = TacticalOverlay.Block(parent, "Binding list", TacticalOverlay.Well, true);
            _scroll = surface.gameObject.AddComponent<ScrollRect>();
            var viewport = TacticalOverlay.Node(surface.rectTransform, "Viewport");
            TacticalOverlay.Stretch(viewport);
            viewport.gameObject.AddComponent<RectMask2D>();
            _content = TacticalOverlay.Node(viewport, "Bindings");
            _scroll.viewport = viewport;
            _scroll.content = _content;
            _scroll.horizontal = false;
            _scroll.inertia = false;
            _scroll.movementType = ScrollRect.MovementType.Clamped;
            _scroll.scrollSensitivity = 38f;
            var track = TacticalOverlay.Block(parent, "Scroll track", TacticalOverlay.Well, true);
            var handleArea = TacticalOverlay.Node(track.rectTransform, "Handle area");
            TacticalOverlay.Stretch(handleArea);
            var thumb = TacticalOverlay.Block(handleArea, "Scroll handle", TacticalOverlay.Hover, true);
            TacticalOverlay.Stretch(thumb.rectTransform);
            _bar = track.gameObject.AddComponent<Scrollbar>();
            _bar.direction = Scrollbar.Direction.BottomToTop;
            _bar.handleRect = thumb.rectTransform;
            _bar.targetGraphic = thumb;
            _scroll.verticalScrollbar = _bar;

            foreach (var mapping in AheadsInput.Mappings)
            {
                var row = new Row { Mapping = mapping };
                var background = TacticalOverlay.Block(_content, mapping.Label, TacticalOverlay.Tile);
                row.Surface = background;
                row.Name = TacticalOverlay.SingleLine(background.rectTransform, "Action", 17, TacticalOverlay.Paper, TextAnchor.MiddleLeft);
                row.Name.text = mapping.Label;
                row.Warning = TacticalOverlay.Label(background.rectTransform, "Shared binding", 14, TacticalOverlay.Accent, TextAnchor.UpperLeft);
                row.Binding = MakeButton(background.rectTransform, "", () => BeginCapture(row.Mapping)).GetComponentInChildren<Text>();
                row.Default = MakeButton(background.rectTransform, "Default", () =>
                {
                    AheadsInput.Reset(row.Mapping);
                    RefreshRows();
                });
                row.Unbind = MakeButton(background.rectTransform, "Unbind", () =>
                {
                    AheadsInput.Set(row.Mapping, new KeyboardShortcut(KeyCode.None));
                    RefreshRows();
                });
                _rows.Add(row);
            }

            _capture = TacticalOverlay.Block(root, "Rebind backdrop", new Color32(5, 10, 12, 237), true);
            TacticalOverlay.Stretch(_capture.rectTransform);
            _captureArea = TacticalOverlay.Block(_capture.rectTransform, "Key capture", new Color32(37, 52, 56, 255), true);
            _captureText = TacticalOverlay.Label(_captureArea.rectTransform, "Capture prompt", 20, TacticalOverlay.Paper, TextAnchor.MiddleCenter);
            TacticalOverlay.Stretch(_captureText.rectTransform);
            _cancel = MakeButton(_capture.rectTransform, "Cancel", EndCapture);
            _capture.gameObject.SetActive(false);
        }

        private static Button MakeButton(RectTransform parent, string value, Action click)
        {
            var image = TacticalOverlay.Block(parent, value, TacticalOverlay.Well, true);
            var button = image.gameObject.AddComponent<Button>();
            button.targetGraphic = image;
            var text = TacticalOverlay.SingleLine(image.rectTransform, "Label", 15, TacticalOverlay.Paper, TextAnchor.MiddleCenter);
            TacticalOverlay.Stretch(text.rectTransform);
            text.text = value;
            button.onClick.AddListener(() => click());
            return button;
        }

        private void RefreshRows()
        {
            foreach (var row in _rows)
            {
                row.Binding.text = AheadsInput.Label(row.Mapping.Action);
                row.Warning.text = AheadsInput.Conflicts(row.Mapping.Action);
            }
            _dirty = true;
        }

        private void Layout()
        {
            Rect safe = _overlay.Safe;
            float width = Mathf.Min(890f, safe.width - 24f);
            float height = Mathf.Min(735f, safe.height - 24f);
            TacticalOverlay.Place(_panel.rectTransform, new Rect(safe.center.x - width / 2f, safe.center.y - height / 2f, width, height));
            TacticalOverlay.Place(_heading.rectTransform, new Rect(18f, 12f, width - 179f, 44f));
            TacticalOverlay.Place((RectTransform)_back.transform, new Rect(width - 155f, 14f, 137f, 38f));
            TacticalOverlay.Place(_description.rectTransform, new Rect(18f, 59f, width - 36f, 37f));
            float listWidth = width - 48f;
            TacticalOverlay.Place((RectTransform)_scroll.transform, new Rect(18f, 101f, listWidth, height - 119f));
            TacticalOverlay.Place((RectTransform)_bar.transform, new Rect(width - 27f, 101f, 9f, height - 119f));

            float rowWidth = listWidth - 8f;
            float bindingWidth = Mathf.Clamp(rowWidth * 0.24f, 96f, 215f);
            float bindingX = rowWidth - 154f - bindingWidth;
            float offset = 4f;
            foreach (var row in _rows)
            {
                TacticalOverlay.Place(row.Name.rectTransform, new Rect(10f, 4f, bindingX - 18f, 34f));
                TacticalOverlay.Place((RectTransform)row.Binding.transform.parent, new Rect(bindingX, 5f, bindingWidth, 32f));
                TacticalOverlay.Place((RectTransform)row.Unbind.transform, new Rect(rowWidth - 148f, 5f, 67f, 32f));
                TacticalOverlay.Place((RectTransform)row.Default.transform, new Rect(rowWidth - 75f, 5f, 67f, 32f));
                TacticalOverlay.Place(row.Warning.rectTransform, new Rect(10f, 40f, rowWidth - 20f, 50f));
                float note = row.Warning.text.Length == 0 ? 0f : Mathf.Ceil(row.Warning.preferredHeight) + 6f;
                TacticalOverlay.Place(row.Warning.rectTransform, new Rect(10f, 40f, rowWidth - 20f, note));
                TacticalOverlay.Place(row.Surface.rectTransform, new Rect(4f, offset, rowWidth, 42f + note));
                offset += 46f + note;
            }
            _content.sizeDelta = new Vector2(listWidth, offset);
            float captureWidth = Mathf.Min(480f, safe.width - 32f);
            TacticalOverlay.Place(_captureArea.rectTransform, new Rect(safe.center.x - captureWidth / 2f,
                safe.center.y - 90f, captureWidth, 116f));
            TacticalOverlay.Place((RectTransform)_cancel.transform, new Rect(safe.center.x - 60f, safe.center.y + 40f, 120f, 37f));
        }

        private void BeginCapture(AheadsInput.Mapping mapping)
        {
            _listening = mapping;
            _startFrame = Time.frameCount;
            _alone = KeyCode.None;
            _captureText.text = mapping.Label + "\nPress a key or chord, or click here to bind a mouse button.";
            _capture.gameObject.SetActive(true);
            if (EventSystem.current != null) { EventSystem.current.SetSelectedGameObject(null); }
        }

        private void EndCapture()
        {
            _listening = null;
            _capture.gameObject.SetActive(false);
            RefreshRows();
        }

        private void Capture()
        {
            if (_startFrame == Time.frameCount || !Application.isFocused) { return; }
            if (Input.anyKeyDown)
            {
                foreach (var key in Keys)
                {
                    if (key == KeyCode.None || !Input.GetKeyDown(key)) { continue; }
                    if (AheadsInput.ModifierGroup(key) != KeyCode.None)
                    {
                        _alone = key;
                        continue;
                    }
                    if (key >= KeyCode.Mouse0 && key <= KeyCode.Mouse6 &&
                        !RectTransformUtility.RectangleContainsScreenPoint(_captureArea.rectTransform, Input.mousePosition)) { continue; }
                    var modifiers = new List<KeyCode>();
                    foreach (var modifier in AheadsInput.ModifierKeys)
                    {
                        if (Input.GetKey(modifier) && !modifiers.Contains(AheadsInput.ModifierGroup(modifier)))
                        {
                            modifiers.Add(AheadsInput.ModifierGroup(modifier));
                        }
                    }
                    AheadsInput.Set(_listening, new KeyboardShortcut(key, modifiers.ToArray()));
                    EndCapture();
                    return;
                }
            }
            if (_alone != KeyCode.None && Input.GetKeyUp(_alone))
            {
                AheadsInput.Set(_listening, new KeyboardShortcut(_alone));
                EndCapture();
            }
        }

        private void Update()
        {
            if (!_open) { return; }
            if (Options.instance != _options || !Options.IsOpen() || !_options.inputOptions.enabled)
            {
                Hide();
                return;
            }
            if (_overlay.Update(780f, 590f) || _dirty)
            {
                Layout();
                _dirty = false;
            }
            if (_listening != null) { Capture(); }
            else if (Input.GetKeyDown(KeyCode.Escape)) { Hide(); }
        }
    }
}
