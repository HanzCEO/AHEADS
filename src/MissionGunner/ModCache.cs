using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Faster mod loading: every content mod is unpacked once into a cache folder, and the game
    /// loads that copy instead of the original.
    ///
    /// <b>The bottleneck.</b> Workshop content mods (<c>.rfc</c>) are built LZMA-compressed - every
    /// one installed here is. LZMA is a single stream: Unity cannot read any of a bundle until it
    /// has decompressed the whole of it into memory, on one core, at a few tens of megabytes a
    /// second. On top of that the game's loader lets only one worker read from disk at a time
    /// (<c>ModManager.RequestDiskRead</c>), so the decompression of every mod runs one after
    /// another. That is why more loader workers do nothing: they all queue on the same lock, behind
    /// the same single-core decompression. 423 MB of LZMA took about 20 s.
    ///
    /// <b>The workaround.</b> Unity can rewrite a bundle into a different compression itself
    /// (<c>AssetBundle.RecompressAssetBundleAsync</c>, on its own loader - no threads of ours). The
    /// cache holds each mod as LZ4, which Unity opens almost instantly and decompresses in small
    /// chunks only as assets are read, or uncompressed, which is faster still and larger. The
    /// loader's call to <c>AssetBundle.LoadFromFileAsync</c> is pointed at the cached copy; the game
    /// still sees the original path everywhere else - for its version check, its patch files, and
    /// its error messages.
    ///
    /// <b>Building the cache.</b> Before the game's loader starts, every active content mod that has
    /// no cached copy is unpacked, one after another at full priority, with the loading bar showing
    /// it; then the loader runs and finds every mod already in the cache. That launch costs about
    /// what an uncached one always did - the LZMA has to be decompressed once either way - and every
    /// launch after it skips the decompression. (Unpacking in the background after loading was tried
    /// first: at low priority one large mod took a minute, and nobody sits in the menu that long.)
    /// A copy is written under a temporary name and only renamed into place when Unity reports
    /// success, so a crash or a quit half way never leaves a broken bundle behind; a mod Unity cannot
    /// unpack keeps loading from its original.
    ///
    /// <b>Staying correct.</b> A cached copy is named after the original's full path, size and
    /// modification time, and the format. A Workshop update changes those, so the stale copy is
    /// simply never asked for again - and copies nobody has asked for in a while are deleted.
    /// </summary>
    internal static class ModCache
    {
        internal enum CacheFormat
        {
            LZ4,
            Uncompressed
        }

        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<string> Folder;
        internal static ConfigEntry<CacheFormat> Format;
        internal static ConfigEntry<int> PruneDays;
        internal static ConfigEntry<bool> FullSpeed;

        private const string Extension = ".rfc";
        private const string Partial = ".partial";

        private static bool _pruned;
        private static int _hits;
        private static int _misses;

        internal static void Bind(ConfigFile config)
        {
            Enabled = config.Bind(
                "Mod loading cache", "Enabled", true,
                "Loads content mods from an unpacked copy in the cache folder instead of the LZMA-compressed " +
                "original, which the game has to decompress whole, on one core, one mod at a time. A mod with " +
                "no copy yet is unpacked once before loading; every launch after that skips the decompression.");

            Folder = config.Bind(
                "Mod loading cache", "Folder", "",
                "Where the unpacked mods are kept. Empty: BepInEx\\cache\\MissionGunner\\mods. Needs roughly twice " +
                "the size of the installed mods for LZ4, three times for Uncompressed.");

            Format = config.Bind(
                "Mod loading cache", "Format", CacheFormat.LZ4,
                "LZ4: opens almost instantly, decompressed in small chunks as it is read, about twice the size of " +
                "the originals. Uncompressed: no decompression at all, larger still. Changing it rebuilds the cache.");

            FullSpeed = config.Bind(
                "Mod loading cache", "Load at full speed", true,
                "While mods load, gives Unity's background loader most of every frame instead of the few " +
                "milliseconds the game allows it (backgroundLoadingPriority BelowNormal - measured as 91% of the " +
                "load time). The game's own settings come back the moment loading ends.");

            PruneDays = config.Bind(
                "Mod loading cache", "Delete copies unused for (days)", 14,
                new ConfigDescription(
                    "A cached copy no launch has asked for in this long - an unsubscribed mod, or the old copy of " +
                    "an updated one - is deleted. 0 keeps everything.",
                    new AcceptableValueRange<int>(0, 365)));
        }

        private static string Root
        {
            get
            {
                string folder = Folder != null ? Folder.Value : null;
                if (string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(folder.Trim()))
                {
                    return Path.Combine(Path.Combine(Paths.CachePath, "MissionGunner"), "mods");
                }

                return folder.Trim();
            }
        }

        /// <summary>Replaces the loader's <c>AssetBundle.LoadFromFileAsync(path)</c>: the cached copy when there is one.</summary>
        public static AssetBundleCreateRequest LoadFromFileAsync(string path)
        {
            return AssetBundle.LoadFromFileAsync(Redirect(path));
        }

        /// <summary>Replaces the loader's synchronous <c>AssetBundle.LoadFromFile(path)</c>.</summary>
        public static AssetBundle LoadFromFile(string path)
        {
            return AssetBundle.LoadFromFile(Redirect(path));
        }

        private static string Redirect(string path)
        {
            try
            {
                if (Enabled == null || !Enabled.Value || string.IsNullOrEmpty(path) ||
                    !path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
                {
                    return path;
                }

                var source = new FileInfo(path);
                if (!source.Exists)
                {
                    return path;
                }

                string cached = CachedPath(source);
                if (File.Exists(cached))
                {
                    _hits++;

                    // The copy's own timestamp is its "last asked for", which is what pruning reads.
                    try
                    {
                        File.SetLastWriteTimeUtc(cached, DateTime.UtcNow);
                    }
                    catch (Exception)
                    {
                    }

                    return cached;
                }

                _misses++;
            }
            catch (Exception e)
            {
                MissionGunnerPlugin.Log.LogWarning("mod cache: " + e.Message + " - loading " + path + " directly");
            }

            return path;
        }

        /// <summary>
        /// The cached copy's path: readable (the mod's file name) and exact (a hash of everything that
        /// would make an old copy wrong - path, size, modification time and format).
        /// </summary>
        private static string CachedPath(FileInfo source)
        {
            string key = source.FullName.ToLowerInvariant() + "|" + source.Length + "|" +
                         source.LastWriteTimeUtc.Ticks + "|" + Format.Value;

            string hash;
            using (var sha = SHA1.Create())
            {
                byte[] digest = sha.ComputeHash(Encoding.UTF8.GetBytes(key));
                var text = new StringBuilder(16);
                for (int i = 0; i < 8; i++)
                {
                    text.Append(digest[i].ToString("x2"));
                }

                hash = text.ToString();
            }

            string name = Path.GetFileNameWithoutExtension(source.Name);
            var safe = new StringBuilder(name.Length);
            foreach (char c in name)
            {
                safe.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
                if (safe.Length >= 40)
                {
                    break;
                }
            }

            return Path.Combine(Root, safe + "." + hash + Extension);
        }

        /// <summary>Called when the game has finished loading all content: says how much came from the cache.</summary>
        internal static void OnContentLoaded()
        {
            if (Enabled == null || !Enabled.Value || _hits + _misses == 0)
            {
                return;
            }

            MissionGunnerPlugin.Log.LogInfo(
                "mod cache: " + _hits + " of " + (_hits + _misses) + " content mods loaded from the cache " +
                "(the game's own \"Mod Content loaded in\" line in Player.log has the time).");
            _hits = 0;
            _misses = 0;
        }

        /// <summary>
        /// The game's <c>LoadAllModContent</c>, with the cache built first: Unity runs a nested
        /// iterator to the end before resuming the outer one, so the loader starts only once every
        /// mod it is about to open has its cached copy.
        /// </summary>
        private static IEnumerator WithCache(IEnumerator load)
        {
            if (Enabled != null && Enabled.Value)
            {
                yield return Unpack();
            }

            var boost = FullSpeed != null && FullSpeed.Value ? Boost.Apply() : null;
            ModLoadProfile.Begin();
            while (true)
            {
                bool more;
                try
                {
                    more = load.MoveNext();
                }
                catch (Exception)
                {
                    ModLoadProfile.End();
                    if (boost != null)
                    {
                        boost.Restore();
                    }

                    throw;
                }

                if (!more)
                {
                    break;
                }

                ModLoadProfile.Sample();
                yield return load.Current;
            }

            ModLoadProfile.End();
            if (boost != null)
            {
                boost.Restore();
            }
        }

        /// <summary>
        /// Unity's background loading, unthrottled for the length of the mod load.
        ///
        /// Asynchronous loading reads and decompresses on Unity's own loading thread, but finishing
        /// each loaded object, and handing textures and meshes to the GPU, happens on the main thread
        /// in a slice of every frame. The game runs with <c>backgroundLoadingPriority</c> BelowNormal -
        /// about 4 ms of each frame - and the default 2 ms GPU-upload slice with a 16 MB ring buffer,
        /// and spends the rest of each frame drawing the menu at its frame-rate cap. Measured: 91% of a
        /// 11.7 s mod load was spent with workers waiting on exactly that. High gives the loader up to
        /// 50 ms a frame; the upload slice and buffer are raised to match so textures do not become the
        /// next queue. The loading bar updates less often while it runs; nothing else changes.
        /// </summary>
        private sealed class Boost
        {
            private ThreadPriority _priority;
            private int _uploadSlice;
            private int _uploadBuffer;

            internal static Boost Apply()
            {
                var boost = new Boost();
                try
                {
                    boost._priority = Application.backgroundLoadingPriority;
                    boost._uploadSlice = QualitySettings.asyncUploadTimeSlice;
                    boost._uploadBuffer = QualitySettings.asyncUploadBufferSize;

                    Application.backgroundLoadingPriority = ThreadPriority.High;
                    QualitySettings.asyncUploadTimeSlice = Mathf.Max(boost._uploadSlice, 33);
                    QualitySettings.asyncUploadBufferSize = Mathf.Max(boost._uploadBuffer, 256);

                    MissionGunnerPlugin.Log.LogInfo(
                        "mod cache: loading at full speed (backgroundLoadingPriority " + boost._priority + " -> High, upload slice " +
                        boost._uploadSlice + " -> " + QualitySettings.asyncUploadTimeSlice + " ms, upload buffer " +
                        boost._uploadBuffer + " -> " + QualitySettings.asyncUploadBufferSize + " MB).");
                }
                catch (Exception e)
                {
                    MissionGunnerPlugin.Log.LogWarning("mod cache: could not raise the loading priority: " + e.Message);
                }

                return boost;
            }

            internal void Restore()
            {
                try
                {
                    Application.backgroundLoadingPriority = _priority;
                    QualitySettings.asyncUploadTimeSlice = _uploadSlice;
                    QualitySettings.asyncUploadBufferSize = _uploadBuffer;
                }
                catch (Exception)
                {
                }
            }
        }

        /// <summary>Unpacks every active content mod that has no cached copy yet, at full priority.</summary>
        private static IEnumerator Unpack()
        {
            var missing = new List<FileInfo>();
            long total = 0;

            try
            {
                Directory.CreateDirectory(Root);

                if (!_pruned)
                {
                    _pruned = true;
                    Prune();
                }

                var manager = ModManager.instance;
                var mods = manager != null ? manager.GetActiveMods() : null;
                if (mods != null)
                {
                    foreach (var mod in mods)
                    {
                        if (mod == null || mod.content == null)
                        {
                            continue;
                        }

                        foreach (var file in mod.content.GetGameContent())
                        {
                            if (file != null && file.Exists &&
                                file.Name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) &&
                                !File.Exists(CachedPath(file)))
                            {
                                missing.Add(file);
                                total += file.Length;
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                MissionGunnerPlugin.Log.LogWarning("mod cache: cannot prepare " + Root + ": " + e.Message + "; mods load uncached.");
                yield break;
            }

            if (missing.Count == 0)
            {
                yield break;
            }

            // LZMA packs a mod down to a half or a third of its real size; do not start filling a
            // disk that cannot hold the result.
            if (!HasRoomFor(total * (Format.Value == CacheFormat.Uncompressed ? 4L : 3L)))
            {
                yield break;
            }

            MissionGunnerPlugin.Log.LogInfo(
                "mod cache: unpacking " + missing.Count + " content mods (" + (total / 1000000L) + " MB) into " + Root +
                " - once; later launches load them from there.");

            float started = Time.realtimeSinceStartup;
            long done = 0;
            long written = 0;
            int built = 0;

            for (int i = 0; i < missing.Count; i++)
            {
                FileInfo source = missing[i];
                string cached = CachedPath(source);
                string partial = cached + Partial;
                TryDelete(partial);

                AssetBundleRecompressOperation operation = null;
                try
                {
                    operation = AssetBundle.RecompressAssetBundleAsync(
                        source.FullName, partial,
                        Format.Value == CacheFormat.Uncompressed ? BuildCompression.UncompressedRuntime : BuildCompression.LZ4Runtime,
                        0, UnityEngine.ThreadPriority.High);
                }
                catch (Exception e)
                {
                    MissionGunnerPlugin.Log.LogWarning("mod cache: cannot unpack " + source.Name + ": " + e.Message);
                }

                if (operation != null)
                {
                    while (!operation.isDone)
                    {
                        SetProgress((done + source.Length * operation.progress) / Math.Max(1L, total));
                        yield return null;
                    }

                    if (operation.success && File.Exists(partial))
                    {
                        try
                        {
                            TryDelete(cached);
                            File.Move(partial, cached);
                            built++;
                            written += new FileInfo(cached).Length;
                        }
                        catch (Exception e)
                        {
                            MissionGunnerPlugin.Log.LogWarning("mod cache: cannot store " + source.Name + ": " + e.Message);
                            TryDelete(partial);
                        }
                    }
                    else
                    {
                        MissionGunnerPlugin.Log.LogWarning(
                            "mod cache: Unity could not unpack " + source.Name + " (" + operation.result + ": " +
                            operation.humanReadableResult + "); it keeps loading from the original.");
                        TryDelete(partial);
                    }
                }

                done += source.Length;
                SetProgress((float)done / Math.Max(1L, total));
            }

            MissionGunnerPlugin.Log.LogInfo(
                "mod cache: unpacked " + built + " of " + missing.Count + " content mods (" + (written / 1000000L) +
                " MB written) in " + (Time.realtimeSinceStartup - started).ToString("0.0") + " s.");
        }

        private static void SetProgress(float progress)
        {
            try
            {
                LoadContentDialog.SetProgress(Mathf.Clamp01(progress));
            }
            catch (Exception)
            {
            }
        }

        private static bool HasRoomFor(long bytes)
        {
            try
            {
                string drive = Path.GetPathRoot(Path.GetFullPath(Root));
                if (string.IsNullOrEmpty(drive))
                {
                    return true;
                }

                var info = new DriveInfo(drive);
                if (info.IsReady && info.AvailableFreeSpace < bytes + 2000000000L)
                {
                    MissionGunnerPlugin.Log.LogWarning(
                        "mod cache: " + drive + " has " + (info.AvailableFreeSpace / 1000000L) + " MB free, the cache needs about " +
                        (bytes / 1000000L) + " MB more; mods load uncached. Point the cache folder at a bigger drive.");
                    return false;
                }
            }
            catch (Exception)
            {
            }

            return true;
        }

        /// <summary>Leftover partial copies, and copies nobody has asked for in <see cref="PruneDays"/> days.</summary>
        private static void Prune()
        {
            try
            {
                DateTime cutoff = DateTime.UtcNow.AddDays(-Mathf.Max(0, PruneDays.Value));
                foreach (string file in Directory.GetFiles(Root))
                {
                    if (file.EndsWith(Partial, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDelete(file);
                    }
                    else if (PruneDays.Value > 0 && file.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) &&
                             File.GetLastWriteTimeUtc(file) < cutoff)
                    {
                        TryDelete(file);
                    }
                }
            }
            catch (Exception e)
            {
                MissionGunnerPlugin.Log.LogWarning("mod cache: could not tidy " + Root + ": " + e.Message);
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception)
            {
            }
        }

        // ------------------------------------------------------------------ hooks

        private static readonly MethodInfo LoadAsync = AccessTools.Method(typeof(AssetBundle), "LoadFromFileAsync", new[] { typeof(string) });
        private static readonly MethodInfo LoadSync = AccessTools.Method(typeof(AssetBundle), "LoadFromFile", new[] { typeof(string) });
        private static readonly MethodInfo UnloadBundle = AccessTools.Method(typeof(AssetBundle), "Unload", new[] { typeof(bool) });

        /// <summary>
        /// Rewrites the loader's calls rather than patching <c>AssetBundle</c> itself: the Unity method
        /// is a one-line wrapper over an internal call that Mono may well inline into the caller, and
        /// every other bundle the game opens - maps, its own data - is none of this cache's business.
        /// </summary>
        private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, string where)
        {
            int replaced = 0;
            foreach (var instruction in instructions)
            {
                if ((instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt) && instruction.operand is MethodInfo)
                {
                    var method = (MethodInfo)instruction.operand;
                    if (method == LoadAsync)
                    {
                        instruction.opcode = OpCodes.Call;
                        instruction.operand = AccessTools.Method(typeof(ModCache), "LoadFromFileAsync");
                        replaced++;
                    }
                    else if (method == LoadSync)
                    {
                        instruction.opcode = OpCodes.Call;
                        instruction.operand = AccessTools.Method(typeof(ModCache), "LoadFromFile");
                        replaced++;
                    }
                    else if (method == UnloadBundle)
                    {
                        // Same stack shape (bundle, bool), so the call is swapped for the timed one.
                        instruction.opcode = OpCodes.Call;
                        instruction.operand = AccessTools.Method(typeof(ModLoadProfile), "Unload");
                    }
                }

                yield return instruction;
            }

            if (replaced == 0)
            {
                MissionGunnerPlugin.Log.LogWarning("mod cache: found no bundle load in " + where + "; mods load uncached.");
            }
        }

        // LoadModWorker.LoadContentFileAsync is an iterator: its body is the compiler-generated MoveNext.
        [HarmonyPatch]
        private static class LoadContentFileAsyncPatch
        {
            private static MethodBase TargetMethod()
            {
                return AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(LoadModWorker), "LoadContentFileAsync"));
            }

            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                return Rewrite(instructions, "LoadModWorker.LoadContentFileAsync");
            }
        }

        [HarmonyPatch(typeof(LoadModWorker), "LoadContentFile")]
        private static class LoadContentFilePatch
        {
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                return Rewrite(instructions, "LoadModWorker.LoadContentFile");
            }
        }

        // ModManager.LoadAllModContent(int): the whole load, as the coroutine the game starts. The
        // returned iterator is wrapped so the cache is built before the loader's first step.
        [HarmonyPatch(typeof(ModManager), "LoadAllModContent")]
        private static class LoadAllModContentPatch
        {
            private static void Postfix(ref IEnumerator __result)
            {
                if (__result != null)
                {
                    __result = WithCache(__result);
                }
            }
        }

        [HarmonyPatch(typeof(ModManager), "FinalizeLoadedModContent")]
        private static class FinalizeLoadedModContentPatch
        {
            private static void Postfix()
            {
                OnContentLoaded();
            }
        }
    }
}
