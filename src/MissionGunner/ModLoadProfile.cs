using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Where the game's mod loading spends its time, written to the BepInEx log once loading ends.
    ///
    /// Two kinds of time are measured, because they are two different bottlenecks:
    ///
    ///   * <b>Main-thread work</b>, with a stopwatch around each step the loader runs itself: the
    ///     text-asset scans around every bundle, setting up each mod's weapons, vehicles, skins and
    ///     mutators, shader fixing, unloading the bundle, and every step of the worker coroutines.
    ///     Nested steps are inclusive, so a parent's time contains its children's.
    ///   * <b>Waiting</b>, sampled once per frame from the loader's own workers: how long some worker
    ///     was reading a bundle from disk, how long some worker was loading a bundle's contents, and
    ///     how long nobody was doing either. Unity does asynchronous loading in slices of each frame,
    ///     so the frame count, frame length and Unity's background-loading priority are recorded too.
    ///
    /// The slowest mods in each phase are listed by file name.
    /// </summary>
    internal static class ModLoadProfile
    {
        internal static ConfigEntry<bool> Enabled;

        internal static void Bind(ConfigFile config)
        {
            Enabled = config.Bind(
                "Mod loading cache", "Profile mod loading", true,
                "Writes a breakdown of where mod loading spent its time to the BepInEx log when loading ends.");
        }

        private static bool On
        {
            get { return Enabled != null && Enabled.Value; }
        }

        private sealed class Bucket
        {
            internal long Ticks;
            internal int Calls;
            internal long Longest;
            internal string LongestWhat;
        }

        private static readonly Dictionary<string, Bucket> Buckets = new Dictionary<string, Bucket>();
        private static readonly List<LoadModWorker> Workers = new List<LoadModWorker>();
        private static readonly Dictionary<string, double> WallByState = new Dictionary<string, double>();
        private static readonly Dictionary<string, double> DiskByFile = new Dictionary<string, double>();
        private static readonly Dictionary<string, double> ContentByFile = new Dictionary<string, double>();

        private static bool _running;
        private static float _started;
        private static float _lastSample;
        private static int _frames;
        private static double _longestFrame;
        private static string _current;

        // CPU time per native thread at the start of the load, and which one is the main thread: the
        // difference at the end shows whether one thread - Unity's loader - is the ceiling.
        private static readonly Dictionary<int, double> ThreadCpu = new Dictionary<int, double>();
        private static double _processCpu;
        private static int _mainThread;

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern int GetCurrentThreadId();

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct ThreadEntry
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ThreadID;
            public uint th32OwnerProcessID;
            public int tpBasePri;
            public int tpDeltaPri;
            public uint dwFlags;
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool Thread32First(IntPtr snapshot, ref ThreadEntry entry);

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool Thread32Next(IntPtr snapshot, ref ThreadEntry entry);

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern IntPtr OpenThread(uint access, bool inherit, uint threadId);

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool GetThreadTimes(IntPtr thread, out long creation, out long exit, out long kernel, out long user);

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern uint GetCurrentProcessId();

        /// <summary>
        /// CPU seconds of every native thread of this process, read from Windows directly: Mono's
        /// <c>Process.Threads</c> comes back empty here, and Unity's loading thread is a native one.
        /// </summary>
        private static void SnapshotThreads(Dictionary<int, double> into, out double process)
        {
            into.Clear();
            process = 0;
            IntPtr snapshot = IntPtr.Zero;
            try
            {
                uint pid = GetCurrentProcessId();
                snapshot = CreateToolhelp32Snapshot(0x4 /* TH32CS_SNAPTHREAD */, 0);
                if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
                {
                    return;
                }

                var entry = new ThreadEntry { dwSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(ThreadEntry)) };
                if (!Thread32First(snapshot, ref entry))
                {
                    return;
                }

                do
                {
                    if (entry.th32OwnerProcessID != pid)
                    {
                        continue;
                    }

                    IntPtr handle = OpenThread(0x0800 /* THREAD_QUERY_LIMITED_INFORMATION */, false, entry.th32ThreadID);
                    if (handle == IntPtr.Zero)
                    {
                        continue;
                    }

                    long creation, exit, kernel, user;
                    if (GetThreadTimes(handle, out creation, out exit, out kernel, out user))
                    {
                        double seconds = (kernel + user) / 1e7;
                        into[(int)entry.th32ThreadID] = seconds;
                        process += seconds;
                    }

                    CloseHandle(handle);
                }
                while (Thread32Next(snapshot, ref entry));
            }
            catch (Exception e)
            {
                MissionGunnerPlugin.Log.LogWarning("mod load profile: cannot read thread times: " + e.Message);
            }
            finally
            {
                if (snapshot != IntPtr.Zero && snapshot != new IntPtr(-1))
                {
                    CloseHandle(snapshot);
                }
            }
        }

        internal static void Begin()
        {
            if (!On)
            {
                return;
            }

            Buckets.Clear();
            WallByState.Clear();
            DiskByFile.Clear();
            ContentByFile.Clear();
            _running = true;
            _started = Time.realtimeSinceStartup;
            _lastSample = _started;
            _frames = 0;
            _longestFrame = 0;

            try
            {
                _mainThread = GetCurrentThreadId();
            }
            catch (Exception)
            {
                _mainThread = 0;
            }

            SnapshotThreads(ThreadCpu, out _processCpu);
        }

        /// <summary>Once per frame of the loader: what the workers have been doing since the last frame.</summary>
        internal static void Sample()
        {
            if (!_running)
            {
                return;
            }

            float now = Time.realtimeSinceStartup;
            double dt = now - _lastSample;
            _lastSample = now;
            _frames++;
            if (dt > _longestFrame)
            {
                _longestFrame = dt;
            }

            bool disk = false;
            bool content = false;
            bool waiting = false;
            for (int i = 0; i < Workers.Count; i++)
            {
                var worker = Workers[i];
                if (worker == null)
                {
                    continue;
                }

                switch (worker.state)
                {
                    case LoadModWorker.State.ReadDisk:
                        disk = true;
                        Add(DiskByFile, worker.currentFileName, dt);
                        break;
                    case LoadModWorker.State.LoadContent:
                        content = true;
                        Add(ContentByFile, worker.currentFileName, dt);
                        break;
                    case LoadModWorker.State.AwaitDisk:
                    case LoadModWorker.State.AwaitLoadContent:
                        waiting = true;
                        break;
                }
            }

            string key = disk && content ? "reading disk and loading contents at once"
                       : disk ? "only reading a bundle from disk"
                       : content ? "only loading a bundle's contents"
                       : waiting ? "workers only waiting on the loader's locks"
                       : "no worker busy (dispatch, main-thread work)";
            Add(WallByState, key, dt);
        }

        internal static void End()
        {
            if (!_running)
            {
                return;
            }

            _running = false;
            double total = Time.realtimeSinceStartup - _started;

            var text = new StringBuilder();
            text.AppendLine("mod load profile: " + total.ToString("0.00") + " s over " + _frames + " frames (average " +
                            (total / Math.Max(1, _frames) * 1000.0).ToString("0.0") + " ms, longest " +
                            (_longestFrame * 1000.0).ToString("0") + " ms); backgroundLoadingPriority " +
                            Application.backgroundLoadingPriority + ", targetFrameRate " + Application.targetFrameRate +
                            ", vSyncCount " + QualitySettings.vSyncCount + ", workers " + Workers.Count);

            var after = new Dictionary<int, double>();
            double processAfter;
            SnapshotThreads(after, out processAfter);
            if (after.Count > 0)
            {
                var busy = new List<KeyValuePair<int, double>>();
                foreach (var pair in after)
                {
                    double before;
                    ThreadCpu.TryGetValue(pair.Key, out before);
                    busy.Add(new KeyValuePair<int, double>(pair.Key, pair.Value - before));
                }

                busy.Sort((a, b) => b.Value.CompareTo(a.Value));
                text.Append("  CPU during the load: all threads " + (processAfter - _processCpu).ToString("0.00") +
                            " s (" + ((processAfter - _processCpu) / Math.Max(0.001, total)).ToString("0.00") + " cores); busiest threads:");
                for (int i = 0; i < busy.Count && i < 6; i++)
                {
                    text.Append(" " + busy[i].Value.ToString("0.00") + " s" + (busy[i].Key == _mainThread ? " (main)" : "") +
                                (i + 1 < Math.Min(6, busy.Count) ? "," : ""));
                }

                text.AppendLine();
            }

            text.AppendLine("  wall time, sampled per frame:");
            foreach (var pair in WallByState.OrderByDescending(p => p.Value))
            {
                text.AppendLine("    " + pair.Value.ToString("0.00").PadLeft(7) + " s  " + Percent(pair.Value, total) + "  " + pair.Key);
            }

            text.AppendLine("  main-thread work (inclusive):");
            foreach (var pair in Buckets.OrderByDescending(p => p.Value.Ticks))
            {
                double seconds = pair.Value.Ticks / (double)Stopwatch.Frequency;
                double longest = pair.Value.Longest / (double)Stopwatch.Frequency;
                text.AppendLine("    " + seconds.ToString("0.00").PadLeft(7) + " s  " + Percent(seconds, total) + "  " +
                                pair.Key + " x" + pair.Value.Calls + ", longest " + (longest * 1000.0).ToString("0") + " ms" +
                                (string.IsNullOrEmpty(pair.Value.LongestWhat) ? "" : " (" + pair.Value.LongestWhat + ")"));
            }

            Top(text, "  slowest to read from disk:", DiskByFile);
            Top(text, "  slowest to load contents:", ContentByFile);

            MissionGunnerPlugin.Log.LogInfo(text.ToString().TrimEnd());
            Workers.Clear();
        }

        private static void Top(StringBuilder text, string title, Dictionary<string, double> byFile)
        {
            if (byFile.Count == 0)
            {
                return;
            }

            text.AppendLine(title);
            foreach (var pair in byFile.OrderByDescending(p => p.Value).Take(8))
            {
                text.AppendLine("    " + pair.Value.ToString("0.00").PadLeft(7) + " s  " + pair.Key);
            }
        }

        private static string Percent(double part, double total)
        {
            return (total > 0 ? part / total * 100.0 : 0).ToString("0").PadLeft(3) + "%";
        }

        private static void Add(Dictionary<string, double> map, string key, double value)
        {
            if (key == null)
            {
                key = "?";
            }

            double current;
            map.TryGetValue(key, out current);
            map[key] = current + value;
        }

        private static long Start()
        {
            return _running ? Stopwatch.GetTimestamp() : 0;
        }

        private static void Stop(string bucket, long started)
        {
            if (!_running || started == 0)
            {
                return;
            }

            long elapsed = Stopwatch.GetTimestamp() - started;
            Bucket entry;
            if (!Buckets.TryGetValue(bucket, out entry))
            {
                entry = new Bucket();
                Buckets[bucket] = entry;
            }

            entry.Ticks += elapsed;
            entry.Calls++;
            if (elapsed > entry.Longest)
            {
                entry.Longest = elapsed;
                entry.LongestWhat = _current;
            }
        }

        /// <summary>The loader's <c>bundle.Unload(false)</c>, timed. Called in its place by <see cref="ModCache"/>'s rewrite.</summary>
        public static void Unload(AssetBundle bundle, bool unloadAllLoadedObjects)
        {
            long t = Start();
            bundle.Unload(unloadAllLoadedObjects);
            Stop("AssetBundle.Unload", t);
        }

        // ------------------------------------------------------------------ hooks

        [HarmonyPatch(typeof(LoadContentDialog), "RegisterWorker")]
        private static class RegisterWorkerPatch
        {
            private static void Postfix(int index, LoadModWorker worker)
            {
                if (index == 0)
                {
                    Workers.Clear();
                }

                Workers.Add(worker);
            }
        }

        /// <summary>Every main-thread step the loader runs, by name. Missing methods are skipped, not fatal.</summary>
        [HarmonyPatch]
        private static class StepsPatch
        {
            private static readonly Dictionary<MethodBase, string> Names = new Dictionary<MethodBase, string>();

            private static IEnumerable<MethodBase> TargetMethods()
            {
                Names.Clear();
                Want(typeof(ModManager), "RequestDiskRead", "RequestDiskRead");
                Want(typeof(ModManager), "RequestBundleLoad", "RequestBundleLoad (text-asset scan when it succeeds)");
                Want(typeof(ModManager), "ReleaseBundleLoadAndAssignRSBundleID", "ReleaseBundleLoadAndAssignRSBundleID (text-asset scan + Except)");
                Want(typeof(ModManager), "OnWorkerContentObjectReady", "OnWorkerContentObjectReady (all content setup)");
                Want(typeof(ModManager), "LoadWeaponContent", "  LoadWeaponContent");
                Want(typeof(ModManager), "LoadVehicleContent", "  LoadVehicleContent");
                Want(typeof(ModManager), "LoadSkinContent", "  LoadSkinContent");
                Want(typeof(ModManager), "LoadMutatorContent", "  LoadMutatorContent");
                Want(typeof(ModManager), "PreprocessContentModPrefab", "  PreprocessContentModPrefab");
                Want(typeof(ModManager), "PreprocessWeaponEntryPrefab", "  PreprocessWeaponEntryPrefab");
                Want(typeof(ModManager), "ExtractBundleEditorVersion", "ExtractBundleEditorVersion (opens each file)");
                Want(typeof(ModManager), "FinalizeLoadedModContent", "FinalizeLoadedModContent");
                Want(AccessTools.TypeByName("FixBundleShaders"), "FixAllRendererShadersRecursive", "  FixBundleShaders.FixAllRendererShadersRecursive");
                Want(AccessTools.TypeByName("PrefabSanitizer"), "SanitizePrefabContainer", "  PrefabSanitizer.SanitizePrefabContainer");
                Want(AccessTools.TypeByName("ModContextPrefabVisitor"), "VisitPrefabContainer", "  ModContextPrefabVisitor.VisitPrefabContainer");

                MethodBase step = AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(LoadModWorker), "LoadContentFileAsync"));
                if (step != null)
                {
                    Names[step] = "LoadModWorker steps (MoveNext, everything a worker does on the main thread)";
                }

                return Names.Keys;
            }

            private static void Want(Type type, string method, string name)
            {
                if (type == null)
                {
                    return;
                }

                foreach (var candidate in AccessTools.GetDeclaredMethods(type))
                {
                    if (candidate.Name == method && !candidate.IsAbstract && !candidate.ContainsGenericParameters)
                    {
                        Names[candidate] = name;
                    }
                }
            }

            private static void Prefix(MethodBase __originalMethod, object[] __args, out long __state)
            {
                __state = Start();

                // Name the mod a slow step was working on, so "longest" says which one it was.
                if (_running && __args != null)
                {
                    for (int i = 0; i < __args.Length; i++)
                    {
                        var info = __args[i] as ModContentInformation;
                        if (info != null)
                        {
                            _current = System.IO.Path.GetFileName(info.bundlePath);
                            break;
                        }

                        var file = __args[i] as string;
                        if (file != null && file.EndsWith(".rfc", StringComparison.OrdinalIgnoreCase))
                        {
                            _current = System.IO.Path.GetFileName(file);
                            break;
                        }
                    }
                }
            }

            private static void Postfix(MethodBase __originalMethod, long __state)
            {
                string name;
                if (__state != 0 && Names.TryGetValue(__originalMethod, out name))
                {
                    Stop(name, __state);
                }
            }
        }
    }
}
