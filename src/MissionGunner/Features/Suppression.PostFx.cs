using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering.PostProcessing;

namespace MissionGunner
{
    /// <summary>
    /// Feature 11, the screen-space half: what suppression does to the whole picture.
    ///
    /// Two things about being shot at cannot be drawn with an overlay quad, because they are not
    /// something on top of the image - they are a change to the image itself:
    ///
    ///   * Chromatic aberration. The colour channels come apart towards the edges of the screen, more
    ///     the further from the centre you look. It is the signature of pressure and of a shock wave,
    ///     and it cannot be faked: a quad can only cover pixels, not move them relative to one
    ///     another.
    ///   * A saturation shift. A blast drains colour during concussion. Repeated near misses
    ///     build a milder drop in saturation while the player stays under fire.
    ///
    /// Both are effects in the game's own rendering stack rather than anything this mod draws. The
    /// game ships the Post Processing Stack v2, its volume renders <c>PostProcessingManager.ingameProfile</c>
    /// - the same profile the level's colour grading is written into - and the stack blends the
    /// profile's settings every frame. So the effect is real post-processing on the GPU, in the same
    /// single uber-shader pass the game already runs, and costs a couple of texture samples rather
    /// than a full-screen copy.
    ///
    /// The profile belongs to the game, so this borrows it rather than owning it: it reads the
    /// level's own saturation when it first takes over, writes only the two parameters it needs, and
    /// puts the original values back the moment suppression returns to nothing or the level changes.
    /// Without that the level's colour grading would be left where the last firefight put it.
    ///
    /// Chromatic aberration is enabled by adding the effect to the profile, which the stack does
    /// support at run time - <c>PostProcessProfile.AddSettings</c> - and which is picked up on the
    /// next frame because the layer re-reads the profile's settings list at the end of every render.
    /// The effect is left in place afterwards with an intensity of zero, where it costs nothing: the
    /// renderer asks <c>IsEnabledAndSupported</c>, which answers false for a zero intensity, so the
    /// shader keyword is never turned on.
    /// </summary>
    internal static partial class Suppression
    {
        // The feel settings live on the mutator's settings button; these are their ids and defaults.
        internal const string AberrationId = "aberration";
        internal const string SaturationId = "saturation";

        internal const float DefaultAberration = 0.85f;
        internal const float DefaultSaturation = 0.85f;

        /// <summary>How far a near miss takes the aberration, 0 to 1 of the effect.</summary>
        internal static float AberrationStrength
        {
            get { return Mutators.Range(Mutators.Feature.Suppression, AberrationId, DefaultAberration); }
        }

        /// <summary>How far incoming fire and blasts drain the colour, 0 to 1 of the effect.</summary>
        internal static float SaturationStrength
        {
            get { return Mutators.Range(Mutators.Feature.Suppression, SaturationId, DefaultSaturation); }
        }

        // Saturation is a shift from the level's grading, in the stack's own units.
        private const float MaxDesaturation = 88f;
        private const float FireDesaturation = 49f;

        // The volume's private profile field. PostProcessVolume.profile returns a *clone* of
        // sharedProfile when the game has not assigned one yet, and creating that clone would change
        // which profile renders just by asking. This is the field profileRef actually reads.
        private static readonly FieldInfo InternalProfile =
            AccessTools.Field(typeof(PostProcessVolume), "m_InternalProfile");

        private static PostProcessProfile _profile;
        private static ChromaticAberration _aberration;
        private static ColorGrading _grading;

        // The game's own values, captured the first time this takes the profile over.
        private static float _aberrationBase;
        private static bool _aberrationBaseOverride;
        private static float _saturationBase;
        private static bool _saturationBaseOverride;

        private static bool _loggedNoGrading;

        /// <summary>
        /// Applies the aged suppression levels once the foreground screen is known.
        /// </summary>
        internal static void UpdatePostFx()
        {
            if (!On || !HudLayers.ShowsGameplayHud(HudLayers.Foreground))
            {
                ReleasePostFx();
                return;
            }

            float aberration = AberrationStrength *
                Mathf.Clamp01(0.66f * _incomingFire.Startle + 0.22f * _incomingFire.Pressure + _concussion);
            float desaturation = SaturationStrength *
                (FireDesaturation * _incomingFire.Pressure + MaxDesaturation * _concussion);
            if (aberration <= 0.001f && desaturation <= 0.05f)
            {
                ReleasePostFx();
                return;
            }

            var manager = PostProcessingManager.instance;
            var volume = manager != null ? manager.globalVolume : null;

            // No stack, no volume, or post-processing switched off in the options: give the game its
            // values back and leave it alone.
            var profile = volume != null && volume.enabled ? ActiveProfile(volume) : null;
            if (profile == null)
            {
                ReleasePostFx();
                return;
            }

            Attach(profile);

            if (_aberration != null && aberration > 0.001f)
            {
                _aberration.intensity.Override(_aberrationBase + (1f - _aberrationBase) * aberration);
            }
            else if (_aberration != null)
            {
                _aberration.intensity.value = _aberrationBase;
                _aberration.intensity.overrideState = _aberrationBaseOverride;
            }

            if (_grading != null && desaturation > 0.05f)
            {
                _grading.saturation.Override(Mathf.Clamp(_saturationBase - desaturation, -100f, 100f));
            }
            else if (_grading != null)
            {
                _grading.saturation.value = _saturationBase;
                _grading.saturation.overrideState = _saturationBaseOverride;
            }
        }

        /// <summary>
        /// Points at the effects on <paramref name="profile"/>, capturing the game's own values the
        /// first time. Does nothing while the same profile is in use, whether or not it turned out to
        /// carry either effect.
        /// </summary>
        private static void Attach(PostProcessProfile profile)
        {
            if (profile == _profile)
            {
                return;
            }

            ReleasePostFx();
            _profile = profile;

            ChromaticAberration aberration;
            if (!profile.TryGetSettings(out aberration) || aberration == null)
            {
                // The game's profile does not carry one. Adding it is what turns the effect on; the
                // stack re-reads the settings list at the end of every render, so it starts working
                // on the next frame.
                try
                {
                    aberration = profile.AddSettings<ChromaticAberration>();
                    aberration.active = true;
                    aberration.enabled.Override(true);
                }
                catch (System.Exception e)
                {
                    MissionGunnerPlugin.Log.LogWarning(
                        "suppression: could not add chromatic aberration to the post-processing profile: " + e.Message);
                    aberration = null;
                }
            }

            if (aberration != null)
            {
                _aberration = aberration;
                _aberrationBase = aberration.intensity.value;
                _aberrationBaseOverride = aberration.intensity.overrideState;
            }

            ColorGrading grading;
            if (profile.TryGetSettings(out grading) && grading != null)
            {
                _grading = grading;
                _saturationBase = grading.saturation.value;
                _saturationBaseOverride = grading.saturation.overrideState;

                // Colour grading is an option; with it off the stack drops the whole effect and the
                // saturation shift has nowhere to go. Worth saying once rather than looking broken.
                if (!grading.active && !_loggedNoGrading)
                {
                    _loggedNoGrading = true;
                    MissionGunnerPlugin.Log.LogWarning(
                        "suppression: colour grading is switched off in the graphics options, so the " +
                        "saturation shift will not show.");
                }
            }

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "suppression: post-processing on " + profile.name +
                    ", base saturation " + _saturationBase.ToString("0.0") +
                    (aberration != null ? ", chromatic aberration ready" : ", no chromatic aberration"));
            }
        }

        /// <summary>
        /// Puts the game's own values back and lets go of the profile: a new level, a feature switched
        /// off, or a return to the menu must not leave the world grey.
        /// </summary>
        private static void ReleasePostFx()
        {
            if (_aberration != null)
            {
                _aberration.intensity.value = _aberrationBase;
                _aberration.intensity.overrideState = _aberrationBaseOverride;
            }

            if (_grading != null)
            {
                _grading.saturation.value = _saturationBase;
                _grading.saturation.overrideState = _saturationBaseOverride;
            }

            _aberration = null;
            _grading = null;
            _profile = null;
        }

        /// <summary>
        /// The profile the volume is actually rendering. The game assigns one directly
        /// (<c>FindAndApplyLevelColorGrading</c> and <c>ApplyMenuProfile</c>), so this normally finds
        /// it; the shared profile is the fallback for the frame before that happens.
        /// </summary>
        private static PostProcessProfile ActiveProfile(PostProcessVolume volume)
        {
            if (InternalProfile != null)
            {
                var assigned = InternalProfile.GetValue(volume) as PostProcessProfile;
                if (assigned != null)
                {
                    return assigned;
                }
            }

            return volume.sharedProfile;
        }
    }
}
