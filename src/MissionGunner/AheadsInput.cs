using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;

namespace MissionGunner
{
    internal static class AheadsInput
    {
        internal enum Action
        {
            Inventory, Pickup, Scavenge, Rotate, UseItem,
            CommandWheel, ConfirmOrder, Cover, SupportGunner, BreakContact, PlatoonSupport,
            FieldMap, MapHold, MapSupport, MapMarker,
            Visor, Freelook, BlindFire, SteadyAim, Aid, Dismiss
        }

        internal sealed class Mapping
        {
            internal Action Action;
            internal string Label;
            internal Func<KeyboardShortcut> Default;
            internal ConfigEntry<string> Saved;
            internal Func<KeyboardShortcut> Legacy;
            internal string LastValue;
            internal KeyboardShortcut Parsed;

            internal bool DefaultSelected { get { return string.IsNullOrEmpty(Saved.Value) || Saved.Value == DefaultValue; } }

            internal KeyboardShortcut Shortcut
            {
                get
                {
                    string value = Saved.Value;
                    if (DefaultSelected) { return string.IsNullOrEmpty(value) && Legacy != null ? Legacy() : Default(); }
                    if (value != LastValue)
                    {
                        LastValue = value;
                        Parsed = Parse(value, Default());
                    }
                    return Parsed;
                }
            }
        }

        private const string DefaultValue = "Default";
        private const string Section = "Input bindings";
        private static ConfigFile _config;
        private static readonly List<Mapping> Items = new List<Mapping>();
        private static readonly Dictionary<Action, Mapping> ByAction = new Dictionary<Action, Mapping>();
        private static readonly Regex WordBoundary = new Regex("(?<=[a-z])(?=[A-Z0-9])|(?<=[A-Z])(?=[A-Z][a-z])");
        private static readonly SteelInput.KeyBinds[] NativeActions = (SteelInput.KeyBinds[])Enum.GetValues(typeof(SteelInput.KeyBinds));
        internal static readonly KeyCode[] ModifierKeys =
        {
            KeyCode.LeftShift, KeyCode.RightShift, KeyCode.LeftControl, KeyCode.RightControl,
            KeyCode.LeftAlt, KeyCode.RightAlt, KeyCode.LeftCommand, KeyCode.RightCommand
        };
        internal static IList<Mapping> Mappings { get { return Items; } }

        internal static void Bind(ConfigFile config)
        {
            _config = config;
            Items.Clear();
            ByAction.Clear();
            Add(config, Action.Inventory, "Open inventory", KeyCode.T, () => Inventory.LegacyInput(true));
            Add(config, Action.Pickup, "Pick up or drop item", KeyCode.F, () => Inventory.LegacyInput(false));
            Add(config, Action.Scavenge, "Take ammunition", () => AddModifier(Action.Pickup, KeyCode.LeftAlt));
            Add(config, Action.Rotate, "Rotate dragged item", KeyCode.R);
            Add(config, Action.UseItem, "Use highlighted inventory item", KeyCode.Mouse1);
            Add(config, Action.CommandWheel, "Toggle squad command wheel", KeyCode.B,
                Legacy(config, Mutators.Feature.Brotherhood, "ordersCommandMenuKey", "Fire team orders", "Command menu key", KeyCode.B));
            Add(config, Action.ConfirmOrder, "Confirm squad wheel order", KeyCode.Mouse0);
            Add(config, Action.Cover, "Cover me", KeyCode.H,
                Legacy(config, Mutators.Feature.Brotherhood, "ordersCoverKey", "Fire team orders", "Cover me", KeyCode.H));
            Add(config, Action.SupportGunner, "Post support rifleman", () => AddModifier(Action.Cover, KeyCode.LeftShift));
            Add(config, Action.BreakContact, "Break contact", KeyCode.J,
                Legacy(config, Mutators.Feature.Brotherhood, "ordersBreakKey", "Fire team orders", "Break contact", KeyCode.J));
            Add(config, Action.PlatoonSupport, "Call for platoon support", KeyCode.N,
                Legacy(config, Mutators.Feature.Platoon, "platoonSupportKey", "Platoon coordination", "Call for support", KeyCode.N));
            Add(config, Action.FieldMap, "Toggle field map", KeyCode.P);
            Add(config, Action.MapHold, "Field map hold order", KeyCode.Mouse0);
            Add(config, Action.MapSupport, "Field map support position", KeyCode.Mouse1);
            Add(config, Action.MapMarker, "Squad map marker", () => new KeyboardShortcut(KeyCode.Mouse1, KeyCode.LeftShift));
            Add(config, Action.Visor, "Toggle Harp Visor", KeyCode.P,
                Legacy(config, Mutators.Feature.HarpVisor, "visorToggleKey", "Harp visor", "Toggle key", KeyCode.P));
            Add(config, Action.Freelook, "Freelook", KeyCode.Mouse4,
                Legacy(config, Mutators.Feature.ViewControls, "freelookKey", "View controls", "Freelook key", KeyCode.Mouse4));
            Add(config, Action.BlindFire, "Blind fire", KeyCode.X,
                Legacy(config, Mutators.Feature.WeaponHandling, "blindFireKey", "Weapon handling", "Blind fire key", KeyCode.X));
            Add(config, Action.SteadyAim, "Steady aim", KeyCode.Mouse3,
                Legacy(config, Mutators.Feature.WeaponHandling, "steadyAimKey", "Weapon handling", "Steady aim key", KeyCode.Mouse3));
            Add(config, Action.Aid, "Treat or drag casualty", KeyCode.N);
            Add(config, Action.Dismiss, "Close AHEADS menu", KeyCode.Escape);
        }

        private static void Add(ConfigFile config, Action action, string label, KeyCode key, Func<KeyboardShortcut> legacy = null)
        {
            Add(config, action, label, () => new KeyboardShortcut(key), legacy);
        }

        private static void Add(ConfigFile config, Action action, string label, Func<KeyboardShortcut> factory,
            Func<KeyboardShortcut> legacy = null)
        {
            var mapping = new Mapping
            {
                Action = action, Label = label, Default = factory, Legacy = legacy,
                Saved = config.Bind(Section, label, "", "Set in the AHEADS section of Settings > INPUTS.")
            };
            Items.Add(mapping);
            ByAction.Add(action, mapping);
        }

        private static Func<KeyboardShortcut> Legacy(ConfigFile config, Mutators.Feature feature, string id,
            string section, string name, KeyCode key)
        {
            var old = config.Bind(section, name, new KeyboardShortcut(key), "Legacy AHEADS input setting.");
            return () => Mutators.LegacyShortcut(feature, id, old.Value);
        }

        internal static void Migrate()
        {
            var pending = Items.Where(mapping => mapping.Legacy != null && string.IsNullOrEmpty(mapping.Saved.Value)).ToArray();
            if (pending.Length == 0) { return; }
            bool save = _config.SaveOnConfigSet;
            _config.SaveOnConfigSet = false;
            try
            {
                foreach (var mapping in pending)
                {
                    var old = mapping.Shortcut;
                    mapping.Saved.Value = old.Serialize() == mapping.Default().Serialize() ? DefaultValue : old.Serialize();
                }
            }
            finally { _config.SaveOnConfigSet = save; }
            if (save) { _config.Save(); }
        }

        internal static KeyboardShortcut Parse(string text, KeyboardShortcut fallback)
        {
            if (string.Equals(text, "None", StringComparison.OrdinalIgnoreCase)) { return new KeyboardShortcut(KeyCode.None); }
            if (string.IsNullOrWhiteSpace(text)) { return fallback; }
            try
            {
                var parsed = KeyboardShortcut.Deserialize(text);
                return parsed.MainKey == KeyCode.None ? fallback : parsed;
            }
            catch (ArgumentException) { return fallback; }
        }

        internal static void Set(Mapping mapping, KeyboardShortcut shortcut) { mapping.Saved.Value = shortcut.Serialize(); }
        internal static void Reset(Mapping mapping) { mapping.Saved.Value = DefaultValue; }

        internal static bool IsBound(Action action)
        {
            Mapping mapping;
            return ByAction.TryGetValue(action, out mapping) && mapping.Shortcut.MainKey != KeyCode.None;
        }

        private static KeyboardShortcut AddModifier(Action action, KeyCode modifier)
        {
            var shortcut = ByAction[action].Shortcut;
            if (shortcut.MainKey == KeyCode.None || ModifierGroup(shortcut.MainKey) == ModifierGroup(modifier)) { return shortcut; }
            return new KeyboardShortcut(shortcut.MainKey, shortcut.Modifiers.Concat(new[] { modifier }).Distinct().ToArray());
        }

        private static SteelInput.KeyBinds? Linked(Action action, bool settings = false)
        {
            if (action == Action.FieldMap && ByAction[action].DefaultSelected && FieldMap.UsesGameMapKey) { return SteelInput.KeyBinds.Map; }
            if (action == Action.CommandWheel && IsBound(action) &&
                (settings ? Lltb.UsesGameCommandKey : Lltb.OverrideVanillaCommand))
            {
                return SteelInput.KeyBinds.Call;
            }
            return null;
        }

        internal static bool Pressed(Action action)
        {
            var link = Linked(action);
            if (link.HasValue && SteelInput.IsInitialized() && SteelInput.GetInput(link.Value).GetButtonDown()) { return true; }
            if (link.HasValue && action == Action.FieldMap) { return false; }
            var key = ByAction[action].Shortcut;
            return key.MainKey != KeyCode.None && UnityInput.Current.GetKeyDown(key.MainKey) && ModifiersHeld(key);
        }

        internal static bool Held(Action action)
        {
            var key = ByAction[action].Shortcut;
            return key.MainKey != KeyCode.None && UnityInput.Current.GetKey(key.MainKey) && ModifiersHeld(key);
        }

        internal static bool ModifierActive(Action action)
        {
            var key = ByAction[action].Shortcut;
            return key.MainKey != KeyCode.None && (key.Modifiers.Any() || UnityInput.Current.GetKey(key.MainKey)) &&
                ModifiersHeld(key);
        }

        private static bool ModifiersHeld(KeyboardShortcut key)
        {
            foreach (var modifier in key.Modifiers)
            {
                if (UnityInput.Current.GetKey(modifier)) { continue; }
                var group = ModifierGroup(modifier);
                if (group == KeyCode.None || !ModifierKeys.Any(other => ModifierGroup(other) == group &&
                    UnityInput.Current.GetKey(other))) { return false; }
            }
            return true;
        }

        internal static bool MatchesEvent(Action action, Event evt)
        {
            if (evt.type != EventType.KeyDown && evt.type != EventType.MouseDown) { return false; }
            var key = ByAction[action].Shortcut;
            KeyCode pressed = evt.type == EventType.MouseDown ? (KeyCode)((int)KeyCode.Mouse0 + evt.button) : evt.keyCode;
            return key.MainKey != KeyCode.None && key.MainKey == pressed && ModifiersHeld(key);
        }

        internal static KeyCode ModifierGroup(KeyCode key)
        {
            switch (key)
            {
                case KeyCode.LeftShift: case KeyCode.RightShift: return KeyCode.LeftShift;
                case KeyCode.LeftControl: case KeyCode.RightControl: return KeyCode.LeftControl;
                case KeyCode.LeftAlt: case KeyCode.RightAlt: return KeyCode.LeftAlt;
                case KeyCode.LeftCommand: case KeyCode.RightCommand: return KeyCode.LeftCommand;
                default: return KeyCode.None;
            }
        }

        internal static string Label(Action action, bool nativeStyle = false)
        {
            var link = Linked(action, true);
            if (link.HasValue && action == Action.FieldMap)
            {
                return SteelInput.IsInitialized() ? "Game Map / " + SteelInput.GetInput(link.Value).PositiveLabel() : "Game Map";
            }
            var key = ByAction[action].Shortcut;
            var main = nativeStyle ? key.MainKey.ToString() : ModifierGroup(key.MainKey) == KeyCode.None ? KeyLabel(key.MainKey) :
                WordBoundary.Replace(key.MainKey.ToString(), " ");
            string label = key.MainKey == KeyCode.None ? (nativeStyle ? "" : "Unbound") :
                string.Join(" + ", key.Modifiers.Select(modifier => nativeStyle ? modifier.ToString() : KeyLabel(modifier))
                    .Concat(new[] { main }).ToArray());
            if (!link.HasValue) { return label; }
            return key.MainKey == KeyCode.None ? "Game squad command" : label + " / Game squad command";
        }

        private static string KeyLabel(KeyCode key)
        {
            if (key == KeyCode.Mouse0) { return "Left mouse"; }
            if (key == KeyCode.Mouse1) { return "Right mouse"; }
            if (key == KeyCode.Mouse2) { return "Middle mouse"; }
            if (key >= KeyCode.Mouse3 && key <= KeyCode.Mouse6) { return "Mouse " + ((int)key - (int)KeyCode.Mouse0); }
            var group = ModifierGroup(key);
            if (group == KeyCode.LeftControl) { return "Ctrl"; }
            if (group != KeyCode.None) { return group.ToString().Substring(4); }
            return key >= KeyCode.Alpha0 && key <= KeyCode.Alpha9 ? key.ToString().Substring(5) : key.ToString();
        }

        private static IEnumerable<KeyCode> Keys(Action action)
        {
            var link = Linked(action, true);
            if (!link.HasValue || action != Action.FieldMap) { yield return ByAction[action].Shortcut.MainKey; }
            if (!link.HasValue || !SteelInput.IsInitialized()) { yield break; }
            var axis = SteelInput.GetInput(link.Value);
            yield return axis.posKeyCode;
            yield return axis.negKeyCode;
        }

        internal static string Conflicts(Action action, Func<SteelInput.KeyBinds, string> nativeLabel = null)
        {
            var keys = new HashSet<KeyCode>(Keys(action).Where(key => key != KeyCode.None));
            if (keys.Count == 0) { return ""; }

            var matches = new List<string>();
            foreach (var other in Items)
            {
                if (other.Action != action && Keys(other.Action).Any(keys.Contains)) { matches.Add(other.Label); }
            }
            if (SteelInput.IsInitialized())
            {
                var linked = Linked(action, true);
                foreach (var native in NativeActions)
                {
                    if (native == linked) { continue; }
                    var axis = SteelInput.GetInput(native);
                    if (keys.Contains(axis.posKeyCode) || keys.Contains(axis.negKeyCode))
                    {
                        string label = nativeLabel != null ? nativeLabel(native) : null;
                        matches.Add("Game " + (label ?? WordBoundary.Replace(native.ToString(), " ")));
                    }
                }
            }
            return matches.Count == 0 ? "" : "Shared with " + string.Join(", ", matches.ToArray());
        }
    }
}
