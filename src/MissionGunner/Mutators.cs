using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Ravenfield.Configuration;
using Ravenfield.Mutator.Configuration;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// The mod's mutators in the game's own mutator picker, named "AHEADS: Name".
    ///
    /// Several features share one mutator, because they are one way to play rather than one apiece:
    /// Compass and Harp Visor are what you see (Vision Pro), the four bot behaviour features are how
    /// the bots move (Bot Mechanics), and the fire team, its radio, the tactics and the platoon net
    /// are one squad game (The Brotherhood). Ticking one of them in the match setup switches nothing
    /// on by itself: each feature has its own tick box on the mutator's settings button, under a
    /// header naming the feature, so the panel reads as a set of groups. Every box starts on, so
    /// ticking the mutator gives you the whole feature set; a feature switched off there loses its
    /// place in the match but keeps its settings, which is what an unticked mutator cannot do.
    ///
    /// Ravenfield renders <see cref="MutatorConfiguration.labels"/> as a header row above the fields
    /// it is ordered with, which is the grouping. It skips labels when it saves a setup, so a label
    /// needs an id it will never be asked to serialize.
    ///
    /// One feature covers one decision, not one source file. Bot Navigation carries both the
    /// navigation stabiliser and the milsim movement doctrine, because <see cref="BotDirector"/>
    /// resolves them in a single pass: giving them separate switches let either be ticked without the
    /// other and made two switches control one behaviour.
    ///
    /// Ravenfield only knows mutators from content mods, so these are added to
    /// <see cref="ModManager.loadedMutators"/> by hand each time the game finishes loading content,
    /// under a mod of their own (<see cref="ModInformation"/> with directory "MissionGunner") that the
    /// saved setup is matched against, and are saved with the instant action setup like any other
    /// mutator. The prefab the game spawns for an active mutator is an empty, inactive object; the
    /// features read <see cref="Active"/> instead. A saved setup is matched by **name**, so renaming
    /// a mutator drops it from old setups.
    ///
    /// Nerve System has a mutator of its own because it is the one feature about what the player
    /// feels rather than about what the bots do. Everything it will grow into belongs there. FX is
    /// the other one that is about the player's picture of the battle rather than about the bots,
    /// and the Inventory System is the other one about the player's kit rather than about the game's.
    /// Shoot Through Walls is the one about what the world is made of: it changes what every round in
    /// the fight does to cover, both teams' alike, so it is neither a bot feature nor a player one.
    ///
    /// Full Vegetation Render carries every draw distance (<see cref="Vegetation"/>): grass, the
    /// full-detail radius, the vegetation and tree cut-offs, the terrain-tree LOD knobs and the
    /// diagnostics switch. Ear Pro carries its own settings (<see cref="EarPro"/>), and so does
    /// Suppression (<see cref="Suppression"/>): the vignette, the chromatic aberration and saturation
    /// shift of the picture, the concussion and how long it lasts. The
    /// Inventory System carries two, the one key and how long dropped kit stays: the key is a
    /// dropdown because the game's mutator panels have no key field. Shoot Through Walls carries four:
    /// how hard rounds hit cover, how many surfaces one round may cross, how much damage is left
    /// after each, and whether every crossing is logged.
    /// The feature groups also hold the controls seeded from the BepInEx config. Squad Voices
    /// includes the voice server
    /// device. The device dropdown lists every GPU
    /// this machine has, as GPU A, GPU B, GPU C... in the order Windows (DXGI) lists them, each with
    /// its name, then the CPU. The list is made afresh at each game start, so a GPU added or removed
    /// shows up the next time.
    /// </summary>
    internal static partial class Mutators
    {
        /// <summary>The features. Most of them share a mutator; see <see cref="Toggles"/>.</summary>
        internal enum Feature
        {
            Vegetation,
            Compass,
            HarpVisor,
            BotNavigation,
            RouteVariety,
            RagdollStance,
            Concealment,
            EarPro,
            Suppression,
            Brotherhood,
            Voices,
            Tactics,
            Platoon,
            NerveSystem,
            Explosions,
            Inventory,
            ShootThroughWalls,
            Ammunition,
            VehicleSense,
            Injuries,
            Stamina,
            WeaponHandling,
            Fragmentation,
            ViewControls,
            FieldMap
        }

        /// <summary>The mutators in the picker. <see cref="Names"/> is in this order.</summary>
        private enum Picker
        {
            Vegetation,
            VisionPro,
            BotMechanics,
            EarPro,
            Suppression,
            Brotherhood,
            NerveSystem,
            Fx,
            Inventory,
            ShootThroughWalls,
            Ammunition,
            VehicleSense,
            Injuries,
            Stamina,
            WeaponHandling,
            Explosives
        }

        private const string DeviceField = "device";

        /// <summary>
        /// A feature's place in the picker: which mutator it lives on, the tick box that switches it
        /// there, and the header that box sits under. <see cref="Label"/> is null for a feature that
        /// has a mutator of its own, because the picker already shows its name.
        ///
        /// The order of the rows is the order of the groups in the panel, and a feature's own
        /// settings are listed directly under its box, so this table is the whole layout.
        /// </summary>
        private sealed class Toggle
        {
            internal Feature Feature;
            internal Picker Picker;
            internal string Id;
            internal string Label;
            internal bool DefaultEnabled;
        }

        private static readonly Toggle[] Toggles =
        {
            Row(Feature.Vegetation, Picker.Vegetation, "vegetation", null),

            Row(Feature.Compass, Picker.VisionPro, "compass", "Compass"),
            Row(Feature.HarpVisor, Picker.VisionPro, "harpVisor", "Harp Visor"),
            Row(Feature.ViewControls, Picker.VisionPro, "viewControls", "View Controls", false),

            Row(Feature.BotNavigation, Picker.BotMechanics, "botNavigation", "Bot Navigation"),
            Row(Feature.RouteVariety, Picker.BotMechanics, "routeVariety", "Bot Route Variety"),
            Row(Feature.RagdollStance, Picker.BotMechanics, "ragdollStance", "Ragdoll Stance"),
            Row(Feature.Concealment, Picker.BotMechanics, "concealment", "Concealment"),

            Row(Feature.EarPro, Picker.EarPro, "earPro", null),
            Row(Feature.Suppression, Picker.Suppression, "suppression", null),

            Row(Feature.Voices, Picker.Brotherhood, "squadVoices", "Squad Voices"),
            Row(Feature.Tactics, Picker.Brotherhood, "squadTactics", "Squad Tactics"),
            Row(Feature.Platoon, Picker.Brotherhood, "platoon", "Platoon Coordination"),
            Row(Feature.Brotherhood, Picker.Brotherhood, "fireTeam", "Long Live The Brotherhood"),
            Row(Feature.FieldMap, Picker.Brotherhood, "fieldMap", "Field Map", false),

            Row(Feature.NerveSystem, Picker.NerveSystem, "nerveSystem", null),

            Row(Feature.Explosions, Picker.Fx, "explosions", null),

            Row(Feature.Inventory, Picker.Inventory, "inventory", null),

            Row(Feature.ShootThroughWalls, Picker.ShootThroughWalls, "shootThroughWalls", null),
            Row(Feature.Ammunition, Picker.Ammunition, "ammunition", null),
            Row(Feature.VehicleSense, Picker.VehicleSense, "vehicleSense", null),
            Row(Feature.Injuries, Picker.Injuries, "injuries", null),
            Row(Feature.Stamina, Picker.Stamina, "stamina", null),
            Row(Feature.WeaponHandling, Picker.WeaponHandling, "weaponHandling", null),
            Row(Feature.Fragmentation, Picker.Explosives, "fragmentation", null)
        };

        private static readonly string[] Names =
        {
            "AHEADS: Full Vegetation Render",
            "AHEADS: Vision Pro",
            "AHEADS: Bot Mechanics",
            "AHEADS: Ear Pro",
            "AHEADS: Suppression",
            "AHEADS: The Brotherhood",
            "AHEADS: Nerve System",
            "AHEADS: FX",
            "AHEADS: Inventory",
            "AHEADS: Shoot Through Walls",
            "AHEADS: Ammunition",
            "AHEADS: VehicleSense",
            "AHEADS: Injuries & Medical",
            "AHEADS: Stamina",
            "AHEADS: Weapon Handling",
            "AHEADS: Explosives"
        };

        private static readonly string[] Descriptions =
        {
            "Trees and ground cover keep full detail close up, drop to cheaper levels of detail with " +
                "distance, and are culled outright past the draw distance.",
            "A bearing strip and a combat visor: enemies you can see are bracketed with their range, " +
                "your fire team is marked, and the squad's known contacts are shown where they were " +
                "last seen.",
            "Bots move like a trained section and walk their own routes, knocked-down actors get up in " +
                "the stance they fell in, and foliage and vehicle hulls hide you from bot eyes.",
            "You wear electronic hearing protection like the US Army's TCAPS: quiet sounds are raised, " +
                "gunfire and blasts are clamped, squad radio plays in your ear and blasts no longer " +
                "deafen you for long.",
            "Nearby rounds play positional flybys, darken the edges of the screen and pull the colours apart. " +
                "Blasts leave a flash and afterimage. Bots hesitate to cross ground under fire.",
            "You spawn with a full fire team that forms up, takes roles from your loadout and calls out " +
                "threats, both teams fight as squads, and the squads around you form a platoon that " +
                "talks on the net. Squad voices needs the fire team.",
            "Dying has weight: when you are killed the edges of the screen close in and the world goes " +
                "black for a moment, instead of cutting the view away.",
            "Explosions are explosions: a white-hot flash, a fireball that rises and cools, a shockwave " +
                "across the ground, sparks and debris, and smoke that hangs where the blast went off. A " +
                "close one whites out the screen, shakes the camera and lights the ground.",
            "Drag items between equipped slots, your backpack, and loot within reach. " +
                "Hover icons for item details. Quick pickup and dropped bot kit are also available.",
            "Rounds go through cover instead of stopping at it: a fence or a window costs a rifle round " +
                "almost nothing, plasterboard and planks cost it some of its energy, and a concrete " +
                "wall still stops it. A rocket goes through a fence and detonates on the wall behind it.",
            "Reload by swapping magazines. Each weapon keeps its own loaded rounds and partial magazines " +
                "when stowed, dropped or picked up through AHEADS Inventory.",
            "AI drivers predict friendly foot traffic, recover when blocked, and use their mounted weapons " +
                "when they have a clear shot.",
            "Wounds, bleeding, casualty treatment and rescue for players and bots.",
            "Movement and jumping spend stamina. Rest to recover and sprint again.",
            "Brace personal weapons, fire from above cover and clear weapon malfunctions.",
            "Explosive grenades can injure exposed actors with fragments."
        };

        private static readonly Color32[] Accents =
        {
            new Color32(86, 128, 64, 255),
            new Color32(52, 92, 120, 255),
            new Color32(72, 104, 136, 255),
            new Color32(64, 120, 120, 255),
            new Color32(104, 100, 92, 255),
            new Color32(150, 60, 50, 255),
            new Color32(48, 44, 52, 255),
            new Color32(112, 66, 30, 255),
            new Color32(86, 84, 60, 255),
            new Color32(58, 66, 74, 255),
            new Color32(108, 87, 58, 255),
            new Color32(85, 100, 71, 255),
            new Color32(132, 57, 63, 255),
            new Color32(77, 115, 65, 255),
            new Color32(81, 96, 114, 255),
            new Color32(131, 83, 45, 255)
        };

        private static readonly MethodInfo RegisterMutator = AccessTools.Method(typeof(ModManager), "RegisterMutator");

        // One slot per feature.
        private static readonly int FeatureCount = Enum.GetValues(typeof(Feature)).Length;

        // Indexed by Feature: which entry a feature belongs to, and which box on it switches the feature.
        private static readonly int[] PickerOf = new int[FeatureCount];
        private static readonly string[] ToggleOf = new string[FeatureCount];
        private static readonly bool[] DefaultOf = new bool[FeatureCount];

        private static readonly bool[] On = new bool[FeatureCount];

        // Indexed by Picker.
        private static readonly bool[] Ticked = new bool[Names.Length];

        private static MutatorEntryData[] _entries;
        private static bool _registered;

        private static int _frame = -1;

        static Mutators()
        {
            for (int i = 0; i < Toggles.Length; i++)
            {
                PickerOf[(int)Toggles[i].Feature] = (int)Toggles[i].Picker;
                ToggleOf[(int)Toggles[i].Feature] = Toggles[i].Id;
                DefaultOf[(int)Toggles[i].Feature] = Toggles[i].DefaultEnabled;
            }
        }

        private sealed class Gpu
        {
            internal string Name;
            internal long Memory; // dedicated, MB
        }

        private static Thread _probe;
        private static readonly List<Gpu> Gpus = new List<Gpu>();

        private static Toggle Row(Feature feature, Picker picker, string id, string label, bool defaultEnabled = true)
        {
            return new Toggle { Feature = feature, Picker = picker, Id = id, Label = label, DefaultEnabled = defaultEnabled };
        }

        /// <summary>
        /// Lists GPUs in DXGI order so existing saved voice device indices keep their meaning.
        /// </summary>
        internal static void ProbeGpus(string probeExe)
        {
            if (_probe != null || !File.Exists(probeExe))
            {
                return;
            }

            _probe = new Thread(() =>
            {
                try
                {
                    var info = new ProcessStartInfo
                    {
                        FileName = probeExe,
                        WorkingDirectory = Path.GetDirectoryName(probeExe),
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true
                    };

                    using (var process = Process.Start(info))
                    {
                        string line;
                        while ((line = process.StandardOutput.ReadLine()) != null)
                        {
                            // "0: NVIDIA GeForce RTX 3050 Laptop GPU (3965 MB dedicated)"
                            int colon = line.IndexOf(": ", StringComparison.Ordinal);
                            int paren = line.LastIndexOf(" (", StringComparison.Ordinal);
                            if (colon < 0 || paren < colon)
                            {
                                continue;
                            }

                            long mb;
                            long.TryParse(line.Substring(paren + 2).Split(' ')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out mb);
                            lock (Gpus)
                            {
                                Gpus.Add(new Gpu { Name = line.Substring(colon + 2, paren - colon - 2), Memory = mb });
                            }
                        }

                        process.WaitForExit(2000);
                    }
                }
                catch (Exception e)
                {
                    MissionGunnerPlugin.Log.LogWarning("could not list GPUs for the voice device setting: " + e.Message);
                }
            });
            _probe.IsBackground = true;
            _probe.Start();
        }

        /// <summary>
        /// Before <see cref="GameManager.OnAllContentLoaded"/>, which restores the saved instant
        /// action setup: puts the mutators back into the list the game has just rebuilt.
        /// </summary>
        internal static void Register()
        {
            var manager = ModManager.instance;
            if (manager == null || manager.loadedMutators == null || RegisterMutator == null)
            {
                return;
            }

            try
            {
                if (_entries == null)
                {
                    Create();
                }

                if (!_registered)
                {
                    // Gives each a unique id and its configuration data. Until then every entry's id is
                    // 0 and it compares equal to the first built-in mutator, so do this exactly once.
                    for (int i = 0; i < _entries.Length; i++)
                    {
                        RegisterMutator.Invoke(manager, new object[] { _entries[i] });
                    }

                    _registered = true;
                }

                for (int i = 0; i < _entries.Length; i++)
                {
                    if (!manager.loadedMutators.Contains(_entries[i]))
                    {
                        manager.loadedMutators.Add(_entries[i]);
                    }
                }
            }
            catch (Exception e)
            {
                MissionGunnerPlugin.Log.LogError("could not add the AHEADS mutators: " + e);
            }
        }

        /// <summary>
        /// Whether the feature runs: its mutator is ticked for this match (or the one being set up)
        /// and its own box on that mutator is still on.
        /// </summary>
        internal static bool Active(Feature feature)
        {
            if (!_registered)
            {
                return false;
            }

            Refresh();
            return On[(int)feature];
        }

        internal static void InvalidateActiveState()
        {
            _frame = -1;
        }

        internal static void RemoveFromPicker()
        {
            var manager = ModManager.instance;
            if (_entries != null && manager != null && manager.loadedMutators != null)
            {
                foreach (var entry in _entries) { manager.loadedMutators.Remove(entry); }
            }
            _registered = false;
            InvalidateActiveState();
        }

        /// <summary>
        /// Reads the ticked mutators and the boxes once a frame, which is all a match needs: both are
        /// only changed between matches.
        /// </summary>
        private static void Refresh()
        {
            if (_frame == Time.frameCount)
            {
                return;
            }

            _frame = Time.frameCount;

            var game = GameManager.instance;
            var active = game != null && game.gameInfo != null ? game.gameInfo.activeMutators : null;
            for (int i = 0; i < _entries.Length; i++)
            {
                Ticked[i] = active != null && active.Contains(_entries[i]);
            }

            for (int i = 0; i < On.Length; i++)
            {
                On[i] = Ticked[PickerOf[i]] && Switched((Feature)i);
            }
        }

        /// <summary>The feature's own box. On unless it was switched off on its mutator.</summary>
        private static bool Switched(Feature feature)
        {
            try
            {
                return Configuration(feature).GetBool(ToggleOf[(int)feature]);
            }
            catch (Exception)
            {
                return DefaultOf[(int)feature];
            }
        }

        /// <summary>The saved settings of the mutator the feature lives on.</summary>
        private static ConfigurationData Configuration(Feature feature)
        {
            return ModManager.GetMutatorConfiguration(_entries[PickerOf[(int)feature]]);
        }

        internal static void MigrateLegacyAmmunition()
        {
            var game = GameManager.instance;
            if (!_registered || game == null || game.gameInfo == null ||
                !Switched(Feature.Ammunition)) { return; }

            var active = game.gameInfo.activeMutators;
            if (active == null) { return; }
            var replacement = _entries[(int)Picker.Ammunition];
            var legacy = active.FirstOrDefault(entry => entry != null && entry.sourceMod != null &&
                entry.sourceMod.workshopItemId.m_PublishedFileId == 3705674324UL && entry.name == "Magazine Nextgen");
            if (legacy == null) { return; }

            if (!active.Contains(replacement))
            {
                try
                {
                    var oldConfig = ModManager.GetMutatorConfiguration(legacy);
                    var config = Configuration(Feature.Ammunition);
                    config.SetBool(Ammunition.RememberId, oldConfig.HasBool(Ammunition.RememberId) &&
                        oldConfig.GetBool(Ammunition.RememberId));
                    config.SetRange(Ammunition.RememberChanceId, oldConfig.HasFloat(Ammunition.RememberChanceId)
                        ? Mathf.Clamp01(oldConfig.GetFloat(Ammunition.RememberChanceId)) : 0.5f);
                }
                catch (Exception e)
                {
                    MissionGunnerPlugin.Log.LogWarning("could not import Magazine Nextgen settings: " + e.Message);
                }
            }

            active.Remove(legacy);
            active.Add(replacement);
            _frame = -1;
            MissionGunnerPlugin.Log.LogInfo("AHEADS: Ammunition replaced Magazine Nextgen for this match.");
        }

        /// <summary>A slider on the feature's mutator; <paramref name="fallback"/> before the mutators exist.</summary>
        internal static float Range(Feature feature, string id, float fallback)
        {
            try
            {
                return _registered ? Configuration(feature).GetRange(id) : fallback;
            }
            catch (Exception)
            {
                return fallback;
            }
        }

        /// <summary>A tick box on the feature's mutator; <paramref name="fallback"/> before the mutators exist.</summary>
        internal static bool Bool(Feature feature, string id, bool fallback)
        {
            try
            {
                if (!_registered) { return fallback; }
                var config = Configuration(feature);
                return config.HasBool(id) ? config.GetBool(id) : fallback;
            }
            catch (Exception)
            {
                return fallback;
            }
        }

        /// <summary>A dropdown's index on the feature's mutator; <paramref name="fallback"/> before the mutators exist.</summary>
        internal static int Dropdown(Feature feature, string id, int fallback)
        {
            try
            {
                return _registered ? Configuration(feature).GetDropdown(id) : fallback;
            }
            catch (Exception)
            {
                return fallback;
            }
        }

        /// <summary>The Pocket TTS device selected in the squad voice settings.</summary>
        internal static string VoiceDevice()
        {
            if (!_registered)
            {
                return "cpu";
            }

            int index;
            try
            {
                index = Configuration(Feature.Voices).GetDropdown(DeviceField);
            }
            catch (Exception)
            {
                index = DefaultDevice();
            }

            lock (Gpus)
            {
                // The last entry, and anything past the GPUs this machine has now, is the CPU.
                if (index < 0 || index >= Gpus.Count) { return "cpu"; }
                if (!Gpus[index].Name.StartsWith("NVIDIA", StringComparison.OrdinalIgnoreCase)) { return "cpu"; }

                // Only NVIDIA adapters contribute to the CUDA device index.
                int cudaIndex = 0;
                for (int i = 0; i < index; i++)
                {
                    if (Gpus[i].Name.StartsWith("NVIDIA", StringComparison.OrdinalIgnoreCase)) { cudaIndex++; }
                }

                return "cuda:" + cudaIndex.ToString(CultureInfo.InvariantCulture);
            }
        }

        private static void Create()
        {
            var mod = new ModInformation("", true)
            {
                directoryName = "MissionGunner",
                title = "AHEADS",
                description = "Mission Gunner features.",
                fileCreatedTime = DateTime.Now
            };

            var prefab = new GameObject("AHEADS mutator");
            prefab.SetActive(false);
            UnityEngine.Object.DontDestroyOnLoad(prefab);

            _entries = new MutatorEntryData[Names.Length];
            for (int i = 0; i < Names.Length; i++)
            {
                _entries[i] = new MutatorEntryData
                {
                    name = Names[i],
                    description = Descriptions[i],
                    menuImage = Tile(Accents[i]),
                    mutatorPrefab = prefab,
                    configuration = new MutatorConfiguration(),
                    sourceMod = mod
                };
            }

            // Every feature gets a header naming it and its own box, in the order of Toggles, with its
            // settings directly under the box.
            for (int p = 0; p < _entries.Length; p++)
            {
                var fields = new List<SortableConfigurationField>();

                int order = 0;
                for (int t = 0; t < Toggles.Length; t++)
                {
                    if ((int)Toggles[t].Picker != p)
                    {
                        continue;
                    }

                    if (Toggles[t].Label != null)
                    {
                        fields.Add(Label(Toggles[t].Id + "Header", Toggles[t].Label, order));
                    }

                    fields.Add(Checkbox(Toggles[t].Id, "Enabled", order + 1, Toggles[t].DefaultEnabled));
                    order = AddPanelSettings(Toggles[t].Feature, order + 2, fields);
                    order = Settings(Toggles[t].Feature, order, fields);
                }

                var configuration = _entries[p].configuration;
                configuration.labels = fields.OfType<MutatorConfigurationLabel>().ToArray();
                configuration.bools = fields.OfType<BoolConfigurationField>().ToArray();
                configuration.ranges = fields.OfType<RangeConfigurationField>().ToArray();
                configuration.dropdowns = fields.OfType<DropdownConfigurationField>().ToArray();
                configuration.strings = fields.OfType<StringConfigurationField>().ToArray();
            }
        }

        /// <summary>
        /// The settings that used to sit on their own mutator's button, listed under the feature's
        /// box. <paramref name="order"/> is the first slot after that box.
        /// </summary>
        private static int Settings(Feature feature, int order, List<SortableConfigurationField> fields)
        {
            switch (feature)
            {
                // Every draw distance in feature 1, so the frame cost of the vegetation is set per
                // match on the panel rather than in the config file.
                case Feature.Vegetation:
                    fields.Add(Slider(Vegetation.GrassDistanceId, "Grass distance (m)", order++, Vegetation.DefaultGrassDistance, 100f, 20000f, true));
                    fields.Add(Slider(Vegetation.FullDetailDistanceId, "Full detail distance (m)", order++, Vegetation.DefaultFullDetailDistance, 50f, 20000f, true));
                    fields.Add(Slider(Vegetation.VegetationDistanceId, "Vegetation distance (m)", order++, Vegetation.DefaultVegetationDistance, 100f, 20000f, true));
                    fields.Add(Slider(Vegetation.TreeDistanceId, "Tree distance (m)", order++, Vegetation.DefaultTreeDistance, 100f, 20000f, true));
                    fields.Add(Slider(Vegetation.LodBiasId, "LOD bias multiplier", order++, Vegetation.DefaultLodBias, 1f, 1000f, false));
                    fields.Add(Slider(Vegetation.MaxFullLodCountId, "Max full LOD count", order++, Vegetation.DefaultMaxFullLodCount, 150f, 2000000f, true));
                    fields.Add(Checkbox(Vegetation.DiagnosticId, "Log diagnostics", order++, Vegetation.DefaultDiagnostic));
                    break;

                case Feature.EarPro:
                    fields.Add(Slider(EarPro.GainId, "Hear-through gain (dB)", order++, EarPro.DefaultGain, 0f, 18f, true));
                    fields.Add(Slider(EarPro.LimitId, "Output limit (dB below full)", order++, EarPro.DefaultLimit, -40f, 0f, true));
                    fields.Add(Slider(EarPro.CancelId, "Noise cancelling (dB)", order++, EarPro.DefaultCancel, 0f, 30f, true));
                    fields.Add(Slider(EarPro.RecoveryId, "Recovery after a shot (ms)", order++, EarPro.DefaultRecovery, 20f, 1000f, true));
                    fields.Add(Slider(EarPro.DeafId, "Deafness after a blast (s)", order++, EarPro.DefaultDeafSeconds, 0f, 5f, false));
                    fields.Add(Checkbox(EarPro.RadioId, "Squad radio in the ear", order++, EarPro.DefaultRadioInEar));
                    break;

                case Feature.Suppression:
                    fields.Add(Slider(Suppression.FlybyVolumeId, "Flyby volume", order++, Suppression.DefaultFlybyVolume, 0f, 1f, false));
                    fields.Add(Slider(Suppression.VignetteId, "Near-miss vignette", order++, Suppression.DefaultVignette, 0f, 1f, false));
                    fields.Add(Slider(Suppression.AberrationId, "Chromatic aberration", order++, Suppression.DefaultAberration, 0f, 1f, false));
                    fields.Add(Slider(Suppression.SaturationId, "Saturation shift", order++, Suppression.DefaultSaturation, 0f, 1f, false));
                    fields.Add(Slider(Suppression.ConcussionId, "Concussion strength", order++, Suppression.DefaultConcussion, 0f, 1f, false));
                    fields.Add(Slider(Suppression.ConcussionSecondsId, "Afterimage (s)", order++, Suppression.DefaultConcussionSeconds, 0.5f, 8f, false));
                    fields.Add(Checkbox(Injuries.ShellShockId, "Shell shock knocks actors down", order++, false));
                    fields.Add(Checkbox(Suppression.RetreatId, "Suppressed AI squads fall back to friendly objectives", order++, false));
                    break;

                // Movement doctrine is part of Bot Navigation: BotDirector resolves the navigation
                // smoothing and the milsim policies in one pass, so they are one feature.
                case Feature.BotNavigation:
                    fields.Add(Slider(Milsim.BoundSecondsId, "Bound length (s)", order++, Milsim.DefaultBoundSeconds, 1f, 10f, false));
                    fields.Add(Slider(Milsim.CornerPauseId, "Corner check (s)", order++, Milsim.DefaultCornerPause, 0f, 2f, false));
                    fields.Add(Slider(Milsim.SpacingId, "Squad spacing (m)", order++, Milsim.DefaultSpacing, 0f, 10f, false));
                    break;

                case Feature.HarpVisor:
                    fields.Add(Slider(Visor.MarkerSizeId, "Marker size", order++, Visor.DefaultMarkerSize, 0.4f, 2.5f, false));
                    break;

                case Feature.ViewControls:
                    fields.Add(Checkbox(ViewControls.HideCombatHudId, "Hide damage direction and kill feed", order++, false));
                    fields.Add(Slider(ViewControls.HorizonId, "Horizon stabilization", order++, 0.65f, 0f, 1f, false));
                    break;

                case Feature.FieldMap:
                    fields.Add(Checkbox(FieldMap.ReplaceId, "Use the field map on the vanilla map key", order++, true));
                    break;

                case Feature.Brotherhood:
                    fields.Add(Checkbox(Lltb.OverrideCommandId, "Open the command wheel on the vanilla squad key", order++, false));
                    break;

                case Feature.Voices:
                    // The fire team is heard both where the men are and on the squad radio, in its
                    // own ear; the platoon net is radio only, in the other ear by default.
                    fields.Add(Slider(Lltb.CarryId, "Voice falloff range (m)", order++, Lltb.DefaultCarry, 20f, 500f, true));
                    fields.Add(Choice(RadioLocalization.Team0Id, "Team 1 radio language", order++, RadioLocalization.Languages, 0));
                    fields.Add(Choice(RadioLocalization.Team1Id, "Team 2 radio language", order++, RadioLocalization.Languages, 0));
                    fields.Add(Choice(RadioLocalization.SquadEarId, "Squad radio ear", order++, RadioLocalization.Ears, 0));
                    fields.Add(Choice(RadioLocalization.PlatoonEarId, "Platoon radio ear", order++, RadioLocalization.Ears, 2));
                    fields.Add(Checkbox(RadioLocalization.SpatialId, "Squad members hear positional radio", order++, true));
                    fields.Add(new DropdownConfigurationField
                    {
                        id = DeviceField,
                        displayName = "Voice device",
                        orderPriority = order++,
                        value = new DropdownConfigurationField.FieldData { index = DefaultDevice(), labels = DeviceLabels() }
                    });
                    break;

                case Feature.NerveSystem:
                    fields.Add(Slider(NerveSystem.BlackoutSecondsId, "Blackout (s)", order++, NerveSystem.DefaultBlackoutSeconds, 0.2f, 3f, false));
                    fields.Add(Checkbox(NerveSystem.StayBlackId, "Hold the black until you respawn", order++, true));
                    fields.Add(Slider(NerveSystem.SilenceId, "Silence after death (s)", order++, NerveSystem.DefaultSilence, 0f, 10f, false));
                    fields.Add(Checkbox(ViewControls.CasualtyViewId, "First-person downed view", order++, true));
                    break;

                // How big and how long the blast is drawn, and how much of it the player feels.
                case Feature.Explosions:
                    fields.Add(Slider(Fx.ScaleId, "Explosion size", order++, Fx.DefaultScale, 0.4f, 2.5f, false));
                    fields.Add(Slider(Fx.SmokeSecondsId, "Smoke (s)", order++, Fx.DefaultSmokeSeconds, 0f, 10f, false));
                    fields.Add(Slider(Fx.ShakeId, "Camera shake", order++, Fx.DefaultShake, 0f, 2f, false));
                    fields.Add(Checkbox(Fx.FlashId, "Screen flash up close", order++, true));
                    break;

                // The two things the player has to decide: which key does it, and how long a dropped
                // weapon is worth walking back for. The key is a dropdown rather than a key field
                // because the game's mutator panels have no key field; it saves an index, so
                // `Inventory.KeyLabels` only ever grows.
                case Feature.Inventory:
                    fields.Add(Choice(Inventory.KeyId, "Drop / pick up key", order++, Inventory.KeyLabels, 0));
                    fields.Add(Choice(Inventory.BackpackKeyId, "Open inventory key", order++, Inventory.KeyLabels, Inventory.DefaultBackpackKey));
                    fields.Add(Slider(Inventory.LifetimeId, "Items last (s)", order++, Inventory.DefaultLifetime, 10f, 300f, true));
                    fields.Add(Checkbox(Inventory.FootprintsId, "Use item dimensions in the backpack", order++, true));
                    break;

                // How hard rounds hit the world, and what is left of them afterwards.
                case Feature.ShootThroughWalls:
                    fields.Add(Slider(Penetration.PowerId, "Penetration power", order++, Penetration.DefaultPower, 0.2f, 3f, false));
                    fields.Add(Slider(Penetration.LayersId, "Walls per round", order++, Penetration.DefaultLayers, 1f, 6f, true));
                    fields.Add(Slider(Penetration.KeepId, "Damage kept per wall", order++, Penetration.DefaultKeep, 0.1f, 1f, false));
                    fields.Add(Checkbox(Penetration.LogId, "Log every penetration", order++, false));
                    break;

                case Feature.Ammunition:
                    fields.Add(Checkbox(Ammunition.RememberId, "Always skip empty magazines", order++, false));
                    fields.Add(Slider(Ammunition.RememberChanceId, "Chance to skip empty magazines", order++, 0.5f, 0f, 1f, false));
                    fields.Add(Checkbox(Ammunition.ChamberId, "Retain a chambered round on reload", order++, false));
                    fields.Add(Checkbox(Ammunition.HudId, "Show magazine status", order++, true));
                    break;

                case Feature.VehicleSense:
                    fields.Add(Checkbox(VehicleSense.NaturalId, "Predictive friendly infantry avoidance", order++, true));
                    break;

                case Feature.Stamina:
                    fields.Add(Slider(Stamina.ExertionId, "Movement exertion", order++, 1f, 0.25f, 3f, false));
                    fields.Add(Checkbox(Stamina.DisplayId, "Show stamina", order++, true));
                    break;

                case Feature.Injuries:
                    fields.Add(Choice(Injuries.HandId, "Player dominant hand", order++, new[] { "Right", "Left", "Random" }, 0));
                    fields.Add(Checkbox(Injuries.BotHandsId, "Vary bot handedness", order++, true));
                    fields.Add(Checkbox(Injuries.MedicalId, "Medical supplies required to treat wounds", order++, true));
                    fields.Add(Checkbox(Injuries.RescueId, "Bots rescue casualties", order++, true));
                    fields.Add(Slider(Injuries.VarietyId, "Bullet damage variation", order++, 0.12f, 0f, 0.35f, false));
                    break;

                case Feature.Fragmentation:
                    fields.Add(Slider(GrenadeFragments.StrengthId, "Fragment damage", order++, 1f, 0f, 2f, false));
                    break;

                case Feature.WeaponHandling:
                    fields.Add(Slider(WeaponHandling.JamId, "Base malfunction chance", order++, 0.002f, 0f, 0.025f, false));
                    break;
            }
            return order;
        }

        private static MutatorConfigurationLabel Label(string id, string text, int order)
        {
            return new MutatorConfigurationLabel
            {
                id = id,
                displayName = text,
                orderPriority = order
            };
        }

        private static BoolConfigurationField Checkbox(string id, string label, int order, bool value)
        {
            return new BoolConfigurationField
            {
                id = id,
                displayName = label,
                orderPriority = order,
                value = value
            };
        }

        /// <summary>A dropdown over a fixed list of labels. The saved value is the index.</summary>
        private static DropdownConfigurationField Choice(
            string id, string label, int order, string[] options, int index)
        {
            return new DropdownConfigurationField
            {
                id = id,
                displayName = label,
                orderPriority = order,
                value = new DropdownConfigurationField.FieldData
                {
                    index = index,
                    labels = (string[])options.Clone()
                }
            };
        }

        private static RangeConfigurationField Slider(string id, string label, int order, float value, float min, float max, bool whole)
        {
            return new RangeConfigurationField
            {
                id = id,
                displayName = label,
                orderPriority = order,
                value = new RangeConfigurationField.FieldData { value = value, min = min, max = max, wholeNumbers = whole }
            };
        }

        /// <summary>The NVIDIA GPU with the most dedicated memory, or the CPU without one.</summary>
        private static int DefaultDevice()
        {
            WaitForProbe();
            lock (Gpus)
            {
                int best = Gpus.Count; // the CPU entry
                for (int i = 0; i < Gpus.Count; i++)
                {
                    if (Gpus[i].Name.StartsWith("NVIDIA", StringComparison.OrdinalIgnoreCase) &&
                        (best == Gpus.Count || Gpus[i].Memory > Gpus[best].Memory))
                    {
                        best = i;
                    }
                }

                return best;
            }
        }

        /// <summary>GPU choices in the saved order, followed by the CPU.</summary>
        private static string[] DeviceLabels()
        {
            WaitForProbe();
            lock (Gpus)
            {
                var labels = new string[Gpus.Count + 1];
                for (int i = 0; i < Gpus.Count; i++)
                {
                    labels[i] = "GPU " + Letter(i) + ": " + Gpus[i].Name +
                        (Gpus[i].Name.StartsWith("NVIDIA", StringComparison.OrdinalIgnoreCase) ? "" : " (uses CPU)");
                }

                labels[Gpus.Count] = "CPU";
                return labels;
            }
        }

        /// <summary>A, B, ... Z, AA, AB, ...</summary>
        private static string Letter(int i)
        {
            string s = "";
            for (i++; i > 0; i = (i - 1) / 26)
            {
                s = (char)('A' + (i - 1) % 26) + s;
            }

            return s;
        }

        private static void WaitForProbe()
        {
            if (_probe != null)
            {
                _probe.Join(3000);
            }
        }

        /// <summary>The picker tile: a dark panel with the feature's colour as a band along the bottom.</summary>
        private static Texture2D Tile(Color32 accent)
        {
            const int width = 256;
            const int height = 144;
            var pixels = new Color32[width * height];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    Color32 c;
                    if (y < 18)
                    {
                        c = accent;
                    }
                    else
                    {
                        float t = (float)y / height;
                        c = Color32.Lerp(new Color32(34, 36, 32, 255), new Color32(18, 19, 17, 255), t);
                        if (((x + y) / 6) % 9 == 0)
                        {
                            c = Color32.Lerp(c, accent, 0.12f);
                        }
                    }

                    pixels[y * width + x] = c;
                }
            }

            var texture = new Texture2D(width, height, TextureFormat.RGB24, false);
            texture.SetPixels32(pixels);
            texture.Apply();
            texture.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return texture;
        }
    }
}
