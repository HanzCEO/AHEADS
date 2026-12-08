using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace MissionGunner
{
    internal sealed class AheadsInputSection : MonoBehaviour
    {
        private sealed class Row
        {
            internal AheadsInput.Mapping Mapping;
            internal Button Button;
            internal Text Binding;
            internal Text Warning;
            internal LayoutElement WarningLayout;
        }

        private static readonly KeyCode[] Keys = (KeyCode[])Enum.GetValues(typeof(KeyCode));
        private static readonly MethodInfo CancelNativeRebind = AccessTools.Method(typeof(SteelInputBinder), "CancelRebind");
        private static AheadsInputSection _instance;
        private static int _captureEnded = -1;
        private readonly List<Row> _rows = new List<Row>();
        private readonly List<GameObject> _section = new List<GameObject>();
        private readonly Dictionary<SteelInput.KeyBinds, string> _nativeNames = new Dictionary<SteelInput.KeyBinds, string>();
        private Options _options;
        private ScrollRect _scroll;
        private SteelInputBinder[] _nativeBinders;
        private Text _instructions;
        private LayoutElement _instructionLayout;
        private Row _listening;
        private int _captureStarted;
        private KeyCode _modifier;
        private int _capturedMouse = -1;
        private int _mouseReleased = -1;
        private float _width = -1f;
        private bool _refresh;

        internal static bool BlocksPause
        {
            get { return _captureEnded == Time.frameCount || (_instance != null && _instance._listening != null); }
        }

        [HarmonyPatch(typeof(Options), "OpenTab")]
        private static class InputTab
        {
            private static void Postfix(Options __instance)
            {
                if (__instance.inputOptions == null || !__instance.inputOptions.enabled)
                {
                    if (_instance != null) { _instance.CancelCapture(); }
                    return;
                }
                var section = __instance.GetComponent<AheadsInputSection>();
                if (section == null)
                {
                    section = __instance.gameObject.AddComponent<AheadsInputSection>();
                    section._options = __instance;
                    section.Build();
                }
                section._refresh = true;
            }
        }

        [HarmonyPatch(typeof(SteelInputBinder), "UpdateLabels")]
        private static class NativeBindingChanged
        {
            private static void Postfix()
            {
                if (_instance != null) { _instance._refresh = true; }
            }
        }

        [HarmonyPatch]
        private static class NativeRebindStarted
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(SteelInputBinder), "PositiveRebind");
                yield return AccessTools.Method(typeof(SteelInputBinder), "NegativeRebind");
            }

            private static void Prefix()
            {
                if (_instance != null) { _instance.CancelCapture(); }
            }
        }

        internal static void RemoveSection()
        {
            if (_instance != null)
            {
                _instance.CancelCapture();
                Destroy(_instance);
            }
        }

        private void OnDestroy()
        {
            foreach (var row in _section)
            {
                if (row != null) { Destroy(row); }
            }
            if (_instance == this) { _instance = null; }
        }

        private void OnDisable() { CancelCapture(); }

        private void Build()
        {
            _nativeBinders = _options.inputOptions.GetComponentsInChildren<SteelInputBinder>(true);
            var template = _nativeBinders.FirstOrDefault(binder => binder.onlyPositive &&
                binder.input == SteelInput.KeyBinds.Reload) ?? _nativeBinders.FirstOrDefault(binder => binder.onlyPositive);
            _scroll = template != null ? template.GetComponentInParent<ScrollRect>() : null;
            if (_scroll == null || _scroll.content == null || template.transform.parent != _scroll.content)
            {
                MissionGunnerPlugin.Log.LogWarning("AHEADS could not find the native Inputs list.");
                return;
            }

            // Use the game's own heading, note, and positive-only binding row from this list.
            Text[] nativeText = _scroll.content.Cast<Transform>().Select(child => child.GetComponent<Text>())
                .Where(text => text != null && text.GetComponent<SteelInputBinder>() == null &&
                    text.GetComponentInChildren<Selectable>() == null).ToArray();
            var heading = nativeText.FirstOrDefault(text => text.name == "RS Development Header") ?? nativeText.FirstOrDefault();
            var note = nativeText.FirstOrDefault(text => text.name == "Text") ?? heading;
            if (heading == null)
            {
                MissionGunnerPlugin.Log.LogWarning("AHEADS could not find a native Inputs heading.");
                return;
            }

            foreach (var binder in _nativeBinders)
            {
                var label = binder.GetComponent<Text>();
                if (label != null && !string.IsNullOrEmpty(label.text)) { _nativeNames[binder.input] = label.text; }
            }

            Clone(heading.gameObject, "AHEADS").GetComponent<Text>().text = "AHEADS";
            _instructions = Clone(note.gameObject, "AHEADS binding instructions").GetComponent<Text>();
            _instructions.text = "Select a binding and press a key or chord. Click the active binding to assign a mouse button. " +
                "Right-click to clear a binding or middle-click to restore its default.";
            _instructionLayout = _instructions.gameObject.AddComponent<LayoutElement>();

            foreach (var mapping in AheadsInput.Mappings)
            {
                var nativeRow = Clone(template.gameObject, mapping.Label);
                var binder = nativeRow.GetComponent<SteelInputBinder>();
                binder.enabled = false;
                Destroy(binder);
                nativeRow.GetComponent<Text>().text = mapping.Label;

                var button = nativeRow.GetComponentInChildren<Button>();
                button.onClick = new Button.ButtonClickedEvent();
                var row = new Row { Mapping = mapping, Button = button, Binding = button.GetComponentInChildren<Text>() };
                button.onClick.AddListener(() => BeginCapture(row));
                button.gameObject.AddComponent<AheadsInputPointer>().Click = data => BindingClick(row, data);

                row.Warning = Clone(note.gameObject, mapping.Label + " shared binding").GetComponent<Text>();
                row.WarningLayout = row.Warning.gameObject.AddComponent<LayoutElement>();
                row.Warning.gameObject.SetActive(false);
                _rows.Add(row);
            }
            _instance = this;
        }

        private GameObject Clone(GameObject template, string name)
        {
            var clone = Instantiate(template, _scroll.content, false);
            clone.name = name;
            clone.SetActive(true);
            _section.Add(clone);
            return clone;
        }

        private static void SizeNote(Text note, LayoutElement layout)
        {
            note.horizontalOverflow = HorizontalWrapMode.Wrap;
            note.verticalOverflow = VerticalWrapMode.Overflow;
            float height = Mathf.Max(note.fontSize, Mathf.Ceil(note.preferredHeight)) + 4f;
            layout.minHeight = layout.preferredHeight = height;
            note.rectTransform.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, height);
        }

        private string NativeName(SteelInput.KeyBinds input)
        {
            string label;
            return _nativeNames.TryGetValue(input, out label) ? label : null;
        }

        private void Refresh()
        {
            foreach (var row in _rows)
            {
                if (row != _listening) { row.Binding.text = AheadsInput.Label(row.Mapping.Action, nativeStyle: true); }
                row.Warning.text = AheadsInput.Conflicts(row.Mapping.Action, NativeName);
                bool shared = row.Warning.text.Length > 0;
                row.Warning.gameObject.SetActive(shared);
                if (shared) { SizeNote(row.Warning, row.WarningLayout); }
            }
            SizeNote(_instructions, _instructionLayout);
            LayoutRebuilder.MarkLayoutForRebuild(_scroll.content);
        }

        private void BeginCapture(Row row)
        {
            if (IgnorePointer()) { return; }
            CancelCapture();
            if (CancelNativeRebind != null)
            {
                foreach (var binder in _nativeBinders)
                {
                    if (binder != null) { CancelNativeRebind.Invoke(binder, null); }
                }
            }
            _listening = row;
            _captureStarted = Time.frameCount;
            _modifier = KeyCode.None;
            row.Button.interactable = false;
            row.Binding.text = "Press a button";
            if (EventSystem.current != null) { EventSystem.current.SetSelectedGameObject(null); }
        }

        private void BindingClick(Row row, PointerEventData data)
        {
            if (_listening != null || IgnorePointer()) { return; }
            if (data.button == PointerEventData.InputButton.Right)
            {
                AheadsInput.Set(row.Mapping, new KeyboardShortcut(KeyCode.None));
            }
            else if (data.button == PointerEventData.InputButton.Middle) { AheadsInput.Reset(row.Mapping); }
            else { return; }
            _refresh = true;
        }

        private bool IgnorePointer() { return _capturedMouse >= 0 || _mouseReleased == Time.frameCount; }

        private void CancelCapture()
        {
            if (_listening == null) { return; }
            if (_listening.Button != null) { _listening.Button.interactable = true; }
            _listening = null;
            _captureEnded = Time.frameCount;
            _refresh = true;
        }

        private void Capture()
        {
            if (!Application.isFocused || Time.frameCount == _captureStarted) { return; }
            if (Input.GetKeyDown(KeyCode.Escape))
            {
                CancelCapture();
                return;
            }
            if (Input.anyKeyDown)
            {
                foreach (var key in Keys)
                {
                    if (key == KeyCode.None || !Input.GetKeyDown(key)) { continue; }
                    if (AheadsInput.ModifierGroup(key) != KeyCode.None)
                    {
                        _modifier = key;
                        continue;
                    }
                    if (key >= KeyCode.Mouse0 && key <= KeyCode.Mouse6)
                    {
                        var canvas = _options.inputOptions;
                        var camera = canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera;
                        if (!RectTransformUtility.RectangleContainsScreenPoint((RectTransform)_listening.Button.transform,
                            Input.mousePosition, camera)) { continue; }
                        if (_scroll.viewport != null && !RectTransformUtility.RectangleContainsScreenPoint(_scroll.viewport,
                            Input.mousePosition, camera)) { continue; }
                        _capturedMouse = (int)key - (int)KeyCode.Mouse0;
                    }
                    var modifiers = AheadsInput.ModifierKeys.Where(Input.GetKey)
                        .Select(AheadsInput.ModifierGroup).Distinct().ToArray();
                    AheadsInput.Set(_listening.Mapping, new KeyboardShortcut(key, modifiers));
                    CancelCapture();
                    return;
                }
            }
            if (_modifier != KeyCode.None && Input.GetKeyUp(_modifier))
            {
                AheadsInput.Set(_listening.Mapping, new KeyboardShortcut(_modifier));
                CancelCapture();
            }
        }

        private void Update()
        {
            if (_capturedMouse >= 0 && !Input.GetKey((KeyCode)((int)KeyCode.Mouse0 + _capturedMouse)))
            {
                _capturedMouse = -1;
                _mouseReleased = Time.frameCount;
            }
            if (_rows.Count == 0 || Options.instance != _options || !Options.IsOpen() || !_options.inputOptions.enabled)
            {
                CancelCapture();
                return;
            }
            if (_listening != null) { Capture(); }
            float width = _scroll.content.rect.width;
            if (!_refresh && Mathf.Approximately(width, _width)) { return; }
            _width = width;
            _refresh = false;
            Refresh();
        }
    }

    internal sealed class AheadsInputPointer : MonoBehaviour, IPointerClickHandler
    {
        internal Action<PointerEventData> Click;
        public void OnPointerClick(PointerEventData data) { Click(data); }
    }
}
