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
    /// and the last thing to go is what is straight ahead. The curve is exponential-out, so most of
    /// the change happens in the first third and the rest settles: the lights going out rather than a
    /// wipe. It is quick (about a second by default), and then it stays black until the next spawn is
    /// taken up and the view opens again on the same curve.
    ///
    /// The black is held until the player is actually back in the world. Opening it on a timer is
    /// what made the death screen seem to "suddenly open up" while the player was still waiting to
    /// respawn: a death takes Ravenfield at least six seconds to resolve, and the view was returning
    /// to a corpse after a second and a bit.
    ///
    /// One death, one fade: the phase machine records that it has already faded a death, because a
    /// still-dead player must not restart the blackout every time the opening finishes.
    ///
    /// The overlay is drawn by the player's own camera, not by IMGUI, and that is the point. OnGUI
    /// draws over every canvas the game has, which for a dead player is the one canvas that matters:
    /// the spawn countdown and the loadout screen the player has to read and click while waiting to
    /// respawn. A quad drawn in the camera's pass is under all of them, so the world goes dark and the
    /// respawn UI stays on top of it, exactly like the game's own screen effects.
    ///
    /// It is deliberately not gated on <c>IngameUI.IsVisible()</c>: <c>IngameUI.ShowUI</c> answers
    /// false while the player is dead, which is precisely when this has to draw. Being dead is also
    /// the one time the game's own canvas being off costs nothing, so there is no HUD to disagree
    /// with.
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

        internal static bool BlocksDeathViews
        {
            get
            {
                var player = LocalPlayer.actor;
                return player != null && player.dead && On && !DeathIsOver(player);
            }
        }

        // The feel settings live on the mutator's settings button; these are their ids and defaults.
        internal const string BlackoutSecondsId = "blackoutSeconds";
        internal const string StayBlackId = "stayBlack";
        internal const string SilenceId = "silenceAfterDeath";

        internal const float DefaultBlackoutSeconds = 1f;
        internal const float DefaultSilence = 3f;

        /// <summary>
        /// How long the player still hears the world and the radio after being killed, before the
        /// whole mix fades out over <see cref="DeafenSeconds"/>. 0 deafens as soon as the game's own
        /// death mix has been got past, which is a seventh of a second.
        /// </summary>
        internal static float SilenceSeconds
        {
            get { return Mutators.Range(Mutators.Feature.NerveSystem, SilenceId, DefaultSilence); }
        }

        /// <summary>
        /// How long the deafen takes: the same time the view takes to close, so the sound and the
        /// picture go out together. Four seconds of the world falling away, next to a one-second
        /// black, read as two separate events - the player was already blind and still hearing
        /// everything for another three seconds.
        /// </summary>
        private static float DeafenSeconds
        {
            get { return Mathf.Max(0.1f, BlackoutSeconds); }
        }

        // The shortest wait before the deafen starts. The game's own Die opens the mix back up over
        // four seconds the instant the player is killed, so a deafen that started in that same frame
        // would be undone by it. A seventh of a second is later than that call and shorter than a
        // blink.
        private const float DeafenFloor = 0.15f;

        // How long the world takes to come back on the next spawn. Quicker than the way down, so the
        // world is already there when the player can move.
        private const float RecoverSeconds = 1.5f;

        /// <summary>How long the view takes to close in to black, seconds.</summary>
        internal static float BlackoutSeconds
        {
            get { return Mutators.Range(Mutators.Feature.NerveSystem, BlackoutSecondsId, DefaultBlackoutSeconds); }
        }

        /// <summary>
        /// Hold the black until the next spawn, or lift it after a moment to show the scene again.
        /// </summary>
        internal static bool StayBlack
        {
            get { return Mutators.Bool(Mutators.Feature.NerveSystem, StayBlackId, true); }
        }

        // How long the black sits there before the view opens again, when it is not held until the
        // next spawn. Only read with StayBlack off.
        private const float HoldSeconds = 1.2f;

        // Opening after a respawn is quicker than closing: the world should already be there when the
        // player can move again, not arrive after it.
        private const float RevealSeconds = 0.55f;

        // The hold has no timer, deliberately. A 45 second backstop was the thing that lifted the
        // black on a player who had not spawned yet - the wait can be a minute or more when the map
        // is being read or the player has stepped away, and the screen has no business coming back
        // before they are actually in the world. DeathIsOver is the way out, and it answers the
        // question the hold is really asking - is this death going to resolve at all? - rather than
        // counting seconds.

        // The fade is exponential-out: most of the change happens in the first third and the rest
        // settles, which reads as lights going out rather than as a linear wipe. The constant is the
        // steepness; 3 is quick enough to be a fade and slow enough to see.
        private const float Curve = 3f;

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

        // A death is faded once. The fade opens on a still-dead player (that is the death camera),
        // and without this flag the poll below saw "dead" again the frame it finished and started
        // the whole blackout over - the screen re-closing every few seconds.
        private static bool _deathSeen;
        private static bool _openedAlive;

        // The death's sound: when the player died, when the mix started going down, and when it
        // started coming back. Each is 0 when that is not happening.
        private static float _deathAt;
        private static float _deafenAt;
        private static float _recoverAt;

        // The level's first deployment has been put on in black and in silence.
        private static bool _woke;

        // The local player's actor has been through Actor.SpawnAt this level: the deployment has
        // happened, not merely a body existing that the game is about to put in the world.
        private static bool _spawned;

        private static Texture2D _texture;
        private static Color32[] _pixels;
        private static float _textureAt = -1f;

        private static Mesh _mesh;
        private static Material _material;
        private static readonly Vector3[] _vertices = new Vector3[4];

        /// <summary>Back to clear, for a new level or a feature switched off mid-fade.</summary>
        internal static void Reset()
        {
            RestoreMix();
            _phase = Phase.Idle;
            _phaseStart = 0f;
            _deathSeen = false;
            _openedAlive = false;
            _woke = false;
            _spawned = false;
        }

        /// <summary>
        /// Called from the <c>Actor.SpawnAt</c> postfix when the local player's actor is put into the
        /// world - the one moment the first deployment actually happens.
        ///
        /// Watching for "the player is alive" instead fires too early: the game can have the player's
        /// actor while it is still on its way in, and a black-and-deafen put on for that actor opens
        /// again within the second, long before the player has deployed. On a slow spawn that is the
        /// whole effect, gone before it was due. This is the spawn itself, so the black is on the
        /// instant the player appears.
        /// </summary>
        internal static void OnPlayerSpawned(Actor actor)
        {
            // The local player is the only actor in the game driven by an FpsActorController, so
            // this needs nothing else: no reliance on LocalPlayer being wired up yet, and no
            // mistaking a bot for the player.
            if (actor == null || !(actor.controller is FpsActorController))
            {
                return;
            }

            _spawned = true;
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

            TickAudio(dead, now);

            // The level's first deployment: the player comes out of the black and out of the
            // silence rather than into them. Nothing has been seen or heard yet, so there is nothing
            // to fade from - both are simply on at the instant the world appears, and the reveal
            // below opens them together. It waits for the spawn itself, not for "alive": an actor
            // that exists a moment before it is spawned would put the black on a screen the player
            // never sees, and the real deployment would then have none.
            if (alive && !_woke && _spawned)
            {
                Wake(now);
            }

            switch (_phase)
            {
                case Phase.Idle:
                    // One fade per death, not one per frame spent dead.
                    if (dead && !_deathSeen)
                    {
                        Begin(Phase.Closing, now);
                    }

                    break;

                case Phase.Closing:
                    // Killed and back in the world before the fade finished: it opens from wherever
                    // it had got to instead of finishing a blackout the player no longer needs.
                    if (alive || DeathIsOver(player))
                    {
                        Begin(Phase.Opening, now);
                    }
                    else if (now - _phaseStart >= Mathf.Max(0.05f, BlackoutSeconds))
                    {
                        Begin(Phase.Held, now);
                    }

                    break;

                case Phase.Held:
                    // The black stays until the player is back in the world, however long that
                    // takes. Opening it on a timer was the bug: a death takes at least six seconds
                    // to resolve and the view was opening on a still-dead player about a second
                    // after it went dark, so the death screen appeared to "suddenly open up" before
                    // the respawn had happened at all. A backstop long enough not to matter in a
                    // normal death is still short enough to lift the black on a player who is
                    // taking their time over the spawn map.
                    if (alive || DeathIsOver(player))
                    {
                        Begin(Phase.Opening, now);
                    }
                    else if (!StayBlack && now - _phaseStart >= HoldSeconds)
                    {
                        // The player opted to reveal the scene while waiting for deployment.
                        Begin(Phase.Opening, now);
                    }

                    break;

                case Phase.Opening:
                    if (alive)
                    {
                        _openedAlive = true;
                    }
                    else if (_openedAlive)
                    {
                        // Respawned and killed again inside the reveal: a new death, a new fade.
                        _openedAlive = false;
                        Begin(Phase.Closing, now);
                        break;
                    }

                    if (now - _phaseStart >= RevealSeconds)
                    {
                        _openedAlive = false;
                        _phase = Phase.Idle;
                        _phaseStart = 0f;
                    }

                    break;
            }

            _deathSeen = dead;
        }

        private static void Begin(Phase phase, float now)
        {
            _phase = phase;
            _phaseStart = now;
        }

        /// <summary>
        /// Whether the death the black is held for will never resolve: the match is over, or the game
        /// has put the player in the spectator view. Those are the cases where holding the black is
        /// no longer a wait, it is a black screen over the scoreboard.
        /// </summary>
        private static bool DeathIsOver(Actor player)
        {
            if (player == null || GameManager.instance == null)
            {
                return true;
            }

            return !GameManager.instance.ingame || GameManager.gameOver || PlayerView.Spectating();
        }

        // ------------------------------------------------------------------ the sound of dying

        /// <summary>
        /// Dying is not silent straight away. The squad is still out there and the net is still live:
        /// for a few seconds after the hit the player hears the world and the radio exactly as they
        /// did a moment before, and then it all goes away together - muffled and quiet, over the same
        /// time the view takes to go black - and stays gone until the next spawn.
        ///
        /// Two pieces are needed for that, because there are two mixes. The game's own deafened
        /// snapshot takes the world down, and it is the right sound: low-passed and quiet, which is
        /// what going out sounds like, rather than a volume slider being pulled to zero. The mod's
        /// radio is not on a mixer group - an <c>AudioSource</c> with no group bypasses the mixer
        /// entirely - so the snapshot cannot reach it; its gain is faded by hand over the same time.
        /// </summary>
        private static void TickAudio(bool dead, float now)
        {
            if (!dead)
            {
                _deathAt = 0f;

                // The mix is only ever brought back by being alive, and it comes back over
                // RecoverSeconds rather than snapping. That also covers the first deployment, which
                // puts the deafen on instantly and is let out of it here.
                if (_deafenAt > 0f && _recoverAt <= 0f)
                {
                    _recoverAt = now;
                    Fade(false, RecoverSeconds);
                }

                if (_recoverAt > 0f)
                {
                    float t = (now - _recoverAt) / RecoverSeconds;
                    Lltb.RadioGain = Out(t);

                    if (t >= 1f)
                    {
                        _deafenAt = 0f;
                        _recoverAt = 0f;
                    }
                }

                return;
            }

            if (_deathAt <= 0f)
            {
                _deathAt = now;

                // Killed during the wake-up, or during the recovery from a previous death: the
                // death's own silence starts here, and the mix goes down again from wherever the
                // last fade had got to.
                _deafenAt = 0f;
                _recoverAt = 0f;
            }

            // Read live rather than once at the death, so changing the setting applies to a death
            // that is already under way.
            float wait = Mathf.Max(DeafenFloor, SilenceSeconds);
            if (_deafenAt <= 0f && now - _deathAt >= wait)
            {
                StartDeafen(now);
            }

            if (_deafenAt > 0f)
            {
                Lltb.RadioGain = 1f - Out((now - _deafenAt) / DeafenSeconds);
            }
        }

        /// <summary>
        /// The first deployment of the level, put on all at once: black and deaf from the instant the
        /// world appears, with nothing to fade from. The reveal opens both.
        ///
        /// It waits for the audio manager, because the player can be spawned a frame or two before
        /// the level's audio is up, and a deafen that silently failed to apply would leave the player
        /// hearing the first spawn at full volume with the screen black.
        /// </summary>
        private static void Wake(float now)
        {
            if (GameManager.instance == null || AudioManager.instance == null)
            {
                return;
            }

            _woke = true;
            _deathAt = 0f;
            _deafenAt = now;
            _recoverAt = 0f;
            Lltb.RadioGain = 0f;

            Fade(true, 0f);
            Begin(Phase.Opening, now);

            MissionGunnerPlugin.Log.LogInfo(
                "nerve system: the first deployment - black and deaf from the spawn, opening over " +
                RevealSeconds + "s.");
        }

        private static void StartDeafen(float now)
        {
            if (_deafenAt > 0f)
            {
                return;
            }

            _deafenAt = now;
            _recoverAt = 0f;
            Fade(true, DeafenSeconds);
        }

        /// <summary>Puts the whole mix down into the deafened snapshot, or back to what it should be.</summary>
        private static void Fade(bool down, float seconds)
        {
            if (GameManager.instance == null || GameManager.gameOver || AudioManager.instance == null)
            {
                return;
            }

            try
            {
                if (down)
                {
                    AudioManager.TransitionToSnapshot(AudioManager.AudioSnapshot.Deaf, seconds);
                }
                else
                {
                    // Back to whatever the player should be hearing - the open mix, or the enclosed
                    // one in a vehicle.
                    AudioManager.TransitionToDefaultPlayerMix(seconds);
                }
            }
            catch (System.Exception e)
            {
                MissionGunnerPlugin.Log.LogWarning("nerve system: could not fade the mix: " + e.Message);
            }
        }

        /// <summary>
        /// Whether the mix is down for a death. Ear pro must not lift that: from the moment the player
        /// is killed the mix belongs to NerveSystem, until they are back in the world.
        /// </summary>
        internal static bool Deafened
        {
            get { return _deafenAt > 0f; }
        }

        private static void RestoreMix()
        {
            bool was = _deafenAt > 0f;

            _deathAt = 0f;
            _deafenAt = 0f;
            _recoverAt = 0f;
            Lltb.RadioGain = 1f;

            if (was)
            {
                Fade(false, RecoverSeconds);
            }
        }

        /// <summary>How black the screen is now, 0 clear to 1 fully black.</summary>
        private static float Coverage()
        {
            switch (_phase)
            {
                case Phase.Closing:
                    return Out((Time.time - _phaseStart) / Mathf.Max(0.05f, BlackoutSeconds));

                case Phase.Held:
                    return 1f;

                case Phase.Opening:
                    // The mirror of the close: the black lifts fast and then settles, so the world
                    // is already there before the player can move rather than easing in behind them.
                    return 1f - Out((Time.time - _phaseStart) / RevealSeconds);

                default:
                    return 0f;
            }
        }

        /// <summary>
        /// Exponential ease-out over 0..1: most of the change in the first third, then a settle.
        /// Normalised so it reaches exactly 1 at x = 1 instead of leaving a step at the end.
        /// </summary>
        private static float Out(float x)
        {
            x = Mathf.Clamp01(x);
            return (1f - Mathf.Exp(-Curve * x)) / (1f - Mathf.Exp(-Curve));
        }

        /// <summary>
        /// Draws the fade. Called from <see cref="HudRunner"/>'s LateUpdate, after the camera has
        /// moved for the frame: the quad is built in front of the camera, so it has to be the camera
        /// this frame, not last frame's.
        /// </summary>
        internal static void LateUpdate()
        {
            if (!On || _phase == Phase.Idle)
            {
                return;
            }

            // The pause menu and the spectator view are the two screens this must not darken. The
            // respawn UI is not one of them: it is a canvas, and a canvas draws over the camera.
            if (GameManager.instance == null || PlayerView.Spectating() || GameManager.IsPaused())
            {
                return;
            }

            float p = Coverage();
            if (p <= 0.002f)
            {
                return;
            }

            var camera = PlayerView.Current();
            if (camera == null)
            {
                return;
            }

            var material = FadeMaterial();
            var mesh = FadeMesh();
            if (material == null || mesh == null)
            {
                return;
            }

            // The fade curve above is already eased, so the texture gets the coverage as it is.
            material.mainTexture = Vignette(p);

            // A quad just past the near plane, sized to the frustum. Everything the camera draws is
            // behind it, and every canvas the game draws is in front of it - which is the whole
            // reason it is not an IMGUI texture.
            float distance = Mathf.Max(camera.nearClipPlane * 1.05f, 0.02f);
            float halfHeight = distance * Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad);
            float halfWidth = halfHeight * camera.aspect;

            var transform = camera.transform;
            Vector3 centre = transform.position + transform.forward * distance;
            Vector3 right = transform.right * (halfWidth * 1.05f);
            Vector3 up = transform.up * (halfHeight * 1.05f);

            _vertices[0] = centre - right - up;
            _vertices[1] = centre - right + up;
            _vertices[2] = centre + right + up;
            _vertices[3] = centre + right - up;

            mesh.SetVertices(_vertices);
            mesh.bounds = new Bounds(centre, new Vector3(Mathf.Abs(halfWidth), Mathf.Abs(halfHeight), 0.05f) * 2f);

            Graphics.DrawMesh(mesh, Matrix4x4.identity, material, 0, camera, 0, null, false, false);
        }

        /// <summary>The quad, built once: it is in world space and re-positioned in front of the camera each frame.</summary>
        private static Mesh FadeMesh()
        {
            if (_mesh != null)
            {
                return _mesh;
            }

            try
            {
                _mesh = new Mesh { hideFlags = HideFlags.DontUnloadUnusedAsset };
                _mesh.MarkDynamic();
                _mesh.vertices = new Vector3[4];
                _mesh.uv = new[]
                {
                    new Vector2(0f, 0f),
                    new Vector2(0f, 1f),
                    new Vector2(1f, 1f),
                    new Vector2(1f, 0f)
                };
                _mesh.colors = new[] { Color.white, Color.white, Color.white, Color.white };
                _mesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
            }
            catch (System.Exception e)
            {
                MissionGunnerPlugin.Log.LogWarning("nerve system: could not build the fade quad: " + e.Message);
                _mesh = null;
            }

            return _mesh;
        }

        /// <summary>
        /// A transparent material for the fade, drawn last and over everything the camera has drawn.
        ///
        /// It has to be both. In the normal transparent queue the quad is sorted with everything else
        /// that is see-through, and a map's grass with its own alpha-blended shader in a later queue
        /// is drawn on top of it - grass on a black screen. And with an ordinary depth test, a blade
        /// of grass between the camera and the quad - a dead man's camera is lying in it - is in
        /// front of the black. So the queue is the very last one, and the depth test is off.
        ///
        /// <c>UI/Default</c> is first because its depth test is a material setting
        /// (<c>unity_GUIZTestMode</c>) and it is always in a build. The legacy particle shaders are the
        /// fallback: they multiply their output by two, so their tint is halved to keep the alpha that
        /// is asked for; the texture is black, so premultiplying for the sprite fallback changes
        /// nothing.
        /// </summary>
        private static Material FadeMaterial()
        {
            if (_material != null)
            {
                return _material;
            }

            string[] names =
            {
                "UI/Default", "Particles/Alpha Blended", "Legacy Shaders/Particles/Alpha Blended",
                "Sprites/Default"
            };

            for (int i = 0; i < names.Length; i++)
            {
                var shader = Shader.Find(names[i]);
                if (shader == null)
                {
                    continue;
                }

                _material = new Material(shader) { hideFlags = HideFlags.DontUnloadUnusedAsset };
                if (_material.HasProperty("_TintColor"))
                {
                    _material.SetColor("_TintColor", new Color(0.5f, 0.5f, 0.5f, 0.5f));
                }

                if (_material.HasProperty("_Color"))
                {
                    _material.SetColor("_Color", Color.white);
                }

                _material.mainTexture = Texture2D.whiteTexture;

                // Last thing the camera draws, and not hidden behind anything it drew.
                _material.renderQueue = 5000;
                _material.SetFloat("unity_GUIZTestMode", (float)UnityEngine.Rendering.CompareFunction.Always);
                if (_material.HasProperty("_ZTest"))
                {
                    _material.SetFloat("_ZTest", (float)UnityEngine.Rendering.CompareFunction.Always);
                }

                MissionGunnerPlugin.Log.LogInfo(
                    "nerve system: the death fade is drawn under the game's UI, through the \"" + names[i] + "\" shader.");
                return _material;
            }

            MissionGunnerPlugin.Log.LogWarning("nerve system: no transparent shader to fade with.");
            return null;
        }

        /// <summary>
        /// The closing ring and the flat black of the last part of the fade, in one texture: the
        /// screen always ends truly black rather than at a very dark edge, and the centre is the last
        /// thing to go.
        ///
        /// Both are baked into one alpha because they are the same black, and two quads would be
        /// drawn in an order this code cannot control: they share a position, so the transparent
        /// queue is free to sort them either way round.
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
            float flat = Mathf.Clamp01((coverage - 0.55f) / 0.45f);

            for (int y = 0; y < TextureSize; y++)
            {
                for (int x = 0; x < TextureSize; x++)
                {
                    float u = (x + 0.5f) / TextureSize * 2f - 1f;
                    float v = (y + 0.5f) / TextureSize * 2f - 1f;
                    float r = Mathf.Sqrt(u * u + v * v);

                    float ring = Mathf.Clamp01((r - inner) / (outer - inner));
                    ring = ring * ring * (3f - 2f * ring);

                    // Two black layers over the same pixel: union of their coverage.
                    float alpha = 1f - (1f - flat) * (1f - ring);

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
