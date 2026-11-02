using BepInEx.Configuration;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Feature 14: the nerve system. Everything about what the player feels rather than what the
    /// game tells them. It starts with dying.
    ///
    /// Ravenfield kills you the way a scoreboard does: the view stays where it was, the HUD canvas
    /// switches itself off, and a moment later you are somewhere else. There is no weight to it. Here
    /// the world closes in instead - the edges of the screen darken first, the clear centre shrinks,
    /// and the last thing to go is what is straight ahead. It is quick (about a second by default),
    /// so it reads as the lights going out rather than as a loading screen, and it sits black for a
    /// moment before opening again - or holds until the next spawn is taken up, if that is the death
    /// the player wants.
    ///
    /// The overlay is IMGUI, like the rest of the mod's, so it needs no camera, prefab or shader, and
    /// it keeps running through the frames a death actually consists of. It is deliberately not
    /// gated on <c>IngameUI.IsVisible()</c>: <c>IngameUI.ShowUI</c> answers false while the player is
    /// dead, which is precisely when this has to draw. Being dead is also the one time the game's own
    /// canvas being off costs nothing, so there is no HUD to disagree with.
    ///
    /// Death is found by watching <see cref="LocalPlayer"/>.actor.dead rather than by patching
    /// <c>Actor.Die</c>: the field is set inside <c>Die</c> before anything else happens, the dead
    /// actor is never cleared from <see cref="LocalPlayer"/> (only the next spawn replaces it), and a
    /// poll cannot miss a death the way a hook on one overload can. At worst the fade starts on the
    /// next frame, which at sixty frames a second is not a frame the player can see.
    /// </summary>
    internal static class NerveSystem
    {
        internal static ConfigEntry<bool> Enabled;

        /// <summary>Enabled, and the "AHEADS: Nerve System" mutator is ticked for this match.</summary>
        internal static bool On
        {
            get { return Enabled.Value && Mutators.Active(Mutators.Feature.NerveSystem); }
        }

        // The feel settings live on the mutator's settings button; these are their ids and defaults.
        internal const string BlackoutSecondsId = "blackoutSeconds";
        internal const string StayBlackId = "stayBlack";

        internal const float DefaultBlackoutSeconds = 1f;

        /// <summary>How long the view takes to close in to black, seconds.</summary>
        internal static float BlackoutSeconds
        {
            get { return Mutators.Range(Mutators.Feature.NerveSystem, BlackoutSecondsId, DefaultBlackoutSeconds); }
        }

        /// <summary>Hold the black while dead, or open up again after a moment.</summary>
        internal static bool StayBlack
        {
            get { return Mutators.Bool(Mutators.Feature.NerveSystem, StayBlackId, false); }
        }

        // How long the black sits there before the view opens again, when it is not held until the
        // next spawn. Ravenfield does not respawn the player for six seconds at the very least, so
        // this is a moment of blackout, not the wait itself.
        private const float HoldSeconds = 1.2f;

        // Opening after a respawn is quicker than closing: the world should already be there when the
        // player can move again, not arrive after it.
        private const float RevealSeconds = 0.55f;

        // A death that never resolves - the match ended while the player was down, a respawn point
        // was lost - must not leave the screen black for the rest of the session.
        private const float MaxHoldSeconds = 12f;

        // The vignette is rebuilt each frame of a fade from this grid and stretched to the window, so
        // the ring's radius can move without a shader. 72 is enough for a smooth edge once bilinear
        // filtering stretches it over a screen.
        private const int TextureSize = 72;
        private const float RebuildStep = 0.004f;

        private enum Phase
        {
            Idle,
            Closing,
            Held,
            Opening
        }

        private static Phase _phase;
        private static float _phaseStart;

        private static Texture2D _texture;
        private static Color32[] _pixels;
        private static float _textureAt = -1f;

        /// <summary>Back to clear, for a new level or a feature switched off mid-fade.</summary>
        internal static void Reset()
        {
            _phase = Phase.Idle;
            _phaseStart = 0f;
        }

        /// <summary>Watches the player's death and runs the fade. Called from <see cref="HudRunner"/>'s Update.</summary>
        internal static void Tick()
        {
            if (!On)
            {
                Reset();
                return;
            }

            var player = LocalPlayer.actor;
            bool dead = player != null && player.dead;
            bool alive = player != null && !player.dead;
            float now = Time.time;

            switch (_phase)
            {
                case Phase.Idle:
                    if (dead)
                    {
                        Begin(Phase.Closing, now);
                    }

                    break;

                case Phase.Closing:
                    // Killed and back in the world before the fade finished: it opens from wherever
                    // it had got to instead of finishing a blackout the player no longer needs.
                    if (alive)
                    {
                        Begin(Phase.Opening, now);
                    }
                    else if (now - _phaseStart >= Mathf.Max(0.05f, BlackoutSeconds))
                    {
                        Begin(Phase.Held, now);
                    }

                    break;

                case Phase.Held:
                    if (alive || now - _phaseStart >= (StayBlack ? MaxHoldSeconds : HoldSeconds))
                    {
                        Begin(Phase.Opening, now);
                    }

                    break;

                case Phase.Opening:
                    if (dead)
                    {
                        Begin(Phase.Closing, now);
                    }
                    else if (now - _phaseStart >= RevealSeconds)
                    {
                        Reset();
                    }

                    break;
            }
        }

        private static void Begin(Phase phase, float now)
        {
            _phase = phase;
            _phaseStart = now;
        }

        /// <summary>How black the screen is now, 0 clear to 1 fully black.</summary>
        private static float Coverage()
        {
            float now = Time.time;

            switch (_phase)
            {
                case Phase.Closing:
                    return Mathf.Clamp01((now - _phaseStart) / Mathf.Max(0.05f, BlackoutSeconds));

                case Phase.Held:
                    return 1f;

                case Phase.Opening:
                    return 1f - Mathf.Clamp01((now - _phaseStart) / RevealSeconds);

                default:
                    return 0f;
            }
        }

        /// <summary>Draws the blackout. Called from <see cref="HudRunner"/>'s OnGUI, last, over everything.</summary>
        internal static void Draw()
        {
            if (!On || _phase == Phase.Idle)
            {
                return;
            }

            // Not IngameUI.IsVisible(): that canvas is off while the player is dead, and this is
            // drawn exactly then. The pause menu is the one screen it must not cover.
            if (GameManager.instance == null || PlayerView.Spectating() || GameManager.IsPaused())
            {
                return;
            }

            float p = Coverage();
            if (p <= 0.002f)
            {
                return;
            }

            var screen = new Rect(0f, 0f, Screen.width, Screen.height);
            var previous = GUI.color;

            // Fast to start and then steady: the light going out, not a dissolve.
            float eased = 1f - Mathf.Pow(1f - p, 2f);

            // The last part of the fade is a flat black over the centre the ring has not reached yet,
            // so the screen always ends truly black rather than at a very dark edge.
            float flat = Mathf.Clamp01((eased - 0.55f) / 0.45f);
            if (flat > 0.002f)
            {
                GUI.color = new Color(0f, 0f, 0f, flat);
                GUI.DrawTexture(screen, Texture2D.whiteTexture);
            }

            if (eased < 0.999f)
            {
                GUI.color = new Color(1f, 1f, 1f, 1f);
                GUI.DrawTexture(screen, Vignette(eased));
            }

            GUI.color = previous;
        }

        /// <summary>
        /// The closing ring: transparent in the middle, black at the edges, with the clear centre
        /// shrinking from past the corners (nothing dark at all) to nothing (all black).
        /// </summary>
        private static Texture2D Vignette(float coverage)
        {
            if (_texture != null && Mathf.Abs(coverage - _textureAt) < RebuildStep)
            {
                return _texture;
            }

            if (_texture == null)
            {
                _pixels = new Color32[TextureSize * TextureSize];
                _texture = new Texture2D(TextureSize, TextureSize, TextureFormat.RGBA32, false);
                _texture.wrapMode = TextureWrapMode.Clamp;
                _texture.filterMode = FilterMode.Bilinear;
                _texture.hideFlags = HideFlags.DontUnloadUnusedAsset;
            }

            float inner = Mathf.Lerp(1.45f, 0.05f, coverage);
            float outer = inner + 0.9f;

            for (int y = 0; y < TextureSize; y++)
            {
                for (int x = 0; x < TextureSize; x++)
                {
                    float u = (x + 0.5f) / TextureSize * 2f - 1f;
                    float v = (y + 0.5f) / TextureSize * 2f - 1f;
                    float r = Mathf.Sqrt(u * u + v * v);

                    float alpha = Mathf.Clamp01((r - inner) / (outer - inner));
                    alpha = alpha * alpha * (3f - 2f * alpha);

                    _pixels[y * TextureSize + x] = new Color32(0, 0, 0, (byte)Mathf.RoundToInt(alpha * 255f));
                }
            }

            _texture.SetPixels32(_pixels);
            _texture.Apply(false);
            _textureAt = coverage;
            return _texture;
        }
    }
}
