using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using MissionGunner;
using UnityEngine;
using Action = MissionGunner.AheadsInput.Action;

internal static class AheadsInputTests
{
    private static AheadsInput.Mapping Find(Action action)
    {
        return AheadsInput.Mappings.Single(row => row.Action == action);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) { throw new Exception(message); }
    }

    private static void Main()
    {
        var config = new ConfigFile();
        Inventory.LegacyPickup = KeyCode.G;
        SteelInput.Inputs[SteelInput.KeyBinds.Horizontal] = new SteelInput.Axis { negKeyCode = KeyCode.X };
        SteelInput.Inputs[SteelInput.KeyBinds.Map] = new SteelInput.Axis { posKeyCode = KeyCode.P };
        AheadsInput.Bind(config);
        AheadsInput.Migrate();
        Require(Find(Action.Pickup).Shortcut.MainKey == KeyCode.G, "Import the old inventory dropdown.");
        Require(Find(Action.Scavenge).Shortcut.MainKey == KeyCode.G, "The default ammo chord follows the pickup key.");
        Inventory.LegacyPickup = KeyCode.T;
        AheadsInput.Bind(config);
        AheadsInput.Migrate();
        Require(Find(Action.Pickup).Shortcut.MainKey == KeyCode.G, "A later saved match must not overwrite global keys.");

        AheadsInput.Set(Find(Action.Pickup), new KeyboardShortcut(KeyCode.N));
        Require(Find(Action.Pickup).Shortcut.MainKey == KeyCode.N &&
            AheadsInput.Conflicts(Action.Pickup).Contains("Treat or drag casualty"),
            "A duplicate binding is saved and identifies the other action.");
        Require(AheadsInput.Conflicts(Action.BlindFire).Contains("Game Horizontal"),
            "Check both directions of the game's keyboard axes.");
        Require(AheadsInput.Conflicts(Action.BlindFire, action => action == SteelInput.KeyBinds.Horizontal ?
            "Move Left/Right" : null).Contains("Game Move Left/Right"),
            "The Inputs tab should identify a shared key with the native row's label.");
        Require(AheadsInput.Label(Action.UseItem, nativeStyle: true) == "Mouse1",
            "Binding rows should use the same key names as SteelInput.");
        Require(AheadsInput.Conflicts(Action.Visor).Contains("Game Map") &&
            AheadsInput.Conflicts(Action.Visor).Contains("Toggle field map"),
            "Check native and linked AHEADS mappings.");
        UnityInput.Current.Down = KeyCode.N;
        UnityInput.Current.Held.Add(KeyCode.RightAlt);
        Require(AheadsInput.Pressed(Action.Scavenge), "The default ammo chord works with either Alt key.");
        AheadsInput.Set(Find(Action.Pickup), new KeyboardShortcut(KeyCode.None));
        Require(AheadsInput.Conflicts(Action.Pickup).Length == 0 && !AheadsInput.Pressed(Action.Pickup),
            "An unbound shortcut is ignored.");
        AheadsInput.Set(Find(Action.FieldMap), new KeyboardShortcut(KeyCode.None));
        Require(!AheadsInput.IsBound(Action.FieldMap) && !AheadsInput.Pressed(Action.FieldMap),
            "Unbinding the field map also removes its linked key.");
        AheadsInput.Reset(Find(Action.FieldMap));
        UnityInput.Current.Down = KeyCode.P;
        Require(AheadsInput.Pressed(Action.FieldMap), "Resetting the field map restores the native map link.");
        AheadsInput.Reset(Find(Action.Pickup));
        Require(Find(Action.Pickup).Shortcut.MainKey == KeyCode.F, "Reset restores the built-in default.");
        Console.WriteLine("AHEADS input tests passed.");
    }
}

// Input and configuration doubles leave the production binding registry under test.
namespace UnityEngine
{
    public enum KeyCode
    {
        None, A, B, F, G, H, J, N, P, R, T, X, Escape, Alpha0, Alpha9,
        LeftShift, RightShift, LeftControl, RightControl, LeftAlt, RightAlt, LeftCommand, RightCommand,
        Mouse0, Mouse1, Mouse2, Mouse3, Mouse4, Mouse5, Mouse6
    }
    public enum EventType { KeyDown, MouseDown }
    public sealed class Event
    {
        public EventType type;
        public int button;
        public KeyCode keyCode;
    }
}

namespace BepInEx
{
    internal sealed class UnityInput
    {
        internal static readonly UnityInput Current = new UnityInput();
        internal KeyCode Down;
        internal readonly HashSet<KeyCode> Held = new HashSet<KeyCode>();
        internal bool GetKeyDown(KeyCode key) { return Down == key; }
        internal bool GetKey(KeyCode key) { return key == Down || Held.Contains(key); }
    }
}

namespace BepInEx.Configuration
{
    internal sealed class ConfigEntry<T> { internal T Value; }
    internal sealed class ConfigFile
    {
        private readonly Dictionary<string, object> _entries = new Dictionary<string, object>();
        internal bool SaveOnConfigSet = true;
        internal void Save() { }
        internal ConfigEntry<T> Bind<T>(string section, string name, T value, string description)
        {
            string id = section + "/" + name;
            object entry;
            if (!_entries.TryGetValue(id, out entry))
            {
                entry = new ConfigEntry<T> { Value = value };
                _entries.Add(id, entry);
            }
            return (ConfigEntry<T>)entry;
        }
    }
    internal struct KeyboardShortcut
    {
        internal readonly KeyCode MainKey;
        internal readonly KeyCode[] Modifiers;
        internal KeyboardShortcut(KeyCode key, params KeyCode[] modifiers) { MainKey = key; Modifiers = modifiers; }
        internal string Serialize() { return string.Join(" + ", new[] { MainKey }.Concat(Modifiers)); }
        internal static KeyboardShortcut Deserialize(string value)
        {
            var keys = value.Split('+').Select(token => (KeyCode)Enum.Parse(typeof(KeyCode), token.Trim())).ToArray();
            return new KeyboardShortcut(keys[0], keys.Skip(1).ToArray());
        }
    }
}

internal static class SteelInput
{
    internal enum KeyBinds { Call, Map, Horizontal }
    internal struct Axis
    {
        internal KeyCode posKeyCode;
        internal KeyCode negKeyCode;
        internal bool GetButtonDown() { return UnityInput.Current.GetKeyDown(posKeyCode); }
        internal string PositiveLabel() { return posKeyCode.ToString(); }
    }
    internal static readonly Dictionary<KeyBinds, Axis> Inputs = new Dictionary<KeyBinds, Axis>();
    internal static bool IsInitialized() { return true; }
    internal static Axis GetInput(KeyBinds action)
    {
        Axis axis;
        return Inputs.TryGetValue(action, out axis) ? axis : default(Axis);
    }
}

namespace MissionGunner
{
    internal static class Inventory
    {
        internal static KeyCode LegacyPickup;
        internal static KeyboardShortcut LegacyInput(bool backpack)
        {
            return new KeyboardShortcut(backpack ? KeyCode.T : LegacyPickup);
        }
    }
    internal static class FieldMap { internal const bool UsesGameMapKey = true; }
    internal static class Lltb
    {
        internal const bool OverrideVanillaCommand = false;
        internal const bool UsesGameCommandKey = false;
    }
    internal static class Mutators
    {
        internal enum Feature { Brotherhood, Platoon, HarpVisor, ViewControls, WeaponHandling }
        internal static KeyboardShortcut LegacyShortcut(Feature feature, string id, KeyboardShortcut fallback) { return fallback; }
    }
}
