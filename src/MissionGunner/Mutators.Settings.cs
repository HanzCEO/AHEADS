using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using Ravenfield.Configuration;
using UnityEngine;

namespace MissionGunner
{
    internal static partial class Mutators
    {
        // Legacy config values seed new setups. Once Ravenfield has a value for a field,
        // the match setup is authoritative and the config file is never rewritten.
        internal sealed class Setting<T>
        {
            private readonly Func<T> _read;

            internal Setting(Func<T> read) { _read = read; }
            internal T Value { get { return _read(); } }
        }

        private sealed class PanelSetting
        {
            internal Feature Feature;
            internal string Header;
            internal Func<int, SortableConfigurationField> CreateField;
        }

        private static readonly List<PanelSetting> PanelSettings = new List<PanelSetting>();

        private static Setting<T> Expose<T, TStored>(
            Feature feature, ConfigEntry<T> entry, string id, string header,
            Func<int, SortableConfigurationField> createField,
            Func<ConfigurationData, ConfigurationData.ValueCollection<TStored>> values,
            Func<TStored, T> convert)
        {
            PanelSettings.Add(new PanelSetting { Feature = feature, Header = header, CreateField = createField });
            return new Setting<T>(delegate
            {
                TStored value;
                if (_registered && ModManager.instance != null && values(Configuration(feature)).TryGetValue(id, out value))
                {
                    return convert(value);
                }
                return entry.Value;
            });
        }

        internal static Setting<bool> Expose(Feature feature, string id, ConfigEntry<bool> entry,
            string label = null, string header = null)
        {
            return Expose(feature, entry, id, header, order => Checkbox(id, label ?? entry.Definition.Key, order, entry.Value),
                data => data.bools, value => value);
        }

        internal static Setting<float> Expose(Feature feature, string id, ConfigEntry<float> entry, string label = null)
        {
            var limits = (AcceptableValueRange<float>)entry.Description.AcceptableValues;
            return Expose(feature, entry, id, null,
                order => Slider(id, label ?? entry.Definition.Key, order, entry.Value, limits.MinValue, limits.MaxValue, false),
                data => data.ranges, value => float.IsNaN(value) ? entry.Value : Mathf.Clamp(value, limits.MinValue, limits.MaxValue));
        }

        internal static Setting<int> Expose(Feature feature, string id, ConfigEntry<int> entry, string label = null)
        {
            var limits = (AcceptableValueRange<int>)entry.Description.AcceptableValues;
            return Expose(feature, entry, id, null,
                order => Slider(id, label ?? entry.Definition.Key, order, entry.Value, limits.MinValue, limits.MaxValue, true),
                data => data.ranges, value => float.IsNaN(value) ? entry.Value :
                    Mathf.RoundToInt(Mathf.Clamp(value, limits.MinValue, limits.MaxValue)));
        }

        internal static Setting<T> ExposeChoice<T>(Feature feature, string id, ConfigEntry<T> entry,
            string[] labels, T[] options)
        {
            return Expose(feature, entry, id, null,
                order => Choice(id, entry.Definition.Key, order, labels, Array.IndexOf(options, entry.Value)),
                data => data.dropdowns, index => index >= 0 && index < options.Length ? options[index] : entry.Value);
        }

        internal static Setting<string> Expose(Feature feature, string id, ConfigEntry<string> entry)
        {
            return Expose(feature, entry, id, null, order => TextField(id, entry.Definition.Key, order, entry.Value),
                data => data.strings, value => value ?? entry.Value);
        }

        internal static KeyboardShortcut LegacyShortcut(Feature feature, string id, KeyboardShortcut fallback)
        {
            string text;
            return _registered && ModManager.instance != null && Configuration(feature).strings.TryGetValue(id, out text)
                ? AheadsInput.Parse(text, fallback) : fallback;
        }

        [HarmonyLib.HarmonyPatch(typeof(ConfigurationData), "Deserialize")]
        private static class LegacyInputFields
        {
            private static bool Prefix(ConfigurationData __instance, string id, string text)
            {
                if (!_registered || ModManager.instance == null) { return true; }
                Feature feature;
                switch (id)
                {
                    case Inventory.KeyId:
                    case Inventory.BackpackKeyId:
                        feature = Feature.Inventory;
                        break;
                    case "ordersCommandMenuKey":
                    case "ordersCoverKey":
                    case "ordersBreakKey":
                        feature = Feature.Brotherhood;
                        break;
                    case "platoonSupportKey": feature = Feature.Platoon; break;
                    case "visorToggleKey": feature = Feature.HarpVisor; break;
                    case "freelookKey": feature = Feature.ViewControls; break;
                    case "blindFireKey":
                    case "steadyAimKey": feature = Feature.WeaponHandling; break;
                    default: return true;
                }
                if (!ReferenceEquals(__instance, Configuration(feature))) { return true; }
                if (feature == Feature.Inventory)
                {
                    int index;
                    if (int.TryParse(text, out index)) { __instance.dropdowns.Set(id, index); }
                }
                else { __instance.strings.Set(id, text); }
                return false;
            }
        }

        private static StringConfigurationField TextField(string id, string label, int order, string value)
        {
            return new StringConfigurationField { id = id, displayName = label, orderPriority = order, value = value };
        }

        private static int AddPanelSettings(Feature feature, int order, List<SortableConfigurationField> fields)
        {
            foreach (var setting in PanelSettings)
            {
                if (setting.Feature != feature) { continue; }
                var field = setting.CreateField(setting.Header == null ? order : order + 1);
                if (setting.Header != null) { fields.Add(Label(field.id + "Header", setting.Header, order++)); }
                fields.Add(field);
                order++;
            }
            return order;
        }
    }
}
