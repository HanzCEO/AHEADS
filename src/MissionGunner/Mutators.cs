using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Ravenfield.Configuration;
using Ravenfield.Mutator.Configuration;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// One mutator per feature, named "AHEADS: Feature Name", in the game's own mutator picker. They
    /// are feature flags and nothing else: a feature runs only in a match its mutator is ticked for
    /// (and while its own Enabled config entry is on).
    ///
    /// One mutator covers one decision, not one source file. Bot Navigation carries both the
    /// navigation stabiliser and the milsim movement doctrine, because <see cref="BotDirector"/>
    /// resolves them in a single pass: giving them separate switches let either be ticked without the
    /// other and made two mutators control one behaviour.
    ///
    /// Ravenfield only knows mutators from content mods, so these are added to
    /// <see cref="ModManager.loadedMutators"/> by hand each time the game finishes loading content,
    /// under a mod of their own (<see cref="ModInformation"/> with directory "MissionGunner") that the
    /// saved setup is matched against, and are saved with the instant action setup like any other
    /// mutator. The prefab the game spawns for an active mutator is an empty, inactive object; the
    /// features read <see cref="Active"/> instead.
    ///
    /// Ear Pro carries its own settings (<see cref="EarPro"/>), and so does Suppression
    /// (<see cref="Suppression"/>): the vignette, the concussion and how long it lasts. The Harp Visor
    /// carries two (<see cref="Visor"/>): marker size and spotting range. Bot Navigation carries
    /// three (<see cref="Milsim"/>): bound length, corner check and squad spacing. Squad voices has
    /// three:
    /// which ear the
    /// squad net and the platoon net each play in (<see cref="CommsEar"/>), and where the voice
    /// server runs. The device dropdown lists
    /// every GPU this machine has, as GPU A, GPU B, GPU C... in the order Windows (DXGI) lists them,
    /// each with its name, then the CPU. The list is made afresh at each game start, so a GPU added
    /// or removed shows up the next time.
    /// </summary>
    internal static class Mutators
    {
        internal enum Feature
        {
            Vegetation,
            Concealment,
            BotNavigation,
            RouteVariety,
            RagdollStance,
            Compass,
            Brotherhood,
            Voices,
            Tactics,
            EarPro,
            Platoon,
            Suppression,
            HarpVisor
        }

        private static readonly string[] Names =
        {
            "AHEADS: Full Vegetation Render",
            "AHEADS: Concealment",
            "AHEADS: Bot Navigation",
            "AHEADS: Bot Route Variety",
            "AHEADS: Ragdoll Stance",
            "AHEADS: Compass",
            "AHEADS: Long Live The Brotherhood",
            "AHEADS: Squad Voices",
            "AHEADS: Squad Tactics",
            "AHEADS: Ear Pro",
            "AHEADS: Platoon Coordination",
            "AHEADS: Suppression",
            "AHEADS: Harp Visor"
        };

        private static readonly string[] Descriptions =
        {
            "Trees and ground cover keep full detail at any range: no billboards, LOD swaps or culled grass.",
            "Foliage and vehicle hulls hide you from bots, and bots keep hunting where they last saw you.",
            "Bots move like a trained section: no re-pathing every frame or zig-zagging up close, squads " +
                "bound under fire, walk instead of sprinting into a fight, check their corners and keep " +
                "their spacing.",
            "Every bot walks its own slightly bent route instead of the same straight line.",
            "Knocked over while crouched or prone, you and the bots get up in that stance.",
            "A bearing strip at the top of the screen.",
            "You spawn with a full fire team that forms up, takes roles from your loadout and calls out threats.",
            "Your squadmates speak their callouts out loud. Needs Long Live The Brotherhood.",
            "Both teams take cover under fire, keep squads together, watch the contact, flank for each other " +
                "and send squads where the enemy has been seen.",
            "You wear electronic hearing protection like the US Army's TCAPS: quiet sounds are raised, " +
                "gunfire and blasts are clamped, squad radio plays in your ear and blasts no longer deafen you for long.",
            "The 2 to 4 squads around you form a platoon: their leaders report contacts, objectives and " +
                "moves on the platoon net, ask each other for support, and answer when you call for it. " +
                "Needs Long Live The Brotherhood.",
            "Rounds passing close darken the edges of your screen, a nearby blast flashes white and " +
                "leaves a smeared afterimage of the moment it landed, and bots are reluctant to advance " +
                "into ground that is under fire.",
            "A combat visor you always wear: enemies you can see are bracketed with their range, your fire " +
                "team is marked, and the squad's known contacts are shown where they were last seen."
        };

        private static readonly Color32[] Accents =
        {
            new Color32(86, 128, 64, 255),
            new Color32(60, 96, 72, 255),
            new Color32(72, 104, 136, 255),
            new Color32(96, 112, 140, 255),
            new Color32(140, 104, 64, 255),
            new Color32(160, 144, 88, 255),
            new Color32(150, 60, 50, 255),
            new Color32(120, 80, 140, 255),
            new Color32(176, 96, 48, 255),
            new Color32(64, 120, 120, 255),
            new Color32(110, 120, 60, 255),
            new Color32(104, 100, 92, 255),
            new Color32(52, 92, 120, 255)
        };

        private const string DeviceField = "device";

        internal const string SquadCommsField = "squadComms";
        internal const string PlatoonCommsField = "platoonComms";
        private static readonly string[] Ears = { "Left ear", "Right ear", "Both ears" };

        private static readonly MethodInfo RegisterMutator = AccessTools.Method(typeof(ModManager), "RegisterMutator");

        private static MutatorEntryData[] _entries;
        private static bool _registered;
        private static readonly bool[] On = new bool[Names.Length];
        private static int _frame = -1;

        private sealed class Gpu
        {
            internal int Index; // DirectML device id
            internal string Name;
            internal long Memory; // dedicated, MB
        }

        private static Thread _probe;
        private static readonly List<Gpu> Gpus = new List<Gpu>();

        /// <summary>
        /// Lists the GPUs with the voice server's own DXGI order (the order DirectML's device ids
        /// follow), in the background from plugin start, so the device dropdown can name them.
        /// </summary>
        internal static void ProbeGpus(string voiceExe)
        {
            if (_probe != null || !File.Exists(voiceExe))
            {
                return;
            }

            _probe = new Thread(() =>
            {
                try
                {
                    var info = new ProcessStartInfo
                    {
                        FileName = voiceExe,
                        Arguments = "--adapters",
                        WorkingDirectory = Path.GetDirectoryName(voiceExe),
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

                            int index;
                            if (!int.TryParse(line.Substring(0, colon), NumberStyles.Integer, CultureInfo.InvariantCulture, out index))
                            {
                                continue;
                            }

                            long mb;
                            long.TryParse(line.Substring(paren + 2).Split(' ')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out mb);
                            lock (Gpus)
                            {
                                Gpus.Add(new Gpu { Index = index, Name = line.Substring(colon + 2, paren - colon - 2), Memory = mb });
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

        /// <summary>Whether the feature's mutator is ticked for the current match (or the one being set up).</summary>
        internal static bool Active(Feature feature)
        {
            if (!_registered)
            {
                return false;
            }

            if (_frame != Time.frameCount)
            {
                _frame = Time.frameCount;
                var game = GameManager.instance;
                var active = game != null && game.gameInfo != null ? game.gameInfo.activeMutators : null;
                for (int i = 0; i < _entries.Length; i++)
                {
                    On[i] = active != null && active.Contains(_entries[i]);
                }
            }

            return On[(int)feature];
        }

        /// <summary>A slider on the feature's mutator; <paramref name="fallback"/> before the mutators exist.</summary>
        internal static float Range(Feature feature, string id, float fallback)
        {
            try
            {
                return _registered ? ModManager.GetMutatorConfiguration(_entries[(int)feature]).GetRange(id) : fallback;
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
                return _registered ? ModManager.GetMutatorConfiguration(_entries[(int)feature]).GetBool(id) : fallback;
            }
            catch (Exception)
            {
                return fallback;
            }
        }

        /// <summary>
        /// The stereo pan for a comms net on the Squad voices mutator: -1 the left ear, 1 the right,
        /// 0 both. Dual-net headsets put one radio in each ear so two nets can be told apart.
        /// </summary>
        internal static float CommsEar(string field, int fallback)
        {
            int index = fallback;
            try
            {
                if (_registered)
                {
                    index = ModManager.GetMutatorConfiguration(_entries[(int)Feature.Voices]).GetDropdown(field);
                }
            }
            catch (Exception)
            {
                index = fallback;
            }

            return index == 0 ? -1f : index == 1 ? 1f : 0f;
        }

        /// <summary>The voice server's --device argument from the Squad voices mutator: an adapter index or "cpu".</summary>
        internal static string VoiceDevice()
        {
            if (!_registered)
            {
                return "cpu";
            }

            int index;
            try
            {
                index = ModManager.GetMutatorConfiguration(_entries[(int)Feature.Voices]).GetDropdown(DeviceField);
            }
            catch (Exception)
            {
                index = DefaultDevice();
            }

            lock (Gpus)
            {
                // The last entry, and anything past the GPUs this machine has now, is the CPU.
                return index >= 0 && index < Gpus.Count
                    ? Gpus[index].Index.ToString(CultureInfo.InvariantCulture)
                    : "cpu";
            }
        }

        private static void Create()
        {
            var mod = new ModInformation("", true)
            {
                directoryName = "MissionGunner",
                title = "AHEADS",
                description = "Mission Gunner features, one mutator each.",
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

            _entries[(int)Feature.Voices].configuration.dropdowns = new[]
            {
                Ear(SquadCommsField, "Squad comms", 0, 0),
                Ear(PlatoonCommsField, "Platoon comms", 1, 1),
                new DropdownConfigurationField
                {
                    id = DeviceField,
                    displayName = "Voice device",
                    orderPriority = 2,
                    value = new DropdownConfigurationField.FieldData { index = DefaultDevice(), labels = DeviceLabels() }
                }
            };

            var earPro = _entries[(int)Feature.EarPro].configuration;
            earPro.ranges = new[]
            {
                Slider(EarPro.GainId, "Hear-through gain (dB)", 0, EarPro.DefaultGain, 0f, 18f, true),
                Slider(EarPro.LimitId, "Output limit (dB below full)", 1, EarPro.DefaultLimit, -40f, 0f, true),
                Slider(EarPro.RecoveryId, "Recovery after a shot (ms)", 2, EarPro.DefaultRecovery, 20f, 1000f, true),
                Slider(EarPro.DeafId, "Deafness after a blast (s)", 4, EarPro.DefaultDeafSeconds, 0f, 5f, false)
            };
            earPro.bools = new[]
            {
                new BoolConfigurationField
                {
                    id = EarPro.RadioId,
                    displayName = "Squad radio in the ear",
                    orderPriority = 3,
                    value = EarPro.DefaultRadioInEar
                }
            };

            var suppression = _entries[(int)Feature.Suppression].configuration;
            suppression.ranges = new[]
            {
                Slider(Suppression.VignetteId, "Near-miss vignette", 0, Suppression.DefaultVignette, 0f, 1f, false),
                Slider(Suppression.ConcussionId, "Concussion strength", 1, Suppression.DefaultConcussion, 0f, 1f, false),
                Slider(Suppression.ConcussionSecondsId, "Afterimage (s)", 2, Suppression.DefaultConcussionSeconds, 0.5f, 8f, false)
            };

            var visor = _entries[(int)Feature.HarpVisor].configuration;
            visor.ranges = new[]
            {
                Slider(Visor.MarkerSizeId, "Marker size", 0, Visor.DefaultMarkerSize, 0.4f, 2.5f, false),
                Slider(Visor.SpottingRangeId, "Spotting range (m)", 1, Visor.DefaultSpottingRange, 50f, 1200f, true)
            };

            // Movement doctrine now lives on the Bot Navigation mutator: BotDirector resolves both
            // the navigation smoothing and the milsim policies in one place, so they are one feature
            // with one switch.
            var navigation = _entries[(int)Feature.BotNavigation].configuration;
            navigation.ranges = new[]
            {
                Slider(Milsim.BoundSecondsId, "Bound length (s)", 0, Milsim.DefaultBoundSeconds, 1f, 10f, false),
                Slider(Milsim.CornerPauseId, "Corner check (s)", 1, Milsim.DefaultCornerPause, 0f, 2f, false),
                Slider(Milsim.SpacingId, "Squad spacing (m)", 2, Milsim.DefaultSpacing, 0f, 10f, false)
            };

            // The fire team size is the one Brotherhood setting worth changing from the match setup
            // rather than the config file, so it is on both.
            var brotherhood = _entries[(int)Feature.Brotherhood].configuration;
            brotherhood.ranges = new[]
            {
                Slider(Lltb.SquadSizeId, "Fire team size", 0, Lltb.DefaultSquadSize, 2f, 8f, true)
            };
        }

        private static DropdownConfigurationField Ear(string id, string label, int order, int ear)
        {
            return new DropdownConfigurationField
            {
                id = id,
                displayName = label,
                orderPriority = order,
                value = new DropdownConfigurationField.FieldData { index = ear, labels = (string[])Ears.Clone() }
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

        /// <summary>The GPU with the most dedicated memory, as the server's own auto picks; the CPU without one.</summary>
        private static int DefaultDevice()
        {
            WaitForProbe();
            lock (Gpus)
            {
                int best = Gpus.Count; // the CPU entry
                for (int i = 0; i < Gpus.Count; i++)
                {
                    if (best == Gpus.Count || Gpus[i].Memory > Gpus[best].Memory)
                    {
                        best = i;
                    }
                }

                return best;
            }
        }

        /// <summary>"GPU A: name", "GPU B: name"... for every GPU found, then "CPU (slowest)".</summary>
        private static string[] DeviceLabels()
        {
            WaitForProbe();
            lock (Gpus)
            {
                var labels = new string[Gpus.Count + 1];
                for (int i = 0; i < Gpus.Count; i++)
                {
                    labels[i] = "GPU " + Letter(i) + ": " + Gpus[i].Name;
                }

                labels[Gpus.Count] = "CPU (slowest)";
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
