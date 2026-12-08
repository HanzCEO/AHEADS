using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace MissionGunner
{
    internal static partial class Suppression
    {
        internal const string FlybyVolumeId = "flybyVolume";
        internal const float DefaultFlybyVolume = 0.9f;

        private const string FlybyResourcePrefix = "MissionGunner.Suppression.";
        private const int MaxFlybySources = 3;
        private const float FlybyGap = 0.065f;

        private static readonly List<AudioSource> FlybySources = new List<AudioSource>(MaxFlybySources);
        private static readonly System.Random FlybyRandom = new System.Random();
        private static AudioClip[] _flybyClips;
        private static int _lastFlybyClip = -1;
        private static float _nextFlybyAt;

        private static float FlybyVolume
        {
            get { return Mutators.Range(Mutators.Feature.Suppression, FlybyVolumeId, DefaultFlybyVolume); }
        }

        private static bool PlayFlyby(Vector3 position, float strength)
        {
            float volume = FlybyVolume;
            if (volume <= 0f) { return false; }
            LoadFlybyClips();
            if (_flybyClips.Length == 0) { return false; }

            // A handled round stays on this mix even if the current burst filled the sound pool.
            float now = Time.time;
            if (now < _nextFlybyAt) { return true; }
            var source = GetFlybySource();
            if (source == null) { return true; }

            int count = _flybyClips.Length;
            int choice = FlybyRandom.Next(count > 1 && _lastFlybyClip >= 0 ? count - 1 : count);
            if (count > 1 && _lastFlybyClip >= 0 && choice >= _lastFlybyClip) { choice++; }
            _lastFlybyClip = choice;
            _nextFlybyAt = now + FlybyGap;
            source.transform.position = position;
            source.clip = _flybyClips[choice];
            source.volume = volume * strength;
            source.Play();
            return true;
        }

        private static AudioSource GetFlybySource()
        {
            for (int i = FlybySources.Count - 1; i >= 0; i--)
            {
                var source = FlybySources[i];
                if (source == null) { FlybySources.RemoveAt(i); }
                else if (!source.isPlaying) { return source; }
            }

            if (FlybySources.Count == MaxFlybySources) { return null; }
            var next = new GameObject("MissionGunner bullet flyby").AddComponent<AudioSource>();
            next.playOnAwake = false;
            next.spatialBlend = 1f;
            next.dopplerLevel = 0f;
            next.rolloffMode = AudioRolloffMode.Custom;
            // Proximity already sets the gain. The 3D source gives that sound a direction.
            next.SetCustomCurve(AudioSourceCurveType.CustomRolloff, AnimationCurve.Linear(0f, 1f, 1f, 1f));
            if (GameManager.instance != null)
            {
                next.outputAudioMixerGroup = GameManager.instance.worldMixerGroup;
            }
            FlybySources.Add(next);
            return next;
        }

        private static void ClearFlybys()
        {
            foreach (var source in FlybySources)
            {
                if (source == null) { continue; }
                source.Stop();
                UnityEngine.Object.Destroy(source.gameObject);
            }
            FlybySources.Clear();
            _nextFlybyAt = 0f;
        }

        private static void LoadFlybyClips()
        {
            if (_flybyClips != null) { return; }
            var clips = new List<AudioClip>();
            var assembly = typeof(Suppression).Assembly;
            foreach (string name in assembly.GetManifestResourceNames())
            {
                if (!name.StartsWith(FlybyResourcePrefix, StringComparison.Ordinal) ||
                    !name.EndsWith(".wav", StringComparison.Ordinal)) { continue; }
                try
                {
                    using (var stream = assembly.GetManifestResourceStream(name))
                    {
                        var clip = ReadFlybyClip(name, stream);
                        if (clip != null) { clips.Add(clip); }
                    }
                }
                catch (Exception e)
                {
                    MissionGunnerPlugin.Log.LogWarning("suppression: could not load " + name + ": " + e.Message);
                }
            }
            _flybyClips = clips.ToArray();
        }

        // Embedded assets use an ordinary 44-byte WAV header and a single channel of signed PCM.
        private static AudioClip ReadFlybyClip(string name, Stream stream)
        {
            if (stream == null || stream.Length < 44) { return null; }
            using (var reader = new BinaryReader(stream))
            {
                if (new string(reader.ReadChars(4)) != "RIFF") { return null; }
                reader.ReadInt32(); // RIFF size
                if (new string(reader.ReadChars(8)) != "WAVEfmt " || reader.ReadInt32() != 16 ||
                    reader.ReadInt16() != 1 || reader.ReadInt16() != 1) { return null; }
                int rate = reader.ReadInt32();
                reader.ReadInt32(); // byte rate
                if (rate < 8000 || rate > 96000 || reader.ReadInt16() != 2 || reader.ReadInt16() != 16 ||
                    new string(reader.ReadChars(4)) != "data") { return null; }

                int bytes = reader.ReadInt32();
                if (bytes <= 0 || bytes > rate * 2 || bytes % 2 != 0 ||
                    bytes > stream.Length - stream.Position) { return null; }
                var samples = new float[bytes / 2];
                for (int i = 0; i < samples.Length; i++)
                {
                    samples[i] = reader.ReadInt16() / 32768f;
                }

                var clip = AudioClip.Create(name, samples.Length, 1, rate, false);
                if (clip.SetData(samples, 0)) { return clip; }
                UnityEngine.Object.Destroy(clip);
                return null;
            }
        }
    }
}
