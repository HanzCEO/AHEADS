using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using MapMagic;
using MapMagicDemo;
using Pathfinding;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MissionGunner
{
    /// <summary>
    /// Mission Gunner - feature 1: full-render vegetation.
    ///
    /// Ravenfield decides every vegetation level of detail the same way for all machines:
    ///   * <see cref="Options.Apply"/> shrinks Terrain.detailObjectDistance (grass) and can zero it,
    ///     and only ever raises TerrainQuality basemap distance at the top setting.
    ///   * A MapMagic scene root (<see cref="LodDisable"/>) walks every spawned tree/bush and
    ///     disables its LODGroup once the camera is further away than maxDist.
    ///   * Unity's own terrain tree pipeline switches to billboards past treeBillboardDistance.
    ///
    /// This plugin forces the far/cheap stages off so trees and ground cover keep their full
    /// resolution look at any range.
    /// </summary>
    [BepInPlugin(Guid, "Mission Gunner", Version)]
    public sealed class MissionGunnerPlugin : BaseUnityPlugin
    {
        public const string Guid = "local.missiongunner";
        public const string Version = "0.6.2";

        internal static ManualLogSource Log;

        internal static MissionGunnerPlugin Instance;

        private const float FarDistance = 1e6f;

        internal static ConfigEntry<bool> EnableFullVegetationRender;
        internal static ConfigEntry<float> GrassDistance;
        internal static ConfigEntry<float> VegetationDistance;
        internal static ConfigEntry<float> TreeDistance;
        internal static ConfigEntry<bool> KeepTreeLodGroups;
        internal static ConfigEntry<int> TreeLodGroupDistance;

        private readonly Harmony _harmony = new Harmony(Guid);

        private void Awake()
        {
            Log = Logger;
            Instance = this;

            EnableFullVegetationRender = Config.Bind(
                "Vegetation", "Full vegetation render", true,
                "Master switch. Keeps trees and ground cover at full resolution at any range " +
                "instead of switching to billboards / LOD levels / culled grass.");

            GrassDistance = Config.Bind(
                "Vegetation", "Grass distance", 3000f,
                new ConfigDescription(
                    "How far grass and other terrain details stay drawn, in metres. " +
                    "Ravenfield's own 'Vegetation draw distance' option is ignored while this plugin is active.",
                    new AcceptableValueRange<float>(100f, 20000f)));

            VegetationDistance = Config.Bind(
                "Vegetation", "Vegetation distance", 20000f,
                new ConfigDescription(
                    "How far spawned vegetation objects (bushes, rocks, foliage) stay rendered, in metres.",
                    new AcceptableValueRange<float>(100f, 20000f)));

            TreeDistance = Config.Bind(
                "Vegetation", "Tree distance", 20000f,
                new ConfigDescription(
                    "How far trees stay drawn, in metres. Raised well past the map size so the Unity " +
                    "billboard swap never reaches the camera.",
                    new AcceptableValueRange<float>(100f, 20000f)));

            KeepTreeLodGroups = Config.Bind(
                "Vegetation", "Keep tree LOD groups", false,
                "Keeps distance-based LOD switching. Leave this OFF for no LODs: every vegetation " +
                "object is forced to its highest detail LOD permanently. Turning it on is a " +
                "performance trade - trees still pop to low detail with distance.");

            TreeLodGroupDistance = Config.Bind(
                "Vegetation", "Tree LOD group distance", 6000,
                new ConfigDescription(
                    "Only used when 'Keep tree LOD groups' is on: LODGroups are kept enabled within this range.",
                    new AcceptableValueRange<int>(100, 20000)));

            Tree.LodBias = Config.Bind(
                "Trees", "LOD bias multiplier", 100f,
                new ConfigDescription(
                    "Scales Unity's terrain-tree LOD transition distance. 1 is vanilla; higher keeps " +
                    "trees on their high-detail mesh much further away. This is the setting that " +
                    "actually removes tree LOD popping.",
                    new AcceptableValueRange<float>(1f, 1000f)));

            Tree.MaxFullLodCount = Config.Bind(
                "Trees", "Max full LOD count", 200000,
                new ConfigDescription(
                    "Hard cap on how many trees per terrain may use full detail. Vanilla ships 150, " +
                    "so everything past that collapses to the cheapest mesh regardless of distance.",
                    new AcceptableValueRange<int>(150, 2000000)));

            Tree.Diagnostic = Config.Bind(
                "Trees", "Log diagnostics", true,
                "Writes the resulting terrain tree settings and tree counts to the BepInEx log.");

            Concealment.Enabled = Config.Bind(
                "Concealment", "Enabled", true,
                "Master switch for foliage concealment. When on, foliage blocks bot sight of the " +
                "player, and bots cannot acquire the player through it.");

            Concealment.RequiresCoverage = Config.Bind(
                "Concealment", "Require full cover", true,
                "On: foliage only conceals when the line between the bot's eyes and the player's " +
                "body actually passes through a canopy. Off: standing inside any canopy is enough, " +
                "even if the bot has an angle past the leaves.");

            Concealment.VehicleMode = Config.Bind(
                "Concealment", "Vehicle concealment", Concealment.VehicleCover.EnclosedSeats,
                "Off: vehicles never hide you. EnclosedSeats: a tank or APC hull hides you, but an " +
                "open jeep or helicopter seat does not, because you are plainly visible in it. " +
                "AnySeat: any seat hides you, open vehicles included.");

            Concealment.MemorySeconds = Config.Bind(
                "Concealment", "Sight memory (seconds)", 10f,
                new ConfigDescription(
                    "How long a bot keeps hunting the player after losing sight of them, instead of " +
                    "instantly forgetting. This is what makes entering a bush while already spotted " +
                    "still get you shot at. 0 turns it into instant-forget.",
                    new AcceptableValueRange<float>(0f, 120f)));

            Concealment.Diagnostic = Config.Bind(
                "Concealment", "Log diagnostics", false,
                "Writes concealment setup and per-detection results to the BepInEx log.");

            BotNav.Enabled = Config.Bind(
                "Bot navigation", "Enabled", true,
                "Master switch for the navigation stabiliser. Stops bots re-issuing paths every " +
                "frame, chasing a moving last-seen position, and zig-zagging in close combat.");

            BotNav.PathCooldown = Config.Bind(
                "Bot navigation", "Path request cooldown", 0.35f,
                new ConfigDescription(
                    "Minimum seconds between new A* path requests from the same bot. Stops the " +
                    "per-frame repath loops that make bots twitch on the spot. 0 disables the limit.",
                    new AcceptableValueRange<float>(0f, 2f)));

            BotNav.RepathDeadzone = Config.Bind(
                "Bot navigation", "Repath deadzone", 3f,
                new ConfigDescription(
                    "A destination this close to the previous one counts as the same order. Requests " +
                    "inside this radius are held off for the cooldown instead of starting a new path.",
                    new AcceptableValueRange<float>(0.5f, 20f)));

            BotNav.FailedPathBackoff = Config.Bind(
                "Bot navigation", "Failed path backoff", 1f,
                new ConfigDescription(
                    "After A* fails to find a path, the bot waits this long before asking again. " +
                    "Without it, an unreachable patrol or order destination causes a path request " +
                    "every single frame.",
                    new AcceptableValueRange<float>(0f, 10f)));

            BotNav.ChaseLeadLimit = Config.Bind(
                "Bot navigation", "Chase lead limit", 4f,
                new ConfigDescription(
                    "Maximum metres a bot may extrapolate the last-seen position forward when " +
                    "chasing a target it cannot currently see. Vanilla projects the target's last " +
                    "velocity several seconds ahead, so the destination keeps sliding and the bot " +
                    "repaths constantly. 0 sends it to the exact last-seen spot.",
                    new AcceptableValueRange<float>(0f, 30f)));

            BotNav.StrafeCooldown = Config.Bind(
                "Bot navigation", "Strafe cooldown", 1f,
                new ConfigDescription(
                    "Seconds a bot waits after finishing a combat strafe before it may start another. " +
                    "Vanilla starts a new random-direction strafe immediately, which produces the " +
                    "close-range back-and-forth shuffle.",
                    new AcceptableValueRange<float>(0f, 6f)));

            BotNav.TurnRate = Config.Bind(
                "Bot navigation", "Movement turn rate", 720f,
                new ConfigDescription(
                    "Maximum degrees per second an infantry bot's movement direction may turn. " +
                    "Vanilla points straight at the current waypoint and snaps direction at every " +
                    "corner. Lower is smoother but cuts corners more; 0 disables smoothing.",
                    new AcceptableValueRange<float>(0f, 3600f)));

            BotNav.Diagnostic = Config.Bind(
                "Bot navigation", "Log diagnostics", false,
                "Writes detected path storms, repeated direction reversals and stuck bots to the " +
                "BepInEx log. Useful for finding a specific map or order that still misbehaves.");

            RouteVariety.Enabled = Config.Bind(
                "Bot route variety", "Enabled", true,
                "Master switch for route variation. A* returns only the corner points of a path, " +
                "so on open ground every bot - and every respawn - walks the exact same straight " +
                "line. This bends each bot's route slightly so no two look identical.");

            RouteVariety.BowDistance = Config.Bind(
                "Bot route variety", "Bow distance", 3.5f,
                new ConfigDescription(
                    "Maximum metres a route may deviate sideways from the straight A* line. Each " +
                    "bot gets its own stable amount for its lifetime. 0 disables the curve.",
                    new AcceptableValueRange<float>(0f, 15f)));

            RouteVariety.SideBias = Config.Bind(
                "Bot route variety", "Side bias", 2f,
                new ConfigDescription(
                    "How strongly each bot prefers one side of the straight line. This is what " +
                    "stops a squad walking in a single identical column. 0 makes every bot weave " +
                    "around the centre instead.",
                    new AcceptableValueRange<float>(0f, 10f)));

            RouteVariety.WaypointSpacing = Config.Bind(
                "Bot route variety", "Waypoint spacing", 7f,
                new ConfigDescription(
                    "Metres between inserted waypoints on a long straight segment. Smaller values " +
                    "give a smoother curve at a slightly higher movement cost.",
                    new AcceptableValueRange<float>(2f, 20f)));

            RouteVariety.Diagnostic = Config.Bind(
                "Bot route variety", "Log diagnostics", false,
                "Logs how many routes were reshaped, how far they were bent, and how many points " +
                "had to be rejected for leaving the navmesh.");

            RagdollStance.Enabled = Config.Bind(
                "Ragdoll stance", "Enabled", true,
                "Master switch. An actor knocked over while crouched or prone goes back into that " +
                "stance when it gets up, instead of standing. Applies to the player and to bots.");

            RagdollStance.HoldSeconds = Config.Bind(
                "Ragdoll stance", "Bot stance hold (seconds)", 2.5f,
                new ConfigDescription(
                    "How long a bot keeps the restored stance before its own AI stance logic takes " +
                    "over again. Without this the bot stands up on the very next frame, because the " +
                    "AI re-decides its stance every frame. The player is not affected - their " +
                    "crouch/prone toggle is simply restored.",
                    new AcceptableValueRange<float>(0f, 10f)));

            RagdollStance.Diagnostic = Config.Bind(
                "Ragdoll stance", "Log diagnostics", false,
                "Logs every stance restored after a ragdoll.");

            Compass.Enabled = Config.Bind(
                "Compass", "Enabled", true,
                "Shows a bearing strip at the top centre of the screen. It reads the facing of the " +
                "actor it is tracking, which defaults to the local player.");

            Compass.StripWidth = Config.Bind(
                "Compass", "Strip width", 520f,
                new ConfigDescription(
                    "Width of the compass strip in pixels at 1080p. The HUD scales with resolution.",
                    new AcceptableValueRange<float>(240f, 1200f)));

            Lltb.Enabled = Config.Bind(
                "Long Live The Brotherhood", "Enabled", true,
                "Master switch. Holds the player's spawn until a full fire team is ready, forms the " +
                "squad, assigns roles from the player's weapon selection, and enables squad callouts.");

            Lltb.SquadSize = Config.Bind(
                "Long Live The Brotherhood", "Squad size", 4,
                new ConfigDescription(
                    "How many actors the player's fire team contains, including the player. The default " +
                    "is a four-man team: the player plus three bots.",
                    new AcceptableValueRange<int>(2, 8)));

            Lltb.MaxWait = Config.Bind(
                "Long Live The Brotherhood", "Give up waiting for squad after (seconds)", 0f,
                new ConfigDescription(
                    "0 holds the player's spawn until the fire team is full, however long that takes. " +
                    "Any other value is how long the spawn may be held before the player deploys alone; " +
                    "the squadmates still being held then respawn with the AI squads instead.",
                    new AcceptableValueRange<float>(0f, 600f)));

            Lltb.CalloutCooldown = Config.Bind(
                "Long Live The Brotherhood", "Callout cooldown (seconds)", 20f,
                new ConfigDescription(
                    "Minimum seconds before the same enemy group can be called out again. A group that " +
                    "is still visible to the squad is never called twice, so six enemies in one squad " +
                    "produce one callout rather than six.",
                    new AcceptableValueRange<float>(0f, 120f)));

            Lltb.ChatDuration = Config.Bind(
                "Long Live The Brotherhood", "Chat line lifetime (seconds)", 12f,
                new ConfigDescription(
                    "How long a squad callout stays in the chat box.",
                    new AcceptableValueRange<float>(2f, 60f)));

            Lltb.RallySeconds = Config.Bind(
                "Long Live The Brotherhood", "Rally seconds", 5f,
                new ConfigDescription(
                    "How long a freshly spawned fire team holds a loose circle around its leader " +
                    "before it starts moving. 0 disables the rally.",
                    new AcceptableValueRange<float>(0f, 20f)));

            Lltb.Diagnostic = Config.Bind(
                "Long Live The Brotherhood", "Log diagnostics", false,
                "Logs spawn holds, squad composition, role assignment and every callout.");

            Logger.LogInfo("Mission Gunner loaded.");

            // PatchAll(Type) only scans that type's nested types, and it silently found none of this
            // assembly's patch classes. The assembly-wide overload locates them by their
            // [HarmonyPatch] attributes instead. Do not go back to the overload taking a Type.
            _harmony.PatchAll();

            int patchedCount = 0;
            foreach (var method in _harmony.GetPatchedMethods())
            {
                patchedCount++;
                Logger.LogInfo("patched " + method.DeclaringType.Name + "." + method.Name);
            }

            if (patchedCount == 0)
            {
                Logger.LogError("no patches applied - the mod will not do anything");
            }

            SceneManager.sceneLoaded += OnSceneLoaded;

            HudRunner.Create();
        }

        private void OnDestroy()
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
            HudRunner.Destroy();
            _harmony.UnpatchSelf();

            if (Instance == this)
            {
                Instance = null;
            }
        }

        private static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            // Bot sight memory must not survive into a new level.
            Concealment.ResetSight();

            // The compass follows whichever actor it is pointed at; that actor is gone now.
            Compass.Reset();

            // Squad membership, roles, callout history and chat lines all belong to the old level.
            Lltb.Reset();

            // Per-bot path throttle and smoothing state is keyed by actor index, which is reused.
            BotNav.Reset();
            RouteVariety.Reset();
            RagdollStance.Reset();

            // Terrain/MapMagic sets its own values while the level builds, so re-apply once it settles.
            TerrainApplier.RequestReapply();
        }

        /// <summary>Runs after the game finishes its own vegetation setup.</summary>
        internal static void ApplyToLoadedScene()
        {
            if (!EnableFullVegetationRender.Value)
            {
                return;
            }

            TerrainApplier.ApplyAll(false);

            var scene = SceneManager.GetActiveScene();
            if (!scene.IsValid())
            {
                return;
            }

            var rootObjects = scene.GetRootGameObjects();
            for (int i = 0; i < rootObjects.Length; i++)
            {
                var lodDisable = rootObjects[i].GetComponentInChildren<LodDisable>(true);
                if (lodDisable != null)
                {
                    ConfigureLodDisable(lodDisable);
                }
            }

            // Trees may only appear after the terrain does, and they are handled per prefab.
            var terrains = UnityEngine.Object.FindObjectsOfType<Terrain>();
            for (int i = 0; i < terrains.Length; i++)
            {
                TerrainApplier.FixTreePrefabs(terrains[i]);
            }

            TerrainApplier.ResetDiagnostics();
            TerrainApplier.ApplyAll(true);

            SweepLodGroups();
        }

        /// <summary>
        /// Rate-limited sweep for the per-frame patches. MapMagic streams vegetation in over several
        /// seconds, so a sweep every couple of seconds is plenty and avoids rebuilding the whole
        /// scene every frame.
        /// </summary>
        private static void SweepLodGroupsThrottled()
        {
            if (Time.time < _nextSweep)
            {
                return;
            }

            _nextSweep = Time.time + 2f;
            SweepLodGroups();
        }

        private static float _nextSweep;

        /// <summary>
        /// Independent of any MapMagic layout: walks the whole scene and forces every LODGroup
        /// outside the Terrain component hierarchy to its highest detail.
        /// </summary>
        private static void SweepLodGroups()
        {
            if (KeepTreeLodGroups.Value)
            {
                return;
            }

            var groups = UnityEngine.Object.FindObjectsOfType<LODGroup>();
            int affected = 0;

            for (int i = 0; i < groups.Length; i++)
            {
                var group = groups[i];
                if (group == null)
                {
                    continue;
                }

                group.ForceLOD(0);
                group.enabled = true;
                affected++;
            }

            MissionGunnerPlugin.Log.LogInfo("swept " + affected + " LODGroups to full detail");

            Concealment.RebuildCovers();
        }

        private static void ConfigureLodDisable(LodDisable lodDisable)
        {
            // LodDisable disables LODGroups past maxDist, and a disabled group draws every LOD level
            // at once. The sweep needs the groups left enabled, so push this far out of reach.
            if (KeepTreeLodGroups.Value)
            {
                lodDisable.maxDist = Mathf.Max(VegetationDistance.Value, TreeLodGroupDistance.Value);
            }
            else
            {
                lodDisable.maxDist = FarDistance;
            }
        }


    /// <summary>
    /// Feature 6: a compass bearing strip at the top centre of the screen.
    ///
    /// The strip is deliberately actor-driven rather than camera-driven. <see cref="Track"/> can
    /// point it at any <see cref="Actor"/>, and the needle follows that actor's body facing. That
    /// keeps the readout useful for other features: the squad callouts in feature 7 speak in the
    /// same world bearings, and the strip can follow a squad leader when the player is not the one
    /// doing the looking.
    ///
    /// Unity's world axes are the compass axes here: +Z is north (0 degrees), +X is east
    /// (90 degrees), so <see cref="BearingOf"/> is the signed angle from north in the horizontal
    /// plane. No scene setup, prefab or camera reference is needed; the strip is drawn with IMGUI
    /// so it also works on maps that replace the whole UI.
    /// </summary>
    internal static class Compass
    {
        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<float> StripWidth;

        private static Actor _target;

        private static GUIStyle _degreeStyle;
        private static GUIStyle _cardinalStyle;
        private static float _styleScale = -1f;

        private static readonly string[] Cardinals =
        {
            "N", "NE", "E", "SE", "S", "SW", "W", "NW"
        };

        /// <summary>Points the strip at an actor. Pass null to fall back to the local player.</summary>
        internal static void Track(Actor actor)
        {
            _target = actor;
        }

        /// <summary>The actor whose facing the strip currently follows.</summary>
        internal static Actor TrackedActor()
        {
            if (_target != null && !_target.dead)
            {
                return _target;
            }

            var player = LocalPlayer.actor;
            if (player != null && !player.dead)
            {
                return player;
            }

            return null;
        }

        internal static void Reset()
        {
            _target = null;
        }

        /// <summary>Compass heading of an actor's facing, 0-360 degrees.</summary>
        internal static float Heading(Actor actor)
        {
            if (actor == null)
            {
                return 0f;
            }

            // The actor's transform yaw is only written when the body turns to walk, so a player
            // standing still and looking around never rotates it - the strip looked frozen. The
            // controller's facing is updated every frame and is the direction the actor is
            // actually looking or aiming in, which is what a compass should read.
            var controller = actor.controller;
            if (controller != null)
            {
                var facing = controller.FacingDirection();
                facing.y = 0f;

                if (facing.sqrMagnitude > 0.0001f)
                {
                    return Mathf.Repeat(Mathf.Atan2(facing.x, facing.z) * Mathf.Rad2Deg, 360f);
                }
            }

            return Mathf.Repeat(actor.transform.eulerAngles.y, 360f);
        }

        /// <summary>Bearing from one world position to another, 0-360 degrees.</summary>
        internal static float BearingOf(Vector3 from, Vector3 to)
        {
            var delta = to - from;
            delta.y = 0f;

            if (delta.sqrMagnitude < 0.0001f)
            {
                return 0f;
            }

            // Atan2(x, z) makes +Z (Unity forward) north and +X east, matching the strip labels.
            return Mathf.Repeat(Mathf.Atan2(delta.x, delta.z) * Mathf.Rad2Deg, 360f);
        }

        /// <summary>Eight-point cardinal name for a bearing.</summary>
        internal static string Cardinal(float bearing)
        {
            int index = Mathf.RoundToInt(Mathf.Repeat(bearing, 360f) / 45f) % Cardinals.Length;
            return Cardinals[index];
        }

        /// <summary>Draws the strip. Called from <see cref="HudRunner"/>'s OnGUI.</summary>
        internal static void Draw()
        {
            if (!Enabled.Value)
            {
                return;
            }

            var actor = TrackedActor();
            if (actor == null)
            {
                return;
            }

            // GameManager.instance is null in the main menu, and gameModeParameters is null until a
            // level starts; IsSpectating dereferences it, so guard both.
            if (GameManager.instance == null || GameManager.GameParameters() == null ||
                GameManager.IsSpectating())
            {
                return;
            }

            float scale = Mathf.Clamp(Screen.height / 1080f, 0.75f, 2f);
            EnsureStyles(scale);

            float width = StripWidth.Value * scale;
            float height = 62f * scale;
            float x = (Screen.width - width) * 0.5f;
            float y = 10f * scale;

            var strip = new Rect(x, y, width, height);

            // No backing plate: the strip is drawn straight over the world so it does not box in
            // the view. The labels carry a dark shadow instead so they stay legible on bright sky.
            DrawCentreMarker(strip, scale);
            DrawTicks(strip, actor, scale);

            LabelWithShadow(new Rect(x, y + 38f * scale, width, 20f * scale),
                            (Mathf.RoundToInt(Heading(actor)) % 360) + "\u00B0",
                            _degreeStyle);
        }

        private static void DrawTicks(Rect strip, Actor actor, float scale)
        {
            float heading = Heading(actor);

            // Only the visible 120 degrees are walked, so the loop cost is fixed regardless of
            // how the strip is configured.
            int start = Mathf.FloorToInt(heading - 60f);
            int end = Mathf.CeilToInt(heading + 60f);

            var previous = GUI.color;

            for (int degrees = start; degrees <= end; degrees++)
            {
                float relative = Mathf.DeltaAngle(heading, degrees);
                if (relative < -60f || relative > 60f)
                {
                    continue;
                }

                float t = (relative + 60f) / 120f;
                float px = strip.x + t * strip.width;

                bool cardinal = Mathf.Approximately(Mathf.Repeat(degrees, 90f), 0f);
                bool major = Mathf.Approximately(Mathf.Repeat(degrees, 15f), 0f);
                bool medium = Mathf.Approximately(Mathf.Repeat(degrees, 5f), 0f);
                bool label = Mathf.Approximately(Mathf.Repeat(degrees, 45f), 0f);

                float tickHeight = (cardinal ? 20f : (major ? 15f : (medium ? 10f : 6f))) * scale;
                float tickWidth = (cardinal ? 3f : (major ? 2.25f : (medium ? 1.5f : 1.1f))) * scale;

                GUI.color = new Color(1f, 1f, 1f,
                                      cardinal ? 0.95f : (major ? 0.82f : (medium ? 0.6f : 0.34f)));
                GUI.DrawTexture(new Rect(px - tickWidth * 0.5f, strip.y, tickWidth, tickHeight),
                                Texture2D.whiteTexture);

                if (label)
                {
                    LabelWithShadow(new Rect(px - 24f * scale, strip.y + 21f * scale, 48f * scale,
                                             14f * scale),
                                    Cardinal(degrees), _cardinalStyle);
                }
            }

            GUI.color = previous;
        }

        private static void DrawCentreMarker(Rect strip, float scale)
        {
            var previous = GUI.color;
            GUI.color = new Color(1f, 0.32f, 0.22f, 0.95f);
            GUI.DrawTexture(new Rect(strip.center.x - 1.5f * scale, strip.y, 3f * scale, 22f * scale),
                            Texture2D.whiteTexture);
            GUI.color = previous;
        }

        /// <summary>
        /// Draws a label with a one-pixel black shadow. Without a backing plate this is what keeps
        /// the white numbers readable against a bright sky.
        /// </summary>
        private static void LabelWithShadow(Rect rect, string text, GUIStyle style)
        {
            var previous = GUI.color;

            GUI.color = new Color(0f, 0f, 0f, 0.7f);
            GUI.Label(new Rect(rect.x + 1f, rect.y + 1f, rect.width, rect.height), text, style);

            GUI.color = previous;
            GUI.Label(rect, text, style);
        }

        private static void EnsureStyles(float scale)
        {
            if (Mathf.Abs(scale - _styleScale) < 0.01f && _degreeStyle != null)
            {
                return;
            }

            _styleScale = scale;

            _degreeStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleCenter,
                fontStyle = FontStyle.Bold,
                fontSize = Mathf.RoundToInt(19f * scale)
            };
            _degreeStyle.normal.textColor = Color.white;

            _cardinalStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleCenter,
                fontStyle = FontStyle.Bold,
                fontSize = Mathf.RoundToInt(12f * scale)
            };
            _cardinalStyle.normal.textColor = new Color(1f, 0.92f, 0.65f, 1f);
        }
    }


    /// <summary>
    /// Feature 7: Long Live The Brotherhood.
    ///
    /// The player no longer drops into the map alone. Their spawn is held until enough friendly bots
    /// exist to fill a four-man fire team, the player is spawned with that team, and every member is
    /// given one of four roles. The player's accepted loadout chooses their role, so picking a rifle,
    /// a grenade launcher, a support weapon or the squad leader kit is how you choose what you play.
    ///
    /// The squad is a normal <see cref="Squad"/>, not a parallel system: the bots are moved into the
    /// player's squad with <c>AiActorController.ChangeToSquad</c>, so the game's own order, formation,
    /// cover and vehicle logic applies. Only the first four members are allowed in - a
    /// <see cref="Squad.AddMember"/> prefix refuses a fifth.
    ///
    /// The second half is the squad radio. AI members report contacts in the chat box using the
    /// compass bearing from feature 6, the distance, and what they can see. A report is keyed by the
    /// enemy squad (or vehicle), not by the reporting actor, so six enemies in one squad produce one
    /// callout. A group that is still visible to the squad is never reported twice; after the squad
    /// loses contact and the cooldown expires it may be reported again. The player does not generate
    /// callouts - only the AI squadmates do.
    /// </summary>
    internal static class Lltb
    {
        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<int> SquadSize;
        internal static ConfigEntry<float> MaxWait;
        internal static ConfigEntry<float> CalloutCooldown;
        internal static ConfigEntry<float> ChatDuration;
        internal static ConfigEntry<float> RallySeconds;
        internal static ConfigEntry<bool> Diagnostic;

        internal enum SquadRole
        {
            TeamLeader,
            Grenadier,
            AutomaticRifleman,
            Rifleman
        }

        private sealed class ChatLine
        {
            internal string Text;
            internal float Time;
            internal Color Color;
        }

        private const int MaxChatLines = 10;
        private const int VisibleChatLines = 7;

        // Layout is shared by the radio and the squad bar so the two always line up.
        private const float ChatWidth = 720f;
        private const float ChatBottomMargin = 120f;
        private const float ChatLineHeight = 20f;
        private const float ChatHeaderHeight = 20f;
        private const float ChatPadding = 8f;
        private const float SquadBarHeight = 24f;
        private const float SquadBarGap = 4f;

        private static readonly Color CalloutColor = new Color(1f, 0.86f, 0.48f, 1f);
        private static readonly Color SystemColor = new Color(0.62f, 1f, 0.72f, 1f);
        private static readonly Color OrderColor = new Color(0.6f, 0.82f, 1f, 1f);

        private static readonly Dictionary<int, SquadRole> Roles = new Dictionary<int, SquadRole>();
        private static readonly Dictionary<string, float> LastCallout = new Dictionary<string, float>();
        private static readonly List<ChatLine> Lines = new List<ChatLine>();

        /// <summary>
        /// Actor indices of the bots that make up the player's fire team. It survives the player's
        /// death: a member drops out of the <see cref="Squad"/> when it dies, but its index stays
        /// here so the same bot rejoins when it respawns.
        /// </summary>
        private static readonly List<int> Roster = new List<int>();

        private static SquadRole _playerRole = SquadRole.Rifleman;
        private static bool _active;
        private static bool _announced;
        private static bool _deployPending;
        private static bool _deployTimedOut;
        private static bool _playerWasDead;
        private static float _deployStarted;
        private static int _deployHave;
        private static int _deployNeed;
        private static Coroutine _deployRoutine;
        private static Coroutine _rallyRoutine;
        private static readonly List<AiActorController> RallyHeld = new List<AiActorController>();
        private static string _formationKey;
        private static string _lastOrderKey;

        // One spawn transform per life, shared by the player and the whole fire team.
        private const float SquadSpawnRadius = 40f;

        private static Vector3 _squadSpawnPosition;
        private static SpawnPoint _squadSpawnPoint;
        private static int _squadSpawnCount;
        private static int _squadSpawnGeneration;
        private static int _spawnGeneration;
        private static bool _placeOnSpawn;

        private static float _nextTick;
        private static float _nextFormAttempt;

        private static GUIStyle _deployStyle;
        private static GUIStyle _statusStyle;
        private static GUIStyle _chatStyle;
        private static GUIStyle _chatHeaderStyle;
        private static float _styleScale = -1f;

        internal static void Reset()
        {
            if (_deployRoutine != null && MissionGunnerPlugin.Instance != null)
            {
                MissionGunnerPlugin.Instance.StopCoroutine(_deployRoutine);
            }

            ReleaseRally();

            _deployRoutine = null;
            _deployPending = false;
            _deployTimedOut = false;
            _deployHave = 0;
            _deployNeed = 0;
            _announced = false;
            _active = false;
            _playerWasDead = false;
            _playerRole = SquadRole.Rifleman;
            _formationKey = null;
            _lastOrderKey = null;
            _nextTick = 0f;

            // A new level starts a new deployment generation.
            _spawnGeneration = 0;
            _squadSpawnGeneration = 0;
            _squadSpawnPoint = null;
            _squadSpawnPosition = Vector3.zero;
            _squadSpawnCount = 0;
            _placeOnSpawn = false;
            _nextFormAttempt = 0f;

            Roles.Clear();
            LastCallout.Clear();
            Lines.Clear();
            Roster.Clear();
        }

        /// <summary>
        /// Called from the <c>SpawnActorListDeferred</c> prefix. Removes the player from the vanilla
        /// spawn list and starts the held-deploy coroutine, so the bots in the same list still spawn
        /// normally while the player waits for them. The bots that will make up the fire team are
        /// reserved from this wave, so they are the ones spawning with the player rather than
        /// whoever happens to be alive on the other side of the map.
        /// </summary>
        internal static void HoldPlayerSpawn(GameModeBase mode, List<Actor> actorsToSpawn, int team)
        {
            if (!Enabled.Value || mode == null || actorsToSpawn == null)
            {
                return;
            }

            var player = LocalPlayer.actor;
            if (player == null || player.team != team || !player.dead || player.isScheduledToSpawn)
            {
                return;
            }

            if (!actorsToSpawn.Contains(player))
            {
                return;
            }

            actorsToSpawn.Remove(player);

            // The first wave the player is part of starts a fresh fire team; later waves only top
            // it up. Bots from the previous life are still alive somewhere else on the map and must
            // not be re-used, so the roster is only cleared when a new deployment begins.
            if (!_deployPending)
            {
                Roster.Clear();
                ReserveWaveSquad(player, actorsToSpawn, team);
                BeginDeploy(player);
            }
            else
            {
                ReserveWaveSquad(player, actorsToSpawn, team);
            }

            HoldUntilSquadFull(actorsToSpawn);
        }

        /// <summary>
        /// The fire team spawns as one wave or not at all. Until enough bots have been reserved to
        /// fill it, the reserved ones are taken out of the wave too, so they stay dead and ready
        /// and turn up again in the next wave's list. Once the roster is full they are moved to the
        /// front of the list, so the active-soldier cap trims other bots rather than squadmates.
        /// </summary>
        private static void HoldUntilSquadFull(List<Actor> actorsToSpawn)
        {
            bool full = Roster.Count >= _deployNeed;
            var squadmates = new List<Actor>();

            for (int i = actorsToSpawn.Count - 1; i >= 0; i--)
            {
                var actor = actorsToSpawn[i];
                if (actor != null && Roster.Contains(actor.actorIndex))
                {
                    squadmates.Insert(0, actor);
                    actorsToSpawn.RemoveAt(i);
                }
            }

            if (full)
            {
                actorsToSpawn.InsertRange(0, squadmates);
            }

            if (Diagnostic.Value && squadmates.Count > 0)
            {
                MissionGunnerPlugin.Log.LogInfo(full
                    ? "lltb: squad full; spawning " + squadmates.Count + " squadmates with this wave"
                    : "lltb: holding " + squadmates.Count + " squadmates until the squad is full (" +
                      Roster.Count + "/" + _deployNeed + ")");
            }
        }

        /// <summary>
        /// How many bots the fire team waits for: the configured size, unless the team does not
        /// have that many bots that may join the player's squad at all.
        /// </summary>
        private static int SquadTarget(Actor player)
        {
            int need = Mathf.Clamp(SquadSize.Value, 2, 8) - 1;
            int eligible = 0;

            var manager = ActorManager.instance;
            if (manager == null)
            {
                return need;
            }

            foreach (var actor in manager.actors)
            {
                if (actor == null || actor == player || !actor.aiControlled || actor.team != player.team)
                {
                    continue;
                }

                var ai = actor.controller as AiActorController;
                if (ai != null && ai.modifier.canJoinPlayerSquad && ++eligible >= need)
                {
                    break;
                }
            }

            return Mathf.Min(need, eligible);
        }

        /// <summary>
        /// Claims bots out of the wave that is about to spawn and puts them on the fire-team roster.
        /// These are the bots the player deploys with: fresh spawns from the same wave, not whoever
        /// happens to be alive somewhere else on the map.
        /// </summary>
        private static void ReserveWaveSquad(Actor player, List<Actor> actorsToSpawn, int team)
        {
            int need = Mathf.Clamp(SquadSize.Value, 2, 8) - 1;

            for (int i = 0; i < actorsToSpawn.Count && Roster.Count < need; i++)
            {
                var actor = actorsToSpawn[i];
                if (actor == null || actor == player || !actor.aiControlled || actor.team != team)
                {
                    continue;
                }

                var ai = actor.controller as AiActorController;
                if (ai == null || !ai.modifier.canJoinPlayerSquad)
                {
                    continue;
                }

                if (Roster.Contains(actor.actorIndex))
                {
                    continue;
                }

                Roster.Add(actor.actorIndex);

                if (Diagnostic.Value)
                {
                    MissionGunnerPlugin.Log.LogInfo(
                        "lltb: reserved " + actor.name + " from the spawn wave");
                }
            }
        }

        private static void BeginDeploy(Actor player)
        {
            if (_deployPending || MissionGunnerPlugin.Instance == null)
            {
                return;
            }

            _deployPending = true;
            _deployTimedOut = false;
            _deployStarted = Time.time;
            _deployHave = 0;

            // Wait for a full fire team. Squadmates are held out of the waves until enough have
            // been reserved, so this can take several waves; the timeout is the only way out.
            _deployNeed = SquadTarget(player);
            _deployRoutine = MissionGunnerPlugin.Instance.StartCoroutine(DeployRoutine(player));

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "lltb: holding the player's spawn until " + _deployNeed + " squadmates are ready");
            }
        }

        private static IEnumerator DeployRoutine(Actor player)
        {
            while (true)
            {
                if (!Enabled.Value)
                {
                    _deployTimedOut = true;
                    break;
                }

                if (player == null || !player.dead || player.isScheduledToSpawn ||
                    GameModeBase.activeGameMode == null || ActorManager.instance == null)
                {
                    _deployPending = false;
                    _deployRoutine = null;
                    yield break;
                }

                var spawn = ResolveSpawn(player);
                if (spawn != null)
                {
                    // While the roster is still filling, the held squadmates are dead, so show how
                    // many have been gathered rather than how many are on their feet.
                    _deployHave = Roster.Count < _deployNeed ? Roster.Count : CountReservedReady(player);
                    if (Roster.Count >= _deployNeed && _deployHave >= _deployNeed)
                    {
                        break;
                    }

                    // A squadmate trimmed out of the wave by the active-soldier cap is still dead
                    // and ready, so it comes back in the next wave; keep waiting for it.
                }
                else
                {
                    // No spawn point means the loadout or deploy screen is still open. Do not let
                    // that time count against the squad wait.
                    _deployStarted = Time.time;
                }

                // A wiped team is no reason to deploy early: every dead bot is in the next wave,
                // so that wave fills the roster. Only an explicit give-up time ends the wait.
                if (MaxWait.Value > 0f && Time.time - _deployStarted >= MaxWait.Value)
                {
                    _deployTimedOut = true;
                    if (Diagnostic.Value)
                    {
                        MissionGunnerPlugin.Log.LogInfo(
                            "lltb: squad wait expired with " + _deployHave + "/" + _deployNeed +
                            " squadmates; deploying anyway");
                    }
                    break;
                }

                yield return new WaitForSeconds(0.5f);
            }

            var finalSpawn = ResolveSpawn(player);
            if (finalSpawn != null && player != null && player.dead && !player.isScheduledToSpawn)
            {
                // Land on the same transform the squad was spawned at, not a new random one from
                // the same capture point.
                _placeOnSpawn = true;
                player.SpawnAt(SquadSpawnPosition(finalSpawn, false), Quaternion.identity, null);
            }

            _deployPending = false;
            _deployRoutine = null;
        }

        private static SpawnPoint ResolveSpawn(Actor player)
        {
            // Match vanilla exactly: the player's own SelectedSpawnPoint returns null until the
            // loadout has been accepted and a friendly spawn point has been picked. Falling back to
            // a random spawn here would deploy the player behind the loadout screen.
            if (player != null && player.controller != null)
            {
                return player.controller.SelectedSpawnPoint();
            }

            return null;
        }

        /// <summary>
        /// How many of the reserved bots are on their feet. The wave spawns them at the AI
        /// commander's capture point, not at the player's, so this counts readiness rather than
        /// distance - the squad is moved onto the player's spawn transform when the player lands.
        /// </summary>
        private static int CountReservedReady(Actor player)
        {
            int count = 0;

            for (int i = 0; i < Roster.Count; i++)
            {
                var actor = FindActor(Roster[i]);
                if (actor == null || actor.dead || actor.team != player.team || !actor.aiControlled)
                {
                    continue;
                }

                if (actor.IsSeated() || actor.isScheduledToSpawn || actor.isInvisibleFollower)
                {
                    continue;
                }

                var ai = actor.controller as AiActorController;
                if (ai != null && ai.modifier.canJoinPlayerSquad)
                {
                    count++;
                }
            }

            return count;
        }

        /// <summary>Whether a position is close enough to count as "at this spawn location".</summary>
        private static bool IsNearSpawn(Vector3 position, Vector3 spawnPosition)
        {
            var delta = position - spawnPosition;
            delta.y = 0f;
            return delta.sqrMagnitude <= SquadSpawnRadius * SquadSpawnRadius;
        }

        /// <summary>
        /// Called from the <c>Actor.SpawnAt</c> postfix. Builds the fire team as soon as the player
        /// actually appears, so it also works in game modes that do not use the deferred wave path.
        /// </summary>
        internal static void OnActorSpawned(Actor actor)
        {
            if (!Enabled.Value || actor == null)
            {
                return;
            }

            if (actor.aiControlled)
            {
                // Actor indices are reused by respawns; a stale role would make FormSquad skip
                // equipping the new bot because it thinks the role is already correct. Keep the
                // role if the game respawned the bot back into the player's own squad.
                var ai = actor.controller as AiActorController;
                var fps = LocalPlayer.controller;
                bool stillInPlayerSquad = fps != null && fps.playerSquad != null && ai != null &&
                                          fps.playerSquad.aiMembers.Contains(ai);

                if (!stillInPlayerSquad)
                {
                    Roles.Remove(actor.actorIndex);
                }

                // Rejoining the squad is left to the Tick refill: SpawnAt runs before the wave
                // finishes assembling its own AI squads, so a bot moved here would immediately be
                // pulled into the vanilla squad the wave is about to create.
                return;
            }

            var manager = ActorManager.instance;
            bool isPlayer = actor == LocalPlayer.actor ||
                            (manager != null && manager.player != null && actor == manager.player);

            if (!isPlayer)
            {
                return;
            }

            _announced = false;
            _playerRole = DetectRole(actor);
            Compass.Track(actor);

            bool allowPartial = _deployTimedOut;
            _deployTimedOut = false;

            // Only a real deployment moves the team onto the player's spawn transform. A bot
            // take-over also calls SpawnAt, but from wherever that bot happened to stand.
            bool place = _placeOnSpawn;
            _placeOnSpawn = false;

            // The reserved wave bots are fresh spawns, so they are the team. Fall back to nearby
            // bots only for game modes that never hand the player a spawn wave.
            bool rosterOnly = Roster.Count > 0;

            if (!FormSquad(actor, _playerRole, allowPartial, true, place, rosterOnly))
            {
                _nextFormAttempt = Time.time + 1f;
            }
        }

        /// <summary>
        /// Called from the <c>Actor.SpawnAt</c> prefix. The fire team deploys from one spawn
        /// transform rather than from the capture point as a whole: a point owns several child
        /// spawn transforms and <see cref="SpawnPoint.GetSpawnPosition"/> picks one at random, so
        /// calling it per actor scattered the squad over the entire capture zone.
        /// </summary>
        internal static void RedirectSquadSpawn(Actor actor, ref Vector3 position)
        {
            if (!Enabled.Value || actor == null)
            {
                return;
            }

            if (!actor.aiControlled)
            {
                RememberPlayerSpawn(actor, ref position);
                return;
            }

            // Only the wave the player deploys with comes to the player's spot. Once the squad is
            // out, a bot respawning later goes with the AI squads like any other bot.
            if (!_deployPending || !Roster.Contains(actor.actorIndex))
            {
                return;
            }

            var spawn = ResolveSpawn(LocalPlayer.actor);
            if (spawn == null || spawn.owner != actor.team)
            {
                return;
            }

            Vector3 chosen = SquadSpawnPosition(spawn, true);

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "lltb: respawning " + actor.name + " with the squad at " + spawn.name);
            }

            position = chosen;
        }

        /// <summary>
        /// The player anchors the deployment: when no spawn transform has been picked for this
        /// deployment yet, the spot the player lands on becomes the squad's spot. When the bots got
        /// there first their pick stands - it is the same capture point, and they walk over as squad
        /// members once the player is in.
        /// </summary>
        private static void RememberPlayerSpawn(Actor player, ref Vector3 position)
        {
            // Only a deployment through the held spawn defines the squad's spot. A bot take-over
            // also calls SpawnAt, from wherever that bot stood, and must not move the squad there.
            if (!_placeOnSpawn)
            {
                return;
            }

            var manager = ActorManager.instance;
            bool isPlayer = player == LocalPlayer.actor ||
                            (manager != null && manager.player != null && player == manager.player);

            if (!isPlayer)
            {
                return;
            }

            var spawn = ResolveSpawn(player);
            if (spawn == null)
            {
                return;
            }

            if (SquadSpawnReusable(spawn))
            {
                return;
            }

            _squadSpawnPoint = spawn;
            _squadSpawnPosition = position;
            _squadSpawnCount = 0;
            _squadSpawnGeneration = _spawnGeneration;
        }

        /// <summary>
        /// Whether the committed spawn transform still applies. It holds for the whole life: a
        /// squadmate that respawns a minute later still belongs at the capture point the player
        /// chose. It is dropped when the player dies (new generation) or picks another point.
        /// </summary>
        private static bool SquadSpawnReusable(SpawnPoint spawn)
        {
            return _squadSpawnPoint == spawn &&
                   _squadSpawnGeneration == _spawnGeneration;
        }

        /// <summary>
        /// The one position this deployment uses. The first actor to spawn picks the capture point's
        /// child transform and everyone else reuses it; the bots are placed in a tight ring around
        /// it so the player lands in the middle of the squad instead of inside one of them.
        /// </summary>
        private static Vector3 SquadSpawnPosition(SpawnPoint spawn, bool ring)
        {
            Vector3 basePosition = SquadSpawnBase(spawn);

            if (!ring)
            {
                // The player takes the exact spot the squad was told to deploy from.
                return basePosition;
            }

            int index = _squadSpawnCount++;
            int ringIndex = index / 6;
            int slot = index % 6;

            float radius = 1.8f + 1.4f * ringIndex;
            float angle = (slot * 60f + 90f) * Mathf.Deg2Rad;

            return basePosition + new Vector3(Mathf.Sin(angle), 0f, Mathf.Cos(angle)) * radius;
        }

        /// <summary>
        /// The base spawn transform for this deployment, picked once and reused. Never consumes a
        /// ring slot, so it is safe to call from the counting loop.
        /// </summary>
        private static Vector3 SquadSpawnBase(SpawnPoint spawn)
        {
            if (!SquadSpawnReusable(spawn))
            {
                _squadSpawnPoint = spawn;
                _squadSpawnPosition = spawn.GetSpawnPosition();
                _squadSpawnCount = 0;
                _squadSpawnGeneration = _spawnGeneration;
            }

            return _squadSpawnPosition;
        }

        /// <summary>
        /// Called from the <c>Squad.AddMember</c> prefix. The player's squad may never grow past the
        /// configured fire-team size, including the player.
        /// </summary>
        internal static bool AllowSquadMember(Squad squad, ActorController member)
        {
            if (!Enabled.Value || squad == null || member == null || member.actor == null)
            {
                return true;
            }

            var fps = LocalPlayer.controller;
            if (fps == null || squad != fps.playerSquad)
            {
                return true;
            }

            if (member.actor == LocalPlayer.actor)
            {
                return true;
            }

            int max = Mathf.Clamp(SquadSize.Value, 2, 8);
            if (squad.members.Count >= max)
            {
                if (Diagnostic.Value)
                {
                    MissionGunnerPlugin.Log.LogInfo(
                        "lltb: refused " + member.actor.name + " - the fire team is already full");
                }

                // ChangeToSquad has already removed the bot from its old squad before calling
                // AddMember. Leaving its squad pointer aimed at that old squad would make the AI
                // believe it still belongs to a squad that no longer lists it.
                var ai = member as AiActorController;
                if (ai != null)
                {
                    ai.squad = null;
                }

                return false;
            }

            return true;
        }

        private static bool SquadIsFull()
        {
            var fps = LocalPlayer.controller;
            if (fps == null || fps.playerSquad == null)
            {
                return false;
            }

            int need = Mathf.Clamp(SquadSize.Value, 2, 8) - 1;
            return fps.playerSquad.aiMembers.Count >= need;
        }

        /// <summary>
        /// Builds or tops up the fire team.
        /// </summary>
        /// <param name="rally">Hold the fresh team in a ring around its leader for a moment.</param>
        /// <param name="place">
        /// Move the chosen bots onto the player's spawn transform. Only true on the frame the
        /// player lands: the reserved bots were spawned by the wave at the AI commander's capture
        /// point, so they have to be brought over to the spot the player actually deployed at.
        /// </param>
        /// <param name="rosterOnly">
        /// Only use bots reserved out of the player's spawn wave. False is the fallback for game
        /// modes that spawn the player without that wave.
        /// </param>
        private static bool FormSquad(Actor player, SquadRole playerRole, bool allowPartial,
                                      bool rally, bool place, bool rosterOnly)
        {
            var fps = LocalPlayer.controller;
            if (fps == null || player == null)
            {
                return false;
            }

            var squad = fps.playerSquad;
            if (squad == null)
            {
                return false;
            }

            int max = Mathf.Clamp(SquadSize.Value, 2, 8);
            int need = max - 1;

            // A game mode or a script may already have put bots in the player's squad. Drop any
            // excess before assigning roles, so the team stays exactly the configured size.
            while (squad.aiMembers.Count > need)
            {
                var extra = squad.aiMembers[need];
                squad.DropMember(extra);
                if (extra != null)
                {
                    extra.squad = null;
                }
            }

            int missing = need - squad.aiMembers.Count;
            var candidates = FindCandidates(player, player.Position(), rosterOnly);

            // FindCandidates also returns bots that are already in this squad (the old fire team
            // survives the player's death), so filter those out before filling the empty slots.
            var fresh = new List<AiActorController>();
            for (int i = 0; i < candidates.Count; i++)
            {
                if (!squad.members.Contains(candidates[i]))
                {
                    fresh.Add(candidates[i]);
                }
            }

            if (missing > 0)
            {
                if (fresh.Count < missing && !allowPartial)
                {
                    return false;
                }

                int take = Mathf.Min(missing, fresh.Count);
                for (int i = 0; i < take; i++)
                {
                    fresh[i].ChangeToSquad(squad);
                }
            }

            // Assign a role to every AI member. The player already knows theirs from the loadout.
            var roles = RoleSetFor(playerRole, need);
            for (int i = 0; i < squad.aiMembers.Count && i < roles.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai == null || ai.actor == null)
                {
                    continue;
                }

                SquadRole current;
                if (Roles.TryGetValue(ai.actor.actorIndex, out current) && current == roles[i])
                {
                    continue;
                }

                Roles[ai.actor.actorIndex] = roles[i];
                EquipRole(ai.actor, roles[i]);
            }

            if (place)
            {
                PlaceSquadAtSpawn(squad, player);
            }

            // Reordering the squad, picking a new formation and telling the game mode about it are
            // only worth doing when the team actually changed. Tick calls FormSquad every couple of
            // seconds while a slot is empty, and rerolling the formation each time would make the
            // followers jitter.
            string key = FormationKey(squad, playerRole);
            bool changed = key != _formationKey;
            _formationKey = key;

            if (changed)
            {
                ApplyLeadership(squad, player, playerRole);
                squad.SetRandomFormation();

                if (GameModeBase.activeGameMode != null)
                {
                    GameModeBase.activeGameMode.OnSquadSpawned(squad);
                }
            }

            RememberRoster(squad);

            _playerRole = playerRole;
            _active = squad.members.Count > 1;

            if (_active && !_announced)
            {
                _announced = true;
                PushChat("SQUAD",
                         "Long Live The Brotherhood: " + squad.members.Count + "-man fire team formed. " +
                         "You are " + RoleName(playerRole) + ".",
                         SystemColor);
            }

            if (rally && changed)
            {
                BeginRally(squad);
            }

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "lltb: squad formed with " + squad.members.Count + " members; player role " +
                    RoleName(playerRole) + ", leader " + LeaderName(squad));
            }

            return true;
        }

        /// <summary>
        /// Puts the whole fire team on the player's spawn transform, in a tight ring so nobody
        /// spawns inside anybody else. The wave spawns its bots at the AI commander's capture
        /// point, so this is what makes the squad actually appear with the player.
        /// </summary>
        private static void PlaceSquadAtSpawn(Squad squad, Actor player)
        {
            var spawn = ResolveSpawn(player);
            Vector3 center = spawn != null ? SquadSpawnBase(spawn) : player.Position();
            float step = 360f / Mathf.Max(1, squad.aiMembers.Count);

            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai == null || ai.actor == null || ai.actor.dead || ai.actor.IsSeated())
                {
                    continue;
                }

                // A bot that is already at the spawn location stays where the game put it.
                if (IsNearSpawn(ai.actor.Position(), center))
                {
                    continue;
                }

                float angle = step * i * Mathf.Deg2Rad;
                var offset = new Vector3(Mathf.Sin(angle), 0f, Mathf.Cos(angle)) * 1.8f;
                var target = center + offset;
                target.y = center.y;

                if (ai.HasPath())
                {
                    ai.CancelPath(false);
                }

                ai.actor.SetPositionAndRotation(target, ai.actor.transform.rotation);
            }
        }

        /// <summary>
        /// Identity of the current team shape. FormSquad runs every couple of seconds while a slot
        /// is empty; reordering the squad and rerolling its formation on every one of those calls
        /// would make the followers jitter, so the heavy steps only run when this changes.
        /// </summary>
        private static string FormationKey(Squad squad, SquadRole playerRole)
        {
            string key = ((int)playerRole).ToString();

            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                key += ":" + (ai != null && ai.actor != null ? ai.actor.actorIndex : -1);
            }

            return key;
        }

        /// <summary>
        /// Records which bots belong to the fire team. Members that died stay on the list: their
        /// actor is the same actor when it respawns, so they can be pulled back into the squad and
        /// can be redirected to the squad's capture point. The list is capped at the fire-team size
        /// so leftover reservations cannot pile up.
        /// </summary>
        private static void RememberRoster(Squad squad)
        {
            int need = Mathf.Clamp(SquadSize.Value, 2, 8) - 1;
            var kept = new List<int>();

            // Squad members first, so a full team always keeps the bots that are actually in it.
            for (int i = 0; i < squad.aiMembers.Count && kept.Count < need; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai != null && ai.actor != null && !kept.Contains(ai.actor.actorIndex))
                {
                    kept.Add(ai.actor.actorIndex);
                }
            }

            // Then the rest of the roster: reservations that have not spawned yet and members that
            // died and are waiting to come back.
            for (int i = 0; i < Roster.Count && kept.Count < need; i++)
            {
                int index = Roster[i];
                if (kept.Contains(index) || FindActor(index) == null)
                {
                    continue;
                }

                kept.Add(index);
            }

            Roster.Clear();
            Roster.AddRange(kept);
        }

        private static Actor FindActor(int actorIndex)
        {
            var manager = ActorManager.instance;
            if (manager == null || manager.actors == null)
            {
                return null;
            }

            for (int i = 0; i < manager.actors.Count; i++)
            {
                var actor = manager.actors[i];
                if (actor != null && actor.actorIndex == actorIndex)
                {
                    return actor;
                }
            }

            return null;
        }

        /// <summary>
        /// While the player is alive, a squadmate that dies is released from the fire team for good.
        /// It respawns with the AI squads like any other bot instead of rejoining or being sent to
        /// the player's spawn; the player gets a new full team on their own next deployment.
        /// </summary>
        private static void DropDeadSquadmates()
        {
            for (int i = Roster.Count - 1; i >= 0; i--)
            {
                var actor = FindActor(Roster[i]);
                if (actor != null && !actor.dead)
                {
                    continue;
                }

                if (Diagnostic.Value)
                {
                    MissionGunnerPlugin.Log.LogInfo(
                        "lltb: released " + (actor != null ? actor.name : "#" + Roster[i]) +
                        " from the fire team; it respawns with the AI squads");
                }

                Roster.RemoveAt(i);
            }
        }

        /// <summary>
        /// A freshly spawned fire team forms a loose ring around its leader and holds it for a few
        /// seconds before it starts moving. The default AI movement is overridden for the duration,
        /// otherwise the follower logic would immediately walk everyone back into formation.
        /// </summary>
        private static void BeginRally(Squad squad)
        {
            if (squad == null || RallySeconds.Value <= 0f || MissionGunnerPlugin.Instance == null)
            {
                return;
            }

            if (_rallyRoutine != null)
            {
                return;
            }

            _rallyRoutine = MissionGunnerPlugin.Instance.StartCoroutine(RallyRoutine(squad));
        }

        private static IEnumerator RallyRoutine(Squad squad)
        {
            const float radius = 4.5f;

            RallyHeld.Clear();

            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai == null || ai.actor == null || ai.actor.dead || ai.actor.IsSeated())
                {
                    continue;
                }

                ai.OverrideDefaultMovement();
                RallyHeld.Add(ai);
            }

            var leader = squad.Leader();
            if (leader != null && leader.actor != null && RallyHeld.Count > 0)
            {
                Vector3 center = leader.actor.Position();
                float step = 360f / RallyHeld.Count;

                for (int i = 0; i < RallyHeld.Count; i++)
                {
                    float angle = step * i * Mathf.Deg2Rad;
                    var offset = new Vector3(Mathf.Sin(angle), 0f, Mathf.Cos(angle)) * radius;
                    RallyHeld[i].Goto(center + offset, true);
                }
            }

            if (Diagnostic.Value && RallyHeld.Count > 0)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "lltb: fire team rallying for " + RallySeconds.Value + "s");
            }

            yield return new WaitForSeconds(RallySeconds.Value);

            FinishRally();

            // Resume the squad's own movement now rather than waiting for the stand-still timeout.
            var aiLeader = squad.Leader() as AiActorController;
            if (squad.order != null && aiLeader != null)
            {
                squad.ReissueLastMoveSegment();
            }
        }

        /// <summary>Releases the held bots. Safe to call whether or not a rally is running.</summary>
        private static void FinishRally()
        {
            for (int i = 0; i < RallyHeld.Count; i++)
            {
                if (RallyHeld[i] != null)
                {
                    RallyHeld[i].ReleaseDefaultMovementOverride();
                }
            }

            RallyHeld.Clear();
            _rallyRoutine = null;
        }

        private static void ReleaseRally()
        {
            if (_rallyRoutine != null && MissionGunnerPlugin.Instance != null)
            {
                MissionGunnerPlugin.Instance.StopCoroutine(_rallyRoutine);
            }

            FinishRally();
        }

        /// <summary>
        /// The game treats <c>squad.members[0]</c> as the leader in several places, so when the player
        /// is not the Team Leader the AI leader is moved to the front of the list as well as being
        /// installed through <see cref="Squad.MakeLeader"/>.
        /// </summary>
        private static void ApplyLeadership(Squad squad, Actor player, SquadRole playerRole)
        {
            if (playerRole == SquadRole.TeamLeader)
            {
                squad.MakeLeader(player.controller);
                for (int i = 0; i < squad.aiMembers.Count; i++)
                {
                    if (squad.aiMembers[i] != null)
                    {
                        squad.aiMembers[i].isSquadLeader = false;
                    }
                }
                return;
            }

            AiActorController leader = null;

            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai == null || ai.actor == null)
                {
                    continue;
                }

                SquadRole role;
                if (Roles.TryGetValue(ai.actor.actorIndex, out role) && role == SquadRole.TeamLeader)
                {
                    leader = ai;
                    break;
                }
            }

            if (leader == null && squad.aiMembers.Count > 0)
            {
                leader = squad.aiMembers[0];
            }

            if (leader == null)
            {
                return;
            }

            Roles[leader.actor.actorIndex] = SquadRole.TeamLeader;

            squad.members.Remove(leader);
            squad.members.Insert(0, leader);

            for (int i = 0; i < squad.members.Count; i++)
            {
                var ai = squad.members[i] as AiActorController;
                if (ai != null)
                {
                    ai.squadMemberIndex = i;
                    ai.isSquadLeader = i == 0;
                }
            }

            squad.MakeLeader(leader);
        }

        /// <summary>
        /// Bots the fire team may be built from.
        ///
        /// With <paramref name="rosterOnly"/> the team can only be filled with bots reserved out of
        /// the player's own spawn wave. That is what keeps a dead squadmate from being replaced by
        /// an unrelated bot a second later: the squad is allowed to run out of people.
        ///
        /// Without it (the fallback for game modes that never hand the player a spawn wave) a bot
        /// also has to be standing near <paramref name="around"/>, so nothing is pulled in from the
        /// other side of the map.
        /// </summary>
        private static List<AiActorController> FindCandidates(Actor player, Vector3 around,
                                                             bool rosterOnly)
        {
            var result = new List<AiActorController>();

            if (player == null || ActorManager.instance == null)
            {
                return result;
            }

            var alive = ActorManager.AliveActorsOnTeam(player.team);
            if (alive == null)
            {
                return result;
            }

            for (int i = 0; i < alive.Count; i++)
            {
                var actor = alive[i];
                if (actor == null || actor == player || actor.dead || !actor.aiControlled)
                {
                    continue;
                }

                if (actor.IsSeated() || actor.isScheduledToSpawn || actor.isInvisibleFollower)
                {
                    continue;
                }

                bool reserved = Roster.Contains(actor.actorIndex);

                if (rosterOnly && !reserved)
                {
                    continue;
                }

                if (!reserved && !IsNearSpawn(actor.Position(), around))
                {
                    continue;
                }

                var ai = actor.controller as AiActorController;
                if (ai == null || ai.actor == null || !ai.modifier.canJoinPlayerSquad)
                {
                    continue;
                }

                result.Add(ai);
            }

            // Former members of the fire team first, so a respawn keeps the same squad. Then
            // non-leaders, then whoever is closest. Pulling a leader out of another squad is legal
            // but it forces that squad to elect a new leader, so it is the last resort.
            result.Sort(delegate(AiActorController a, AiActorController b)
            {
                int rosterOrder = (Roster.Contains(a.actor.actorIndex) ? 0 : 1) -
                                  (Roster.Contains(b.actor.actorIndex) ? 0 : 1);
                if (rosterOrder != 0)
                {
                    return rosterOrder;
                }

                int leaderOrder = (a.isSquadLeader ? 1 : 0) - (b.isSquadLeader ? 1 : 0);
                if (leaderOrder != 0)
                {
                    return leaderOrder;
                }

                float da = (a.actor.Position() - around).sqrMagnitude;
                float db = (b.actor.Position() - around).sqrMagnitude;
                return da.CompareTo(db);
            });

            return result;
        }

        private static List<SquadRole> RoleSetFor(SquadRole playerRole, int count)
        {
            var order = new[]
            {
                SquadRole.TeamLeader,
                SquadRole.Grenadier,
                SquadRole.AutomaticRifleman,
                SquadRole.Rifleman
            };

            var available = new List<SquadRole>();
            for (int i = 0; i < order.Length; i++)
            {
                if (order[i] != playerRole)
                {
                    available.Add(order[i]);
                }
            }

            if (available.Count == 0)
            {
                available.Add(playerRole);
            }

            var roles = new List<SquadRole>(count);
            for (int i = 0; i < count; i++)
            {
                roles.Add(available[i % available.Count]);
            }

            return roles;
        }

        private static SquadRole DetectRole(Actor actor)
        {
            if (actor == null || actor.weapons == null)
            {
                return SquadRole.Rifleman;
            }

            if (HasLeaderKit(actor))
            {
                return SquadRole.TeamLeader;
            }

            if (HasGrenadeLauncher(actor))
            {
                return SquadRole.Grenadier;
            }

            var primary = actor.weapons.Length > 0 ? actor.weapons[0] : null;
            if (primary == null || primary.weaponEntry == null)
            {
                return SquadRole.Rifleman;
            }

            var entry = primary.weaponEntry;
            entry.GenerateMainWeaponRole();

            if (HasTag(entry, "SUPPORT"))
            {
                return SquadRole.AutomaticRifleman;
            }

            if (primary.configuration != null && primary.configuration.auto &&
                (primary.configuration.ammo >= 45 || primary.configuration.spareAmmo >= 200))
            {
                return SquadRole.AutomaticRifleman;
            }

            return SquadRole.Rifleman;
        }

        /// <summary>
        /// Whether the loadout carries a grenade launcher anywhere. A launcher in a gear slot is as
        /// much a Grenadier choice as one in the primary slot, but a thrown grenade (role Grenade)
        /// only counts in the primary slot.
        /// </summary>
        private static bool HasGrenadeLauncher(Actor actor)
        {
            if (actor == null || actor.weapons == null)
            {
                return false;
            }

            for (int i = 0; i < actor.weapons.Length; i++)
            {
                var weapon = actor.weapons[i];
                if (weapon == null)
                {
                    continue;
                }

                var entry = weapon.weaponEntry;
                if (entry != null)
                {
                    entry.GenerateMainWeaponRole();
                    if (entry.mainRole == Weapon.WeaponRole.GrenadeLauncher)
                    {
                        return true;
                    }

                    if (i == 0 && entry.mainRole == Weapon.WeaponRole.Grenade)
                    {
                        return true;
                    }
                }

                if (HasGrenadeSubWeapon(weapon))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool HasLeaderKit(Actor actor)
        {
            if (actor == null || actor.weapons == null)
            {
                return false;
            }

            for (int i = 0; i < actor.weapons.Length; i++)
            {
                var weapon = actor.weapons[i];
                if (weapon == null)
                {
                    continue;
                }

                if (weapon is SquadLeaderKit)
                {
                    return true;
                }

                var entry = weapon.weaponEntry;
                if (entry != null && !string.IsNullOrEmpty(entry.name) &&
                    entry.name.IndexOf("leader kit", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static void EquipRole(Actor actor, SquadRole role)
        {
            if (actor == null || actor.dead || actor.IsSeated())
            {
                return;
            }

            var primary = FindPrimary(role);
            if (primary != null)
            {
                actor.EquipNewWeaponEntry(primary, 0, false);
            }

            actor.SwitchToFirstAvailableWeapon();
        }

        private static WeaponManager.WeaponEntry FindPrimary(SquadRole role)
        {
            var manager = WeaponManager.instance;
            if (manager == null || manager.allWeapons == null)
            {
                return null;
            }

            WeaponManager.WeaponEntry best = null;
            int bestScore = int.MinValue;

            for (int i = 0; i < manager.allWeapons.Count; i++)
            {
                var entry = manager.allWeapons[i];
                if (entry == null || entry.prefab == null || entry.hidden)
                {
                    continue;
                }

                if (entry.slot != WeaponManager.WeaponSlot.Primary)
                {
                    continue;
                }

                if (!entry.usableByAi && !entry.usableByAiAllowOverride)
                {
                    continue;
                }

                var weapon = entry.prefab.GetComponent<Weapon>();
                if (weapon == null || weapon.configuration == null || weapon.IsMountedWeapon())
                {
                    continue;
                }

                entry.GenerateMainWeaponRole();

                int score = ScorePrimary(role, entry, weapon);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = entry;
                }
            }

            return best;
        }

        private static int ScorePrimary(SquadRole role, WeaponManager.WeaponEntry entry, Weapon weapon)
        {
            int score = 0;

            bool isLauncher = entry.mainRole == Weapon.WeaponRole.GrenadeLauncher ||
                              entry.mainRole == Weapon.WeaponRole.Grenade;
            bool isAuto = weapon.configuration.auto;
            int ammo = weapon.configuration.ammo;
            int spare = weapon.configuration.spareAmmo;

            switch (role)
            {
                case SquadRole.TeamLeader:
                    if (HasTag(entry, "ASSAULT")) score += 60;
                    if (entry.mainRole == Weapon.WeaponRole.AutoRifle ||
                        entry.mainRole == Weapon.WeaponRole.SemiAutoRifle) score += 30;
                    if (isLauncher) score -= 120;
                    break;

                case SquadRole.Grenadier:
                    if (isLauncher) score += 120;
                    if (HasGrenadeSubWeapon(weapon)) score += 90;
                    if (HasTag(entry, "ASSAULT")) score += 20;
                    if (HasTag(entry, "SUPPORT")) score -= 20;
                    break;

                case SquadRole.AutomaticRifleman:
                    if (HasTag(entry, "SUPPORT")) score += 120;
                    if (isAuto && ammo >= 45) score += 70;
                    if (spare >= 200) score += 30;
                    if (isLauncher) score -= 120;
                    break;

                case SquadRole.Rifleman:
                    if (HasTag(entry, "ASSAULT")) score += 60;
                    if (entry.mainRole == Weapon.WeaponRole.AutoRifle ||
                        entry.mainRole == Weapon.WeaponRole.SemiAutoRifle) score += 40;
                    if (HasTag(entry, "SUPPORT")) score -= 20;
                    if (isLauncher) score -= 120;
                    break;
            }

            return score;
        }

        private static bool HasGrenadeSubWeapon(Weapon weapon)
        {
            if (weapon == null || weapon.alternativeWeapons == null)
            {
                return false;
            }

            for (int i = 0; i < weapon.alternativeWeapons.Count; i++)
            {
                var alternative = weapon.alternativeWeapons[i];
                if (alternative == null)
                {
                    continue;
                }

                var entry = alternative.weaponEntry;
                if (entry != null)
                {
                    entry.GenerateMainWeaponRole();
                    if (entry.mainRole == Weapon.WeaponRole.GrenadeLauncher ||
                        entry.mainRole == Weapon.WeaponRole.Grenade)
                    {
                        return true;
                    }
                }

                var projectile = alternative.configuration != null
                    ? alternative.configuration.projectilePrefab
                    : null;

                if (projectile != null &&
                    (projectile.GetComponent<GrenadeProjectile>() != null ||
                     projectile.GetComponent<ExplodingProjectile>() != null))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool HasTag(WeaponManager.WeaponEntry entry, string tag)
        {
            if (entry == null || entry.tags == null)
            {
                return false;
            }

            for (int i = 0; i < entry.tags.Length; i++)
            {
                if (string.Equals(entry.tags[i], tag, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Polled from <see cref="HudRunner.Update"/>; callouts and chat expiry live here.</summary>
        internal static void Tick()
        {
            if (!Enabled.Value || GameManager.instance == null || Time.time < _nextTick)
            {
                return;
            }

            _nextTick = Time.time + 0.2f;
            ExpireChat();

            var player = LocalPlayer.actor;
            if (player == null)
            {
                _active = false;
                return;
            }

            // The radio belongs to one life. Clear it the moment the player dies so the next
            // deployment starts with an empty chat box instead of the previous squad's last words.
            if (player.dead)
            {
                if (!_playerWasDead)
                {
                    _playerWasDead = true;
                    Lines.Clear();
                    ReleaseRally();

                    // A new life picks a new spawn transform; the squad must not keep using the
                    // one the previous deployment landed on.
                    _spawnGeneration++;
                }

                _active = false;
                return;
            }

            _playerWasDead = false;
            DropDeadSquadmates();

            var fps = LocalPlayer.controller;
            if (fps == null)
            {
                _active = false;
                return;
            }

            var squad = fps.playerSquad;
            if (squad == null)
            {
                _active = false;
                return;
            }

            // Pick up reserved squadmates that spawned with the player but did not make it into the
            // squad on the first try. Dead squadmates are already off the roster, so a squad that
            // loses people stays short for the rest of this life.
            if (Time.time >= _nextFormAttempt && !SquadIsFull())
            {
                _nextFormAttempt = Time.time + 2f;

                _playerRole = DetectRole(player);

                if (FormSquad(player, _playerRole, true, false, false, true))
                {
                    squad = fps.playerSquad;
                }
            }

            _active = squad != null && squad.members.Count > 1;

            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai == null || ai.actor == null || ai.actor.dead)
                {
                    continue;
                }

                if (ai.HasSpottedTarget())
                {
                    var target = ai.GetTarget();
                    if (target != null && !target.dead && target.team != player.team)
                    {
                        Callout(ai, target);
                    }
                }
                else if (ai.IsTakingFire())
                {
                    Callout(ai, null);
                }
            }
        }

        /// <summary>Called from the <c>Actor.Damage</c> postfix, so a hit from a known shooter is
        /// reported with a real range even when the AI has not turned to face them yet.</summary>
        internal static void OnActorDamaged(Actor actor, DamageInfo info)
        {
            if (!Enabled.Value || actor == null || !actor.aiControlled)
            {
                return;
            }

            var ai = actor.controller as AiActorController;
            if (ai == null || info.sourceActor == null || info.sourceActor.team == actor.team)
            {
                return;
            }

            var fps = LocalPlayer.controller;
            if (fps == null)
            {
                return;
            }

            var squad = fps.playerSquad;
            if (squad == null || !squad.aiMembers.Contains(ai))
            {
                return;
            }

            Callout(ai, info.sourceActor);
        }

        private static void Callout(AiActorController speaker, Actor target)
        {
            if (speaker == null || speaker.actor == null)
            {
                return;
            }

            if (target != null && target.dead)
            {
                return;
            }

            string key;
            Vector3 position;
            string what = null;
            float distance = -1f;

            if (target != null)
            {
                key = GroupKey(target);
                position = target.Position();
                what = DescribeTarget(target);
                distance = Vector3.Distance(speaker.actor.Position(), position);
            }
            else
            {
                var direction = speaker.takingFireDirection;
                direction.y = 0f;

                if (direction.sqrMagnitude < 0.0001f)
                {
                    return;
                }

                position = speaker.actor.Position() + direction.normalized * 100f;
                float fireBearing = Compass.BearingOf(speaker.actor.Position(), position);
                key = "fire:" + Mathf.RoundToInt(fireBearing / 30f);
            }

            float now = Time.time;

            float last;
            if (LastCallout.TryGetValue(key, out last))
            {
                if (now - last < CalloutCooldown.Value)
                {
                    return;
                }

                // Still looking at the same group: it has already been reported for this contact.
                if (target != null && SquadStillSees(key))
                {
                    return;
                }
            }

            LastCallout[key] = now;

            float bearing = Compass.BearingOf(speaker.actor.Position(), position);
            int bearingDegrees = Mathf.RoundToInt(bearing) % 360;

            // Spoken like a soldier would say it: "Enemy bearing 280 about 100 meters!"
            string message = target != null
                ? what + " bearing " + bearingDegrees
                : "Taking fire from bearing " + bearingDegrees;

            if (distance >= 0f)
            {
                message += " about " + FormatDistance(distance);
            }

            message += "!";

            PushChat(SpeakerTag(speaker), message, CalloutColor);

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "lltb callout [" + key + "] " + SpeakerTag(speaker) + ": " + message);
            }
        }

        private static bool SquadStillSees(string key)
        {
            var fps = LocalPlayer.controller;
            if (fps == null)
            {
                return false;
            }

            var squad = fps.playerSquad;
            if (squad == null)
            {
                return false;
            }

            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai == null || ai.actor == null || ai.actor.dead || !ai.HasSpottedTarget())
                {
                    continue;
                }

                var target = ai.GetTarget();
                if (target != null && !target.dead && GroupKey(target) == key)
                {
                    return true;
                }
            }

            return false;
        }

        private static string GroupKey(Actor target)
        {
            if (target == null)
            {
                return "none";
            }

            if (target.IsSeated() && target.seat != null && target.seat.vehicle != null)
            {
                return "vehicle:" + target.seat.vehicle.GetInstanceID();
            }

            var ai = target.controller as AiActorController;
            if (ai != null && ai.squad != null)
            {
                return "squad:" + ai.squad.number;
            }

            return "actor:" + target.actorIndex;
        }

        private static string DescribeTarget(Actor target)
        {
            if (target.IsSeated() && target.seat != null && target.seat.vehicle != null)
            {
                return "Enemy " + target.seat.vehicle.name;
            }

            var ai = target.controller as AiActorController;
            if (ai != null && ai.squad != null)
            {
                int count = 0;
                for (int i = 0; i < ai.squad.members.Count; i++)
                {
                    var member = ai.squad.members[i];
                    if (member != null && member.actor != null && !member.actor.dead)
                    {
                        count++;
                    }
                }

                if (count > 1)
                {
                    return "Enemy squad of " + count;
                }
            }

            return "Enemy infantry";
        }

        private static string FormatDistance(float metres)
        {
            if (metres < 10f)
            {
                return Mathf.RoundToInt(metres) + " meters";
            }

            return (Mathf.RoundToInt(metres / 10f) * 10) + " meters";
        }

        private static string SpeakerTag(AiActorController speaker)
        {
            SquadRole role;
            if (speaker.actor == null || !Roles.TryGetValue(speaker.actor.actorIndex, out role))
            {
                role = DetectRole(speaker.actor);
            }

            string name = speaker.actor != null && !string.IsNullOrEmpty(speaker.actor.name)
                ? speaker.actor.name
                : "Squadmate";

            return name + " (" + RoleName(role) + ")";
        }

        private static string RoleName(SquadRole role)
        {
            switch (role)
            {
                case SquadRole.TeamLeader:
                    return "Team Leader";
                case SquadRole.Grenadier:
                    return "Grenadier";
                case SquadRole.AutomaticRifleman:
                    return "Automatic Rifleman";
                default:
                    return "Rifleman";
            }
        }

        private static string LeaderName(Squad squad)
        {
            if (squad == null || squad.Leader() == null || squad.Leader().actor == null)
            {
                return "?";
            }

            return squad.Leader().actor == LocalPlayer.actor ? "you" : squad.Leader().actor.name;
        }

        /// <summary>
        /// The AI leader of the player's squad, or null when the player leads, there is no squad,
        /// or the given squad is not the player's.
        /// </summary>
        private static AiActorController SpeakingLeader(Squad squad)
        {
            var fps = LocalPlayer.controller;
            if (!Enabled.Value || squad == null || fps == null || squad != fps.playerSquad)
            {
                return null;
            }

            if (LocalPlayer.actor == null || LocalPlayer.actor.dead)
            {
                return null;
            }

            var leader = squad.Leader() as AiActorController;
            return leader != null && leader.actor != null && !leader.actor.dead ? leader : null;
        }

        /// <summary>
        /// Called from the <c>Squad.AssignOrder</c> postfix. When an AI leads the player's squad it
        /// says the new order out loud, the way it would on the radio. Re-assigning the order the
        /// squad already has is not a new command and stays quiet.
        /// </summary>
        internal static void OnSquadOrder(Squad squad, Order order)
        {
            var leader = SpeakingLeader(squad);
            if (leader == null || order == null)
            {
                return;
            }

            string key = order.uniqueID + ":" + order.type;
            if (key == _lastOrderKey)
            {
                return;
            }

            _lastOrderKey = key;

            var target = order.target != null ? order.target : order.source;
            string where = target != null && !string.IsNullOrEmpty(target.shortName) ? target.shortName : null;
            string message;

            switch (order.type)
            {
                case Order.OrderType.Attack:
                    message = where != null ? "Move out! We're taking " + where : "Move out! We're going in";
                    break;
                case Order.OrderType.Defend:
                    message = where != null ? "Dig in, we're holding " + where : "Dig in, we hold here";
                    break;
                case Order.OrderType.Roam:
                    message = "We're roaming. Eyes open";
                    break;
                case Order.OrderType.Repair:
                    message = "Moving to patch up our vehicles";
                    break;
                case Order.OrderType.Move:
                    message = where != null ? "On me, moving to " + where : "On me, we're moving";
                    break;
                case Order.OrderType.PatrolBase:
                    message = where != null ? "Patrolling around " + where : "Patrolling the area";
                    break;
                case Order.OrderType.PatrolWaypoints:
                    message = "Patrolling the route. Stay tight";
                    break;
                default:
                    return;
            }

            // Bearing and range to the objective, in the same words the callouts use.
            if (order.type != Order.OrderType.Roam && order.type != Order.OrderType.PatrolWaypoints &&
                (order.target != null || order.targetSquad != null || order.hasOverrideTargetPosition))
            {
                Vector3 objective = order.ResolveCurrentTargetPosition();
                Vector3 from = leader.actor.Position();
                var flat = objective - from;
                flat.y = 0f;

                if (flat.magnitude >= 30f)
                {
                    message += ", bearing " + (Mathf.RoundToInt(Compass.BearingOf(from, objective)) % 360) +
                               " about " + FormatDistance(flat.magnitude);
                }
            }

            SayAsLeader(leader, message + "!");
        }

        /// <summary>Called from the <c>Squad.EnterVehicle</c> postfix.</summary>
        internal static void OnSquadEnterVehicle(Squad squad, Vehicle vehicle)
        {
            var leader = SpeakingLeader(squad);
            if (leader == null || vehicle == null)
            {
                return;
            }

            SayAsLeader(leader, "Mount up, get in the " + vehicle.name + "!");
        }

        /// <summary>Called from the <c>Squad.ExitVehicle</c> postfix.</summary>
        internal static void OnSquadExitVehicle(Squad squad)
        {
            var leader = SpeakingLeader(squad);
            if (leader == null)
            {
                return;
            }

            SayAsLeader(leader, "Dismount! Everybody out!");
        }

        private static void SayAsLeader(AiActorController leader, string message)
        {
            // The vehicle calls can fire again for the same vehicle as stragglers re-enter; one
            // line per command is enough.
            string key = "order:" + message;
            float last;
            if (LastCallout.TryGetValue(key, out last) && Time.time - last < 10f)
            {
                return;
            }

            LastCallout[key] = Time.time;
            PushChat(SpeakerTag(leader), message, OrderColor);

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo("lltb order " + SpeakerTag(leader) + ": " + message);
            }
        }

        private static void PushChat(string speaker, string message, Color color)
        {
            Lines.Add(new ChatLine
            {
                Text = speaker + ": " + message,
                Time = Time.time,
                Color = color
            });

            while (Lines.Count > MaxChatLines)
            {
                Lines.RemoveAt(0);
            }
        }

        private static void ExpireChat()
        {
            for (int i = Lines.Count - 1; i >= 0; i--)
            {
                if (Time.time - Lines[i].Time > ChatDuration.Value)
                {
                    Lines.RemoveAt(i);
                }
            }
        }

        /// <summary>Draws the squad status, the spawn hold notice and the chat box.</summary>
        internal static void Draw()
        {
            if (!Enabled.Value || GameManager.instance == null)
            {
                return;
            }

            float scale = Mathf.Clamp(Screen.height / 1080f, 0.75f, 2f);
            EnsureStyles(scale);

            int lines = ChatLineCount();

            if (_deployPending)
            {
                DrawDeployStatus(scale);
            }
            else if (LocalPlayer.controller != null && LocalPlayer.actor != null &&
                     !LocalPlayer.actor.dead)
            {
                DrawSquadStatus(scale, lines);
            }

            DrawChat(scale, lines);
        }

        private static void DrawDeployStatus(float scale)
        {
            // The loadout screen has its own layout; the spawn-hold notice belongs behind it.
            if (LoadoutUi.instance != null && LoadoutUi.IsOpen())
            {
                return;
            }

            float width = 380f * scale;
            float height = 28f * scale;
            float y = (Compass.Enabled.Value ? 68f : 12f) * scale;
            var rect = new Rect((Screen.width - width) * 0.5f, y, width, height);

            var previous = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.55f);
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = previous;

            string text = _deployHave >= _deployNeed
                ? "DEPLOYING SQUAD..."
                : "WAITING FOR SQUAD  " + _deployHave + "/" + _deployNeed;

            GUI.Label(rect, text, _deployStyle);
        }

        private static void DrawSquadStatus(float scale, int lines)
        {
            if (LocalPlayer.controller == null || LocalPlayer.actor == null ||
                LocalPlayer.actor.dead)
            {
                return;
            }

            var squad = LocalPlayer.squad;
            if (squad == null)
            {
                return;
            }

            // Same width as the radio, stacked directly on top of it. When the radio is empty the
            // bar sits where the radio would have started, so it never jumps across the screen.
            float width = ChatWidth * scale;
            float height = SquadBarHeight * scale;
            float bottom = Screen.height - ChatBottomMargin * scale;
            float chatTop = lines > 0 ? bottom - ChatHeight(scale, lines) : bottom;
            var rect = new Rect(16f * scale, chatTop - SquadBarGap * scale - height, width, height);

            var previous = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.5f);
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = previous;

            string text = "SQUAD " + squad.members.Count + "/" +
                          Mathf.Clamp(SquadSize.Value, 2, 8) +
                          "  |  ROLE: " + RoleName(_playerRole) +
                          "  |  LEADER: " + LeaderName(squad);

            GUI.Label(rect, text, _statusStyle);
        }

        private static int ChatLineCount()
        {
            if (!_active || Lines.Count == 0)
            {
                return 0;
            }

            // The loadout screen has its own layout; do not draw the radio over it.
            if (LoadoutUi.instance != null && LoadoutUi.IsOpen())
            {
                return 0;
            }

            return Mathf.Min(VisibleChatLines, Lines.Count);
        }

        private static float ChatHeight(float scale, int lines)
        {
            return (ChatHeaderHeight + lines * ChatLineHeight + ChatPadding * 2f) * scale;
        }

        private static void DrawChat(float scale, int lines)
        {
            if (lines <= 0)
            {
                return;
            }

            int start = Lines.Count - lines;

            float width = ChatWidth * scale;
            float lineHeight = ChatLineHeight * scale;
            float headerHeight = ChatHeaderHeight * scale;
            float padding = ChatPadding * scale;
            float height = ChatHeight(scale, lines);

            var box = new Rect(16f * scale, Screen.height - height - ChatBottomMargin * scale,
                               width, height);

            var previous = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.58f);
            GUI.DrawTexture(box, Texture2D.whiteTexture);
            GUI.color = previous;

            GUI.Label(new Rect(box.x + padding, box.y + padding, box.width - padding * 2f,
                               headerHeight),
                      "SQUAD NET", _chatHeaderStyle);

            for (int i = 0; i < lines; i++)
            {
                var line = Lines[start + i];

                GUI.color = line.Color;
                GUI.Label(new Rect(box.x + padding,
                                   box.y + padding + headerHeight + i * lineHeight,
                                   box.width - padding * 2f, lineHeight),
                          line.Text, _chatStyle);
            }

            GUI.color = previous;
        }

        private static void EnsureStyles(float scale)
        {
            if (Mathf.Abs(scale - _styleScale) < 0.01f && _deployStyle != null)
            {
                return;
            }

            _styleScale = scale;

            _deployStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleCenter,
                fontStyle = FontStyle.Bold,
                fontSize = Mathf.RoundToInt(14f * scale)
            };
            _deployStyle.normal.textColor = new Color(1f, 0.92f, 0.65f, 1f);

            _statusStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleCenter,
                fontStyle = FontStyle.Bold,
                fontSize = Mathf.RoundToInt(13f * scale)
            };
            _statusStyle.normal.textColor = new Color(0.82f, 0.94f, 1f, 1f);

            _chatStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleLeft,
                fontSize = Mathf.RoundToInt(13f * scale),
                wordWrap = false,
                clipping = TextClipping.Clip
            };
            _chatStyle.normal.textColor = Color.white;

            _chatHeaderStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleLeft,
                fontStyle = FontStyle.Bold,
                fontSize = Mathf.RoundToInt(12f * scale)
            };
            _chatHeaderStyle.normal.textColor = new Color(0.55f, 1f, 0.65f, 1f);
        }
    }


    /// <summary>
    /// Feature 2: foliage and vehicle hulls conceal the player from bots.
    ///
    /// Every bush and tree on these maps is an ordinary GameObject carrying a LODGroup, spawned by
    /// MapMagic's object output. They are *not* terrain trees (the terrain reports zero tree
    /// instances) and they are *not* terrain detail objects either (the terrain reports a 0x0 detail
    /// layer and no detail prototypes), so neither the terrain tree pipeline nor the detail renderer
    /// knows they exist. Physics only sees a trunk mesh plus a small "Vis Occluder" capsule at the
    /// trunk, which is why a raycast never detects standing inside a bush - the canopy is nowhere
    /// near that capsule.
    ///
    /// The only accurate description of the foliage is therefore the mesh itself. Each LODGroup's
    /// level-0 renderers are encapsulated into one box, and that box is the cover volume. A player
    /// inside a box is concealed, and (with 'Require full cover') a box lying across the line of
    /// sight conceals them too.
    ///
    /// Vehicle hulls are a separate case. The sight ray deliberately drops the vehicle layer
    /// (<c>CAN_SEE_RAY_NO_VEHICLE_MASK</c>) whenever either party is seated, so vanilla lets bots see
    /// straight through a tank. <c>Seat.enclosed</c> already marks "inside the hull" for armour and
    /// audio, so it is reused here to decide whether a seat conceals its occupant.
    ///
    /// Concealment only ever applies to the player. A bot that saw the player go into cover keeps
    /// them as a target and keeps firing at the last place it actually saw them, for
    /// <see cref="MemorySeconds"/> - so hiding is not an instant escape, but it does stop new bots
    /// acquiring you.
    /// </summary>
    internal static class Concealment
    {
        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<bool> RequiresCoverage;
        internal static ConfigEntry<VehicleCover> VehicleMode;
        internal static ConfigEntry<float> MemorySeconds;
        internal static ConfigEntry<bool> Diagnostic;

        /// <summary>Which kinds of vehicle seat count as cover.</summary>
        internal enum VehicleCover
        {
            Off,
            EnclosedSeats,
            AnySeat
        }

        /// <summary>One piece of foliage, as an axis-aligned box around its highest-detail mesh.</summary>
        private struct Cover
        {
            internal Vector3 Center;
            internal Vector3 Half;
        }

        private static readonly List<Cover> Covers = new List<Cover>();

        /// <summary>Bot actor index -> the last moment it genuinely saw the player.</summary>
        private static readonly Dictionary<int, float> LastSeen = new Dictionary<int, float>();

        private static int _loggedBlocks;
        private static int _loggedCovers;

        /// <summary>
        /// Rebuilds the cover boxes. Called after each vegetation sweep, because MapMagic streams
        /// chunks in over several seconds.
        /// </summary>
        internal static void RebuildCovers()
        {
            Covers.Clear();

            var groups = UnityEngine.Object.FindObjectsOfType<LODGroup>();
            for (int i = 0; i < groups.Length; i++)
            {
                var group = groups[i];
                if (group == null)
                {
                    continue;
                }

                // LOD0 is the full-detail mesh, which the vegetation sweep pins in place. Fall back
                // to whatever renderers are enabled if the group has only one level.
                var lods = group.GetLODs();
                Renderer[] renderers = null;

                if (lods != null && lods.Length > 0)
                {
                    renderers = lods[0].renderers;
                }

                if (renderers == null || renderers.Length == 0)
                {
                    renderers = group.GetComponentsInChildren<Renderer>(false);
                }

                if (renderers.Length == 0)
                {
                    continue;
                }

                bool started = false;
                var bounds = new Bounds();

                for (int r = 0; r < renderers.Length; r++)
                {
                    var renderer = renderers[r];
                    if (renderer == null)
                    {
                        continue;
                    }

                    if (!started)
                    {
                        bounds = renderer.bounds;
                        started = true;
                    }
                    else
                    {
                        bounds.Encapsulate(renderer.bounds);
                    }
                }

                if (!started || bounds.extents.sqrMagnitude <= 0.0001f)
                {
                    continue;
                }

                Covers.Add(new Cover
                {
                    Center = bounds.center,
                    Half = bounds.extents
                });

                if (Diagnostic.Value && _loggedCovers++ < 6)
                {
                    MissionGunnerPlugin.Log.LogInfo(
                        "cover '" + group.name + "' halfExtents " +
                        bounds.extents.x.ToString("0.0") + "," + bounds.extents.y.ToString("0.0") + "," +
                        bounds.extents.z.ToString("0.0"));
                }
            }

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo("concealment: tracking " + Covers.Count + " cover boxes");
            }
        }

        /// <summary>Forgets who has seen the player; call when a level loads.</summary>
        internal static void ResetSight()
        {
            LastSeen.Clear();
            _loggedBlocks = 0;
            _loggedCovers = 0;
            _loggedVehicle = 0;
            _loggedSeat = null;
        }

        /// <summary>Whether foliage or a vehicle hull hides the player from this bot's eye.</summary>
        internal static bool Hides(Actor viewer, Vector3 eye, Vector3 body)
        {
            var player = LocalPlayer.actor;
            if (player == null)
            {
                return false;
            }

            // Sitting inside a hull is cover in its own right, and needs no foliage test.
            LogSeatState(player);

            if (InConcealingVehicle(player))
            {
                LogVehicle(player);
                return true;
            }

            // The common case: the player is standing inside a bush. Test the head and the feet,
            // because at the edge of the leaves one can be inside while the other is not.
            var feet = player.Position();
            for (int i = 0; i < Covers.Count; i++)
            {
                if (Contains(Covers[i], body) || Contains(Covers[i], feet))
                {
                    return true;
                }
            }

            if (!RequiresCoverage.Value)
            {
                return false;
            }

            // Otherwise foliage may be lying across the line of sight.
            for (int i = 0; i < Covers.Count; i++)
            {
                if (SegmentHits(Covers[i], eye, body))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Whether the player is sitting somewhere a bot cannot see them. <c>Seat.enclosed</c> is the
        /// game's own "you are inside the hull" marker, already used for armour rating and muffled
        /// audio, so a tank or APC hides its occupants while an open jeep or helicopter does not.
        /// </summary>
        private static bool InConcealingVehicle(Actor player)
        {
            if (VehicleMode.Value == VehicleCover.Off || !player.IsSeated())
            {
                return false;
            }

            var seat = player.seat;
            if (seat == null)
            {
                return false;
            }

            return VehicleMode.Value == VehicleCover.AnySeat || seat.enclosed;
        }

        private static int _loggedVehicle;
        private static Seat _loggedSeat;

        /// <summary>
        /// Reports the player's seat once per seat change, so it is obvious from the log whether the
        /// game really marks a given vehicle as enclosed.
        /// </summary>
        private static void LogSeatState(Actor player)
        {
            if (!Diagnostic.Value)
            {
                return;
            }

            if (!player.IsSeated())
            {
                // Clearing this makes re-entering the same seat log again.
                _loggedSeat = null;
                return;
            }

            var seat = player.seat;
            if (seat == _loggedSeat)
            {
                return;
            }

            _loggedSeat = seat;
            MissionGunnerPlugin.Log.LogInfo(
                "player seated: enclosed=" + (seat != null && seat.enclosed) +
                " vehicle=" + (seat != null && seat.vehicle != null ? seat.vehicle.name : "?") +
                " concealing=" + InConcealingVehicle(player));
        }

        private static void LogVehicle(Actor player)
        {
            if (!Diagnostic.Value || _loggedVehicle++ >= 5)
            {
                return;
            }

            var seat = player.seat;
            MissionGunnerPlugin.Log.LogInfo(
                "vehicle hull hid the player: seat enclosed=" + (seat != null && seat.enclosed) +
                " vehicle=" + (seat != null && seat.vehicle != null ? seat.vehicle.name : "?"));
        }

        private static bool Contains(Cover cover, Vector3 point)
        {
            return Mathf.Abs(point.x - cover.Center.x) <= cover.Half.x &&
                   Mathf.Abs(point.y - cover.Center.y) <= cover.Half.y &&
                   Mathf.Abs(point.z - cover.Center.z) <= cover.Half.z;
        }

        /// <summary>Slab test: does the segment from-to pass through this box?</summary>
        private static bool SegmentHits(Cover cover, Vector3 from, Vector3 to)
        {
            float tMin = 0f;
            float tMax = 1f;

            var direction = to - from;

            if (!ClipAxis(cover.Center.x, cover.Half.x, from.x, direction.x, ref tMin, ref tMax) ||
                !ClipAxis(cover.Center.y, cover.Half.y, from.y, direction.y, ref tMin, ref tMax) ||
                !ClipAxis(cover.Center.z, cover.Half.z, from.z, direction.z, ref tMin, ref tMax))
            {
                return false;
            }

            return tMax >= tMin;
        }

        private static bool ClipAxis(float center, float half, float origin, float direction,
                                     ref float tMin, ref float tMax)
        {
            float min = center - half;
            float max = center + half;

            if (Mathf.Abs(direction) < 0.00001f)
            {
                // Parallel to this slab: only misses when the origin is outside it.
                return origin >= min && origin <= max;
            }

            float t1 = (min - origin) / direction;
            float t2 = (max - origin) / direction;
            if (t1 > t2)
            {
                float swap = t1;
                t1 = t2;
                t2 = swap;
            }

            if (t1 > tMin)
            {
                tMin = t1;
            }

            if (t2 < tMax)
            {
                tMax = t2;
            }

            return tMax >= tMin;
        }

        /// <summary>Approximate eye height, matching how the game samples actor stance.</summary>
        internal static Vector3 EyePosition(Actor actor)
        {
            float height;
            switch (actor.stance)
            {
                case Actor.Stance.Crouch:
                    height = 0.7f;
                    break;
                case Actor.Stance.Prone:
                    height = 0.2f;
                    break;
                default:
                    height = 1.4f;
                    break;
            }

            return actor.Position() + Vector3.up * height;
        }

        /// <summary>Records that a bot genuinely saw the player.</summary>
        internal static void SawPlayer(Actor viewer)
        {
            LastSeen[viewer.actorIndex] = Time.time;
        }

        /// <summary>Whether the bot saw the player recently enough to still be hunting them.</summary>
        internal static bool Remembers(Actor viewer)
        {
            float seen;
            if (!LastSeen.TryGetValue(viewer.actorIndex, out seen))
            {
                return false;
            }

            if (Time.time - seen > MemorySeconds.Value)
            {
                LastSeen.Remove(viewer.actorIndex);
                return false;
            }

            return true;
        }

        /// <summary>
        /// Keeps a bot that is hunting a now-hidden player from dropping the target. The game would
        /// otherwise abandon it once its own 8 s timer runs out, long before
        /// <see cref="MemorySeconds"/>.
        /// </summary>
        internal static void HoldTarget(Actor viewer)
        {
            var ai = viewer.controller as AiActorController;
            if (ai == null)
            {
                return;
            }

            float seen;
            if (!LastSeen.TryGetValue(viewer.actorIndex, out seen))
            {
                return;
            }

            float remaining = MemorySeconds.Value - (Time.time - seen);
            if (remaining <= 0f)
            {
                return;
            }

            // The game's field is private and is a mutable struct: read, start, write back.
            if (_keepTargetField == null)
            {
                _keepTargetField = typeof(AiActorController).GetField(
                    "keepTargetAction",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            }

            if (_keepTargetField == null)
            {
                return;
            }

            var action = (TimedAction)_keepTargetField.GetValue(ai);
            action.StartLifetime(remaining);
            _keepTargetField.SetValue(ai, action);
        }

        private static System.Reflection.FieldInfo _keepTargetField;

        internal static void LogBlocked(Actor viewer)
        {
            if (!Diagnostic.Value)
            {
                return;
            }

            _loggedBlocks++;
            if (_loggedBlocks <= 20)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "cover hid the player from a bot" +
                    (Remembers(viewer) ? " that had already spotted them" : " that had not"));
            }
        }

        private static int _converted;

        /// <summary>Counts the times vanilla could see the player and cover took that away.</summary>
        internal static void LogConverted(Actor viewer)
        {
            if (!Diagnostic.Value)
            {
                return;
            }

            _converted++;
            if (_converted <= 20)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "converted: bot could see the player but cover hid them (total " + _converted + ")");
            }
        }
    }

    /// <summary>
    /// Feature 3: bot navigation stabiliser.
    ///
    /// Ravenfield's infantry AI has four behaviours that read as "frantic" in play:
    ///
    ///   1. <c>AiActorController.Goto</c> starts a fresh A* path whenever the requested destination
    ///      is more than 2 m from the current path end. Several callers run every frame
    ///      (<c>AiTrack</c>, patrol/order code, <c>GotoCheckCachedTargetNode</c>), so a moving
    ///      target or an unreachable destination can produce a path request every frame.
    ///   2. <c>AiTrack</c> chases <c>ExtrapolateLastSeenTargetPosition(2f)</c>. That projects the
    ///      target's last velocity seconds into the future, so the destination slides even though
    ///      the bot has not seen the target for a while, and every slide is another repath.
    ///   3. <c>StrafeTarget</c> picks a random side and immediately pathfinds 2 m sideways. As soon
    ///      as its 1.4-3 s action ends it picks again, which is the close-range left-right shuffle.
    ///   4. <c>Velocity</c> points straight at the current waypoint, so movement direction snaps at
    ///      every path corner while the body turns much more slowly.
    ///
    /// This class does not replace the AI. It adds a small governor in front of those four
    /// behaviours: a per-bot path-request cooldown with a deadzone and failure backoff, a clamp on
    /// the chase lead, a pause between strafes, and a turn-rate limit on infantry movement. It also
    /// counts the problems it sees so a bad map or order can be identified from the log.
    /// </summary>
    internal static class BotNav
    {
        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<float> PathCooldown;
        internal static ConfigEntry<float> RepathDeadzone;
        internal static ConfigEntry<float> FailedPathBackoff;
        internal static ConfigEntry<float> ChaseLeadLimit;
        internal static ConfigEntry<float> StrafeCooldown;
        internal static ConfigEntry<float> TurnRate;
        internal static ConfigEntry<bool> Diagnostic;

        private const float Never = -9999f;

        private sealed class State
        {
            internal Vector3 LastDestination;
            internal float LastRequestTime = Never;
            internal float LastFailureTime = Never;
            internal Vector3 LastFailureDestination;
            internal bool HasPendingDestination;
            internal Vector3 PendingDestination;
            internal int RequestCount;
            internal float RequestWindowStart = Never;
            internal bool LoggedStorm;

            internal Vector3 SmoothedDirection;
            internal Vector3 SmoothedVelocity;
            internal int SmoothedFrame = -1;
            internal float LastVelocityTime = Never;

            internal float NextStrafeTime;
            internal bool StrafePending;

            internal Vector3 LastMoveDirection;
            internal float LastMoveTime = Never;
            internal int ReversalCount;
            internal float ReversalWindowStart = Never;
            internal bool LoggedReversal;

            internal float StuckCheckTime = Never;
            internal Vector3 StuckCheckPosition;
            internal bool LoggedStuck;

            internal float AllowImmediateUntil;
        }

        private static readonly Dictionary<int, State> States = new Dictionary<int, State>();

        private static FieldInfo _lastSeenField;
        private static FieldInfo _lastSeenVelocityField;
        private static FieldInfo _lastSeenTimeField;
        private static FieldInfo _strafeActionField;
        private static int _loggedStorms;
        private static int _loggedFailures;
        private static int _loggedReversals;
        private static int _loggedStuck;

        internal static void Reset()
        {
            States.Clear();
            _loggedStorms = 0;
            _loggedFailures = 0;
            _loggedReversals = 0;
            _loggedStuck = 0;
        }

        internal static void OnSpawn(AiActorController bot)
        {
            if (bot == null)
            {
                return;
            }

            States.Remove(Key(bot));
        }

        internal static void OnPathCancelled(AiActorController bot)
        {
            if (bot == null || !Enabled.Value)
            {
                return;
            }

            // CancelPath is normally followed immediately by a new Goto (stuck recovery, cover
            // change, vehicle entry). Do not make that new order wait for the cooldown.
            GetState(bot).AllowImmediateUntil = Time.time + 0.15f;
        }

        /// <summary>
        /// Called from the private <c>Goto(GotoRequest, bool)</c> overload, which every public Goto
        /// path ends up in. Returning false prevents the A* request before it is started.
        /// </summary>
        internal static bool ShouldAllowPathRequest(AiActorController bot, Vector3 destination,
                                                    bool isMovementOverride)
        {
            if (!Enabled.Value || isMovementOverride || bot == null || bot.actor == null)
            {
                return true;
            }

            // Moving to a cover point is a one-shot order: EnterCover sets the cover and only
            // calls Goto once, so dropping that request would leave the bot standing in the open
            // while believing it is in temporary cover.
            if (bot.IsMovingToCover())
            {
                return true;
            }

            Squad squad = bot.GetSquad();
            if (squad != null)
            {
                // Passenger pickup and player move orders are also issued once. They must not be
                // swallowed by the governor, or the whole squad silently stays put.
                if (squad.pickingUpPassengers || bot.isCompletingPlayerMoveOrder)
                {
                    return true;
                }

                // Repair is issued once per order; only bypass while still travelling to the
                // vehicle, not after the bot has arrived.
                if (squad.order != null && squad.order.type == Order.OrderType.Repair &&
                    bot.targetRepairVehicle != null && !bot.IsRepairing())
                {
                    return true;
                }
            }

            var state = GetState(bot);
            float now = Time.time;

            if (now <= state.AllowImmediateUntil)
            {
                state.AllowImmediateUntil = 0f;
                return true;
            }

            // A failed path is the worst case: unreachable patrol points and failed chase
            // destinations are retried every frame otherwise. Back off for a moment.
            if (now - state.LastFailureTime < FailedPathBackoff.Value)
            {
                return false;
            }

            float deadzone = RepathDeadzone.Value;
            float deltaSqr = (destination - state.LastDestination).sqrMagnitude;

            // A genuinely different order is allowed through immediately, so responding to a new
            // objective does not feel laggy.
            float urgent = deadzone * 4f;
            if (deltaSqr > urgent * urgent)
            {
                return true;
            }

            return now - state.LastRequestTime >= PathCooldown.Value;
        }

        internal static void SetPendingDestination(AiActorController bot, Vector3 destination)
        {
            if (!Enabled.Value || bot == null)
            {
                return;
            }

            var state = GetState(bot);
            state.PendingDestination = destination;
            state.HasPendingDestination = true;
        }

        /// <summary>
        /// Returns the destination the prefix settled on (it may have clamped the chase lead) and
        /// clears it, so a request that never started a path cannot leak into the next one.
        /// </summary>
        internal static Vector3 TakePendingDestination(AiActorController bot, Vector3 fallback)
        {
            if (!Enabled.Value || bot == null)
            {
                return fallback;
            }

            var state = GetState(bot);
            if (!state.HasPendingDestination)
            {
                return fallback;
            }

            state.HasPendingDestination = false;
            return state.PendingDestination;
        }

        internal static void CommitPathRequest(AiActorController bot, Vector3 destination)
        {
            if (!Enabled.Value || bot == null)
            {
                return;
            }

            var state = GetState(bot);
            float now = Time.time;

            state.LastDestination = destination;
            state.LastRequestTime = now;

            if (now - state.RequestWindowStart > 1f)
            {
                state.RequestWindowStart = now;
                state.RequestCount = 0;
                state.LoggedStorm = false;
            }

            state.RequestCount++;

            if (Diagnostic.Value && state.RequestCount >= 6 && !state.LoggedStorm)
            {
                state.LoggedStorm = true;
                if (_loggedStorms++ < 20)
                {
                    MissionGunnerPlugin.Log.LogInfo(
                        "bot nav: actor " + ActorKey(bot) + " started " + state.RequestCount +
                        " paths in one second (destination " + Format(destination) + ")");
                }
            }
        }

        internal static void NotePathResult(AiActorController bot, Path path)
        {
            if (!Enabled.Value || bot == null || path == null)
            {
                return;
            }

            var state = GetState(bot);

            if (!path.error)
            {
                state.LastFailureTime = Never;
                return;
            }

            state.LastFailureTime = Time.time;
            state.LastFailureDestination = bot.lastGotoRequest.destination;

            if (Diagnostic.Value && _loggedFailures++ < 20)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "bot nav: actor " + ActorKey(bot) + " path failed to " +
                    Format(state.LastFailureDestination) + "; waiting " +
                    FailedPathBackoff.Value.ToString("0.0") + "s before retrying");
            }
        }

        /// <summary>
        /// Clamps how far a bot may project a target it cannot see. Vanilla asks for a two-second
        /// extrapolation on top of the time already elapsed, so the point can run far ahead of the
        /// last real sighting and pull the bot away from where the player actually went.
        /// </summary>
        internal static void ClampChaseDestination(AiActorController bot, ref Vector3 destination)
        {
            if (!Enabled.Value || bot == null || bot.actor == null)
            {
                return;
            }

            float limit = ChaseLeadLimit.Value;
            if (limit < 0f)
            {
                return;
            }

            Vector3 lastSeen = LastSeenPosition(bot);
            Vector3 delta = destination - lastSeen;

            if (limit <= 0f)
            {
                destination = lastSeen;
                return;
            }

            if (delta.sqrMagnitude > limit * limit)
            {
                destination = lastSeen + delta.normalized * limit;
            }
        }

        /// <summary>
        /// Fallback for the chase clamp: <c>ExtrapolateLastSeenTargetPosition</c> is small enough
        /// that Mono may inline it into the AiTrack coroutine, in which case patching the method
        /// alone does nothing. This recognises the resulting Goto request by matching it against
        /// the same extrapolated point and clamps the destination before the path is started.
        /// </summary>
        internal static void ClampChaseRequest(AiActorController bot, ref Vector3 destination)
        {
            if (!Enabled.Value || bot == null || bot.actor == null || bot.target == null)
            {
                return;
            }

            if (!bot.HasSpottedTarget())
            {
                return;
            }

            // AiTrack only chases on foot; a seated bot's destination belongs to its vehicle AI.
            if (bot.actor.IsSeated())
            {
                return;
            }

            float limit = ChaseLeadLimit.Value;
            if (limit < 0f)
            {
                return;
            }

            Vector3 lastSeen = LastSeenPosition(bot);
            float deltaFromSight = (destination - lastSeen).sqrMagnitude;

            // A destination already inside the allowed lead cannot need clamping. This avoids the
            // extra field reads for ordinary orders while still checking real chase requests.
            float allowed = limit + 2f;
            if (deltaFromSight <= allowed * allowed)
            {
                return;
            }

            Vector3 lastVelocity = LastSeenVelocity(bot);
            float elapsed = Time.time - LastSeenTime(bot) + 2f;
            if (elapsed < 0f)
            {
                elapsed = 0f;
            }

            Vector3 predicted = lastSeen + lastVelocity * elapsed;
            Vector3 match = destination - predicted;

            // Only touch requests that are actually the AiTrack chase request. A normal order can
            // be anywhere, but this one lands on the extrapolated last-seen point.
            if (match.sqrMagnitude > 4f)
            {
                return;
            }

            if (limit <= 0f)
            {
                destination = lastSeen;
                return;
            }

            Vector3 lead = predicted - lastSeen;
            if (lead.sqrMagnitude > limit * limit)
            {
                destination = lastSeen + lead.normalized * limit;
            }
        }

        /// <summary>Pauses combat strafing after each strafe so bots stop shuffling every 1.4 s.</summary>
        internal static bool ShouldStrafe(AiActorController bot)
        {
            if (!Enabled.Value || StrafeCooldown.Value <= 0f || bot == null)
            {
                return true;
            }

            var state = GetState(bot);
            float now = Time.time;

            if (now < state.NextStrafeTime)
            {
                state.StrafePending = false;
                return false;
            }

            state.StrafePending = true;
            return true;
        }

        /// <summary>
        /// Runs after a strafe actually starts. The pause is measured from the end of the vanilla
        /// strafe action, not from its start - a fixed delay from the start would expire while the
        /// 1.4-3 s strafe is still running and add no pause at all.
        /// </summary>
        internal static void NoteStrafeStarted(AiActorController bot)
        {
            if (!Enabled.Value || StrafeCooldown.Value <= 0f || bot == null)
            {
                return;
            }

            var state = GetState(bot);
            if (!state.StrafePending)
            {
                return;
            }

            state.StrafePending = false;

            float remaining = 0f;

            if (_strafeActionField == null)
            {
                _strafeActionField = typeof(AiActorController).GetField(
                    "strafeAction",
                    BindingFlags.Instance | BindingFlags.NonPublic);
            }

            if (_strafeActionField != null)
            {
                object boxed = _strafeActionField.GetValue(bot);
                if (boxed is TimedAction)
                {
                    remaining = ((TimedAction)boxed).Remaining();
                }
            }

            if (remaining < 0f)
            {
                remaining = 0f;
            }

            state.NextStrafeTime = Time.time + remaining +
                                   StrafeCooldown.Value * UnityEngine.Random.Range(0.85f, 1.2f);
        }

        /// <summary>
        /// Limits how fast an infantry bot's movement direction can change. The actor body already
        /// turns slowly, so without this the legs slide sideways whenever a waypoint flips.
        /// </summary>
        internal static Vector3 SmoothVelocity(AiActorController bot, Vector3 velocity)
        {
            if (!Enabled.Value || TurnRate.Value <= 0f || bot == null || bot.actor == null)
            {
                return velocity;
            }

            var state = GetState(bot);

            if (velocity.sqrMagnitude < 0.0001f)
            {
                state.SmoothedDirection = Vector3.zero;
                state.SmoothedFrame = -1;
                return velocity;
            }

            // Vehicles, scripted paths, ladders, parachutes and ragdolls each have their own
            // movement rules. Only ordinary infantry walking is smoothed.
            if (bot.actor.IsSeated() || bot.actor.IsSwimming() || bot.actor.IsOnLadder() ||
                bot.actor.parachuteDeployed || bot.actor.fallenOver || bot.actor.dead ||
                bot.IsFollowingScriptedPath())
            {
                return velocity;
            }

            // Actor.Update and several AI checks can ask for Velocity in the same frame. Filter
            // once per frame, then hand back the same answer.
            if (state.SmoothedFrame == Time.frameCount)
            {
                return state.SmoothedVelocity;
            }

            float now = Time.time;
            Vector3 desired = velocity.normalized;

            if (state.SmoothedDirection.sqrMagnitude < 0.0001f ||
                now - state.LastVelocityTime > 0.35f)
            {
                state.SmoothedDirection = desired;
            }
            else
            {
                float dt = Mathf.Min(Time.deltaTime, 0.1f);
                float maxRadians = TurnRate.Value * Mathf.Deg2Rad * dt;
                state.SmoothedDirection =
                    Vector3.RotateTowards(state.SmoothedDirection, desired, maxRadians, 0f);
            }

            state.LastVelocityTime = now;
            state.SmoothedFrame = Time.frameCount;
            state.SmoothedVelocity = state.SmoothedDirection * velocity.magnitude;

            if (Diagnostic.Value)
            {
                TrackDiagnostics(bot, state, desired, now);
            }

            return state.SmoothedVelocity;
        }

        private static void TrackDiagnostics(AiActorController bot, State state, Vector3 desired,
                                             float now)
        {
            // A bot whose desired heading flips repeatedly in a short window is the visual
            // signature of a destination that keeps changing under it.
            if (state.LastMoveTime != Never && now - state.LastMoveTime < 0.35f &&
                state.LastMoveDirection.sqrMagnitude > 0.1f)
            {
                if (Vector3.Dot(state.LastMoveDirection, desired) < -0.5f)
                {
                    if (now - state.ReversalWindowStart > 2f)
                    {
                        state.ReversalWindowStart = now;
                        state.ReversalCount = 0;
                        state.LoggedReversal = false;
                    }

                    state.ReversalCount++;

                    if (state.ReversalCount >= 4 && !state.LoggedReversal)
                    {
                        state.LoggedReversal = true;
                        if (_loggedReversals++ < 20)
                        {
                            MissionGunnerPlugin.Log.LogInfo(
                                "bot nav: actor " + ActorKey(bot) + " reversed heading " +
                                state.ReversalCount + " times in two seconds");
                        }
                    }
                }
            }

            state.LastMoveDirection = desired;
            state.LastMoveTime = now;

            // Stuck detection: it has a path and wants to move, but its position barely changes.
            if (state.StuckCheckTime == Never)
            {
                state.StuckCheckTime = now;
                state.StuckCheckPosition = bot.actor.Position();
                return;
            }

            if (now - state.StuckCheckTime < 1.5f)
            {
                return;
            }

            Vector3 moved = bot.actor.Position() - state.StuckCheckPosition;
            moved.y = 0f;

            if (bot.HasPath() && desired.sqrMagnitude > 0.1f && moved.magnitude < 0.4f &&
                !state.LoggedStuck)
            {
                state.LoggedStuck = true;
                if (_loggedStuck++ < 20)
                {
                    MissionGunnerPlugin.Log.LogInfo(
                        "bot nav: actor " + ActorKey(bot) + " is stuck on a path (moved " +
                        moved.magnitude.ToString("0.00") + "m in 1.5s)");
                }
            }
            else if (moved.magnitude > 1f)
            {
                state.LoggedStuck = false;
            }

            state.StuckCheckTime = now;
            state.StuckCheckPosition = bot.actor.Position();
        }

        private static State GetState(AiActorController bot)
        {
            int key = Key(bot);

            State state;
            if (!States.TryGetValue(key, out state))
            {
                state = new State();
                States[key] = state;
            }

            return state;
        }

        private static int Key(AiActorController bot)
        {
            if (bot.actor != null && bot.actor.actorIndex >= 0)
            {
                return bot.actor.actorIndex;
            }

            return bot.GetInstanceID();
        }

        private static int ActorKey(AiActorController bot)
        {
            if (bot.actor != null)
            {
                return bot.actor.actorIndex;
            }

            return -1;
        }

        private static Vector3 LastSeenPosition(AiActorController bot)
        {
            if (_lastSeenField == null)
            {
                _lastSeenField = typeof(AiActorController).GetField(
                    "lastSeenTargetPosition",
                    BindingFlags.Instance | BindingFlags.NonPublic);
            }

            if (_lastSeenField == null)
            {
                return bot.actor.Position();
            }

            return (Vector3)_lastSeenField.GetValue(bot);
        }

        private static Vector3 LastSeenVelocity(AiActorController bot)
        {
            if (_lastSeenVelocityField == null)
            {
                _lastSeenVelocityField = typeof(AiActorController).GetField(
                    "lastSeenTargetVelocity",
                    BindingFlags.Instance | BindingFlags.NonPublic);
            }

            if (_lastSeenVelocityField == null)
            {
                return Vector3.zero;
            }

            return (Vector3)_lastSeenVelocityField.GetValue(bot);
        }

        private static float LastSeenTime(AiActorController bot)
        {
            if (_lastSeenTimeField == null)
            {
                _lastSeenTimeField = typeof(AiActorController).GetField(
                    "lastSeenTargetTimestamp",
                    BindingFlags.Instance | BindingFlags.NonPublic);
            }

            if (_lastSeenTimeField == null)
            {
                return Time.time;
            }

            return (float)_lastSeenTimeField.GetValue(bot);
        }

        private static string Format(Vector3 position)
        {
            return position.x.ToString("0") + "," + position.y.ToString("0") + "," +
                   position.z.ToString("0");
        }
    }

    /// <summary>
    /// Feature 4: stop bots walking the same line every time.
    ///
    /// The A* funnel modifier only emits the *corners* of a path. Across open ground that is a
    /// two-point list - start and destination - so the path is a perfectly straight line. Nothing
    /// in the route depends on which bot is walking it, so a squad marches in one column, and a
    /// bot that dies and respawns onto the same order retraces the identical line, again and again.
    ///
    /// This reshapes the finished path instead of second-guessing A*: long segments are subdivided
    /// and the new points are pushed sideways along a smooth curve. Every bot gets a stable
    /// "walking style" - a preferred side and a bow amount - derived from its actor index and how
    /// many times that slot has respawned. The result is stable for one life (a bot does not
    /// wobble between repaths to the same place) but different for every bot and every respawn.
    ///
    /// Every displaced point is checked against the infantry navmesh before it is used, so a bend
    /// that would put a bot over a ledge or into a wall is dropped rather than followed. Link
    /// nodes (ladders, jumps) are never moved, and the first and last waypoints stay exact so the
    /// bot still starts where it stands and still arrives on its cover point or vehicle.
    /// </summary>
    internal static class RouteVariety
    {
        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<float> BowDistance;
        internal static ConfigEntry<float> SideBias;
        internal static ConfigEntry<float> WaypointSpacing;
        internal static ConfigEntry<bool> Diagnostic;

        /// <summary>Below this path length a bend is pointless and only risks clipping cover.</summary>
        private const float MinimumLength = 10f;

        /// <summary>A displaced point further than this from the navmesh is rejected.</summary>
        private const float NavmeshTolerance = 0.6f;

        private const int MaxInsertedPoints = 32;

        private struct Style
        {
            internal float Phase;
            internal float Bias;
            internal float Amplitude;
        }

        /// <summary>Actor index -> walking style for the current life.</summary>
        private static readonly Dictionary<int, Style> Styles = new Dictionary<int, Style>();

        /// <summary>Actor index -> how many times that slot has spawned this level.</summary>
        private static readonly Dictionary<int, int> Lifetimes = new Dictionary<int, int>();

        private static readonly List<Vector3> Rebuilt = new List<Vector3>(64);
        private static readonly List<bool> RebuiltLinks = new List<bool>(64);
        private static readonly List<float> ArcLengths = new List<float>(64);

        private static FieldInfo _waypointField;
        private static FieldInfo _laddersField;
        private static NNConstraint _navmeshConstraint;
        private static int _reshaped;
        private static int _rejected;
        private static int _logged;

        internal static void Reset()
        {
            Styles.Clear();
            Lifetimes.Clear();
            _reshaped = 0;
            _rejected = 0;
            _logged = 0;
        }

        /// <summary>
        /// Actor indices are reused by respawns, so bump the lifetime counter and drop the cached
        /// style. The next path this slot computes gets a fresh walking style.
        /// </summary>
        internal static void OnSpawn(AiActorController bot)
        {
            if (bot == null)
            {
                return;
            }

            int key = Key(bot);

            int lifetime;
            Lifetimes.TryGetValue(key, out lifetime);
            Lifetimes[key] = lifetime + 1;

            Styles.Remove(key);
        }

        /// <summary>
        /// Rebuilds <paramref name="path"/> in place as a smoothly bent version of itself. Called
        /// after the game has accepted a path, so the list is the one the bot will follow.
        /// </summary>
        internal static void Reshape(AiActorController bot, Path path)
        {
            if (!Enabled.Value || bot == null || bot.actor == null || path == null)
            {
                return;
            }

            if (path.error)
            {
                return;
            }

            var list = bot.vectorPath;

            // OnPathComplete returns early when its own verify callback rejects the path, leaving
            // the previous path in place. Reshaping that stale list would corrupt a path the bot is
            // already following, so only touch the list the game just assigned.
            if (list == null || !ReferenceEquals(list, path.vectorPath))
            {
                return;
            }

            if (list.Count < 2)
            {
                return;
            }

            var actor = bot.actor;

            // Vehicles, ladders, water and parachutes each constrain movement in ways a lateral
            // offset would fight with.
            if (actor.IsSeated() || actor.IsSwimming() || actor.IsOnLadder() ||
                actor.parachuteDeployed || actor.dead || bot.IsFollowingScriptedPath())
            {
                return;
            }

            // Ladder sections record their entry waypoint by index. Inserting points would make
            // those indices point at the wrong place, so leave any path that uses a ladder alone.
            if (HasLadders(bot))
            {
                return;
            }

            var style = GetStyle(bot);

            if (style.Amplitude <= 0f && style.Bias == 0f)
            {
                return;
            }

            if (!BuildArcLengths(list))
            {
                return;
            }

            float total = ArcLengths[ArcLengths.Count - 1];
            if (total < MinimumLength)
            {
                return;
            }

            // A short hop gets a single gentle bow; a long advance gets a slow undulation. Tying
            // this to length keeps the shape looking like a route choice rather than a swerve.
            float waves = Mathf.Clamp(total / 120f, 0.5f, 2f);

            var originalLinks = bot.isLinkNode;
            int count = list.Count;

            Rebuilt.Clear();
            RebuiltLinks.Clear();

            // Where each original waypoint ends up after insertion, so the bot's current waypoint
            // index can be remapped instead of pointing at a different corner.
            var newIndex = new int[count];

            int inserted = 0;
            bool changed = false;

            for (int i = 0; i < count; i++)
            {
                bool isLink = originalLinks != null && i < originalLinks.Length && originalLinks[i];
                bool isEndpoint = i == 0 || i == count - 1;

                newIndex[i] = Rebuilt.Count;

                Vector3 point = list[i];

                if (!isLink && !isEndpoint)
                {
                    Vector3 bent = Bend(bot, point, i, style, total, waves);

                    if ((bent - point).sqrMagnitude > 0.0001f)
                    {
                        changed = true;
                    }

                    point = bent;
                }

                Rebuilt.Add(point);
                RebuiltLinks.Add(isLink);

                if (i == count - 1)
                {
                    break;
                }

                // Never subdivide into or out of a link: the ladder/jump point must stay a single
                // waypoint or the traversal logic stops matching it.
                if (isLink)
                {
                    continue;
                }

                if (originalLinks != null && i + 1 < originalLinks.Length && originalLinks[i + 1])
                {
                    continue;
                }

                if (inserted >= MaxInsertedPoints)
                {
                    continue;
                }

                Vector3 from = list[i];
                Vector3 to = list[i + 1];

                float segment = (to - from).ToGround().magnitude;
                if (segment < WaypointSpacing.Value)
                {
                    continue;
                }

                int steps = Mathf.Clamp(Mathf.RoundToInt(segment / WaypointSpacing.Value) - 1, 1, 24);

                for (int k = 1; k <= steps && inserted < MaxInsertedPoints; k++)
                {
                    float local = k / (float)(steps + 1);
                    Vector3 mid = Vector3.Lerp(from, to, local);
                    Vector3 tangent = (to - from).ToGround().normalized;

                    Rebuilt.Add(BendAlong(bot, mid, tangent, ArcLengths[i] + segment * local,
                                          total, style, waves, 1f));
                    RebuiltLinks.Add(false);
                    inserted++;
                    changed = true;
                }
            }

            if (!changed)
            {
                return;
            }

            list.Clear();
            list.AddRange(Rebuilt);

            var links = new bool[list.Count];
            for (int i = 0; i < links.Length; i++)
            {
                links[i] = i < RebuiltLinks.Count && RebuiltLinks[i];
            }

            bot.isLinkNode = links;

            RemapWaypoint(bot, newIndex, list);

            _reshaped++;

            if (Diagnostic.Value && _logged++ < 20)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "route variety: actor " + ActorKey(bot) + " path of " +
                    total.ToString("0") + "m rebuilt with " + inserted + " inserted waypoints, " +
                    "bow " + style.Amplitude.ToString("0.0") + "m bias " +
                    style.Bias.ToString("0.0") + "m");
            }
        }

        /// <summary>
        /// Whether this path contains a ladder section. Ladder sections store their entry point as
        /// an index into the waypoint list, which inserting points would invalidate.
        /// </summary>
        private static bool HasLadders(AiActorController bot)
        {
            if (_laddersField == null)
            {
                _laddersField = typeof(AiActorController).GetField(
                    "laddersInPath", BindingFlags.Instance | BindingFlags.NonPublic);
            }

            if (_laddersField == null)
            {
                return false;
            }

            var ladders = _laddersField.GetValue(bot) as System.Collections.IList;
            return ladders != null && ladders.Count > 0;
        }

        private static bool BuildArcLengths(List<Vector3> list)        {
            ArcLengths.Clear();
            ArcLengths.Add(0f);

            float total = 0f;

            for (int i = 1; i < list.Count; i++)
            {
                total += (list[i] - list[i - 1]).ToGround().magnitude;
                ArcLengths.Add(total);
            }

            return total > 0f;
        }

        private static Vector3 Bend(AiActorController bot, Vector3 point, int index, Style style,
                                    float total, float waves)
        {
            var list = bot.vectorPath;

            Vector3 previous = list[Mathf.Max(0, index - 1)];
            Vector3 next = list[Mathf.Min(list.Count - 1, index + 1)];
            Vector3 tangent = (next - previous).ToGround();

            if (tangent.sqrMagnitude < 0.0001f)
            {
                return point;
            }

            // Ease the bend out at sharp corners so it cannot cut through the obstacle the corner
            // was routed around. A straight run scores 1 and keeps the full bend.
            Vector3 incoming = (point - previous).ToGround().normalized;
            Vector3 outgoing = (next - point).ToGround().normalized;
            float corner = Mathf.Clamp01((Vector3.Dot(incoming, outgoing) + 1f) * 0.5f);

            return BendAlong(bot, point, tangent.normalized, ArcLengths[index], total, style,
                             waves, corner);
        }

        private static Vector3 BendAlong(AiActorController bot, Vector3 point, Vector3 tangent,
                                         float distance, float total, Style style, float waves,
                                         float scale)
        {
            if (scale <= 0.0001f || tangent.sqrMagnitude < 0.0001f)
            {
                return point;
            }

            float t = Mathf.Clamp01(distance / total);

            // Zero at both ends so the bot starts where it stands and still reaches the exact
            // destination (cover point, vehicle seat, capture node).
            float taper = Mathf.Sin(Mathf.PI * t);
            if (taper <= 0.0001f)
            {
                return point;
            }

            float wave = Mathf.Sin(2f * Mathf.PI * waves * t + style.Phase);
            float amount = taper * scale * (style.Bias + style.Amplitude * wave);

            if (Mathf.Abs(amount) < 0.05f)
            {
                return point;
            }

            var sideways = new Vector3(-tangent.z, 0f, tangent.x);

            Vector3 candidate = point + sideways * amount;

            if (IsOnNavmesh(candidate))
            {
                return candidate;
            }

            // Too close to an edge: try half the bend before giving up entirely.
            candidate = point + sideways * (amount * 0.5f);

            if (IsOnNavmesh(candidate))
            {
                return candidate;
            }

            _rejected++;

            if (Diagnostic.Value && _rejected <= 20)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "route variety: actor " + ActorKey(bot) +
                    " bend rejected - it left the navmesh, using the A* point");
            }

            return point;
        }

        /// <summary>
        /// Whether a displaced point is still close enough to walkable infantry navmesh. Without
        /// this a bend could place a waypoint over a cliff edge, and Actor's ground projection
        /// would then drop the bot.
        /// </summary>
        private static bool IsOnNavmesh(Vector3 point)
        {
            var astar = AstarPath.active;
            if (astar == null)
            {
                // Nothing to validate against; the bend is at most a few metres and the original
                // point it replaces was already on the mesh.
                return true;
            }

            var constraint = _navmeshConstraint;
            if (constraint == null)
            {
                constraint = NNConstraint.Default;
                _navmeshConstraint = constraint;
            }

            int mask = PathfindingManager.infantryGraphMask;
            constraint.graphMask = mask != 0 ? mask : -1;

            NNInfo info = astar.GetNearest(point, constraint);

            if (info.node == null)
            {
                return false;
            }

            return (info.position - point).sqrMagnitude <= NavmeshTolerance * NavmeshTolerance;
        }

        /// <summary>
        /// Keeps the bot's current waypoint pointing at the same corner it was on before the list
        /// was rebuilt. Insertions only ever land after the current index, but remapping is cheap
        /// and removes the whole class of "skipped a corner" bugs.
        /// </summary>
        private static void RemapWaypoint(AiActorController bot, int[] newIndex, List<Vector3> list)
        {
            int current = GetWaypoint(bot);

            if (current < 0 || current >= newIndex.Length)
            {
                return;
            }

            int remapped = Mathf.Clamp(newIndex[current], 0, list.Count - 1);

            SetWaypoint(bot, remapped);
            bot.currentWaypoint = list[remapped];

            int future = Mathf.Clamp(remapped + 1, 0, list.Count - 1);
            bot.futureWaypoint = list[future];
        }

        private static int GetWaypoint(AiActorController bot)
        {
            if (_waypointField == null)
            {
                _waypointField = typeof(AiActorController).GetField(
                    "waypoint", BindingFlags.Instance | BindingFlags.NonPublic);
            }

            if (_waypointField == null)
            {
                return -1;
            }

            return (int)_waypointField.GetValue(bot);
        }

        private static void SetWaypoint(AiActorController bot, int waypoint)
        {
            if (_waypointField != null)
            {
                _waypointField.SetValue(bot, waypoint);
            }
        }

        private static Style GetStyle(AiActorController bot)
        {
            int key = Key(bot);

            Style style;
            if (Styles.TryGetValue(key, out style))
            {
                return style;
            }

            int lifetime;
            Lifetimes.TryGetValue(key, out lifetime);

            // Deterministic per bot per life: stable while it is alive, different after it dies,
            // and different from every other bot alive at the same time.
            int seed = unchecked(key * 73856093 ^ (lifetime + 1) * 19349663);
            var random = new System.Random(seed);

            float bow = BowDistance.Value;

            style = new Style
            {
                Phase = (float)random.NextDouble() * Mathf.PI * 2f,
                Bias = ((float)random.NextDouble() * 2f - 1f) * SideBias.Value,
                Amplitude = bow * (0.6f + 0.4f * (float)random.NextDouble())
            };

            Styles[key] = style;
            return style;
        }

        private static int Key(AiActorController bot)
        {
            if (bot.actor != null && bot.actor.actorIndex >= 0)
            {
                return bot.actor.actorIndex;
            }

            return bot.GetInstanceID();
        }

        private static int ActorKey(AiActorController bot)
        {
            return bot.actor != null ? bot.actor.actorIndex : -1;
        }
    }

    /// <summary>
    /// Feature 5: a crouched or prone actor goes back into that stance after being ragdolled.
    ///
    /// Losing balance ragdolls the actor, and nothing in the get-up path remembers the stance it
    /// fell in:
    ///
    ///   * <c>FpsActorController.StartRagdoll</c> calls <c>crouchInput.Reset()</c> and
    ///     <c>proneInput.Reset()</c>. Crouch is a toggle by default, so the toggle is cleared and
    ///     the player stands up the moment the get-up animation ends.
    ///   * <c>AiActorController.UpdateStance</c> re-derives the wanted stance from scratch every
    ///     frame. A bot that was prone because it had no path and a target in sight stands up as
    ///     soon as the ragdoll disturbs that condition.
    ///
    /// <c>Actor.stance</c> itself survives the ragdoll: <c>Actor.UpdateMovement</c> is the only
    /// place that changes it, and <c>Actor.Update</c> skips that call while <c>fallenOver</c>. So
    /// the stance read when the get-up finishes is the stance the actor fell in, and putting it
    /// back there is enough. The player's toggle is restored as well, or the next UpdateMovement
    /// would ask for Stand again immediately. Bots get the stance pinned for a short window so
    /// their own stance logic cannot undo it on the next frame; after that normal AI behaviour
    /// takes over.
    /// </summary>
    internal static class RagdollStance
    {
        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<float> HoldSeconds;
        internal static ConfigEntry<bool> Diagnostic;

        /// <summary>A stance a bot must stay in until a moment in time.</summary>
        private sealed class Hold
        {
            internal Actor.Stance Stance;
            internal float Until;
        }

        /// <summary>Actor index -> stance the bot was restored into, and until when.</summary>
        private static readonly Dictionary<int, Hold> Holds = new Dictionary<int, Hold>();

        private static FieldInfo _crouchInputField;
        private static FieldInfo _proneInputField;
        private static int _restored;

        internal static void Reset()
        {
            Holds.Clear();
            _restored = 0;
        }

        /// <summary>
        /// Runs after the get-up animation has finished and <c>fallenOver</c> has been cleared.
        /// </summary>
        internal static void OnFinishedGettingUp(Actor actor)
        {
            if (!Enabled.Value || actor == null || actor.dead)
            {
                return;
            }

            var stance = actor.stance;

            if (stance != Actor.Stance.Crouch && stance != Actor.Stance.Prone)
            {
                return;
            }

            // The water and parachute paths force a standing stance right after getting up, and a
            // seated actor cannot crouch at all. Do not fight any of them.
            if (actor.immersedInWater || actor.parachuteDeployed || actor.IsSeated())
            {
                return;
            }

            actor.ForceStance(stance);

            // UpdateMovement normally keeps these in sync; set them now so the very first animated
            // frame after the get-up is already in the right stance.
            actor.animator.SetBool(Actor.ANIM_PAR_CROUCHED, stance == Actor.Stance.Crouch);
            actor.animator.SetBool(Actor.ANIM_PAR_PRONE, stance == Actor.Stance.Prone);

            if (actor.aiControlled)
            {
                if (HoldSeconds.Value > 0f)
                {
                    Holds[Key(actor)] = new Hold
                    {
                        Stance = stance,
                        Until = Time.time + HoldSeconds.Value
                    };
                }
            }
            else
            {
                RestoreToggle(actor, stance);
            }

            _restored++;

            if (Diagnostic.Value && _restored <= 20)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "ragdoll stance: actor " + actor.actorIndex + " got up back into " + stance);
            }
        }

        /// <summary>
        /// The stance a bot must be forced into right now, if it is still inside its post-ragdoll
        /// hold window. Returns false when the bot is free to choose its own stance again.
        /// </summary>
        internal static bool TryGetHeldStance(AiActorController bot, out Actor.Stance stance)
        {
            stance = Actor.Stance.Stand;

            if (!Enabled.Value || Holds.Count == 0 || bot == null || bot.actor == null)
            {
                return false;
            }

            int key = Key(bot.actor);

            Hold hold;
            if (!Holds.TryGetValue(key, out hold))
            {
                return false;
            }

            // A bot that died, was knocked over again, or moved into water, a parachute or a seat
            // must not keep the old stance: all of those force standing and the seat speed cap
            // would apply a crouch/prone limit to a vehicle.
            if (Time.time >= hold.Until || bot.actor.dead || bot.actor.fallenOver ||
                bot.actor.IsSeated() || bot.actor.immersedInWater || bot.actor.parachuteDeployed)
            {
                Holds.Remove(key);
                return false;
            }

            stance = hold.Stance;
            return true;
        }

        /// <summary>Drops any hold for this actor slot, which respawns reuse.</summary>
        internal static void OnSpawn(Actor actor)
        {
            if (actor != null)
            {
                Holds.Remove(Key(actor));
            }
        }

        /// <summary>
        /// Puts the player's crouch/prone toggle back. Without this the stance would be restored
        /// for one frame and then UpdateMovement would ask for Stand, because StartRagdoll cleared
        /// the toggle. Hold-mode crouch reads the real key, so the toggle value is ignored there.
        /// </summary>
        private static void RestoreToggle(Actor actor, Actor.Stance stance)
        {
            var fps = actor.controller as FpsActorController;
            if (fps == null)
            {
                return;
            }

            if (stance == Actor.Stance.Crouch)
            {
                SetUseToggle(fps, ref _crouchInputField, "crouchInput");
            }
            else
            {
                SetUseToggle(fps, ref _proneInputField, "proneInput");
            }
        }

        private static void SetUseToggle(FpsActorController fps, ref FieldInfo field, string name)
        {
            if (field == null)
            {
                field = typeof(FpsActorController).GetField(
                    name, BindingFlags.Instance | BindingFlags.NonPublic);
            }

            if (field == null)
            {
                return;
            }

            // PlayerActionInput is a struct, so reflection hands back a boxed copy: change it and
            // write the copy back.
            object boxed = field.GetValue(fps);
            if (!(boxed is PlayerActionInput))
            {
                return;
            }

            var input = (PlayerActionInput)boxed;
            input.useToggle = true;
            field.SetValue(fps, input);
        }

        private static int Key(Actor actor)
        {
            if (actor != null && actor.actorIndex >= 0)
            {
                return actor.actorIndex;
            }

            return actor != null ? actor.GetInstanceID() : 0;
        }
    }

        /// <summary>Harmony entry points.</summary>
        internal static class Patches
        {
            // Options.Apply(bool isLevelStart): the game scales grass distance and density down here,
            // which also runs on every options change and on level start.
            [HarmonyPatch(typeof(Options), "Apply")]
            private static class OptionsApplyPatch
            {
                private static void Postfix()
                {
                    if (!EnableFullVegetationRender.Value)
                    {
                        return;
                    }

                    TerrainApplier.ApplyAll(true);
                }
            }

            // MapMagic.Chunk.SetSettings: MapMagic writes its own tree distances into each chunk.
            [HarmonyPatch(typeof(Chunk), "SetSettings")]
            private static class ChunkSetSettingsPatch
            {
                private static void Postfix(Chunk __instance)
                {
                    if (!EnableFullVegetationRender.Value || __instance == null)
                    {
                        return;
                    }

                    TerrainApplier.Apply(__instance.terrain, true);
                }
            }

            // LodDisable.Update: the MapMagic root that disables tree LODGroups by distance.
            [HarmonyPatch(typeof(LodDisable), "Update")]
            private static class LodDisableUpdatePatch
            {
                private static void Postfix(LodDisable __instance)
                {
                    if (__instance == null || !EnableFullVegetationRender.Value)
                    {
                        return;
                    }

                    ConfigureLodDisable(__instance);
                    SweepLodGroupsThrottled();
                    ConfigureLodDisable(__instance);
                }
            }

            // ActorManager.DoCanSeeCheck: the caller of CanSeeRayTest, and therefore where the
            // visibility answer actually comes from. CanSeeRayTest itself is a one-liner that Mono
            // inlines, so patching it directly has no effect - the callers were already compiled.
            [HarmonyPatch(typeof(ActorManager), "DoCanSeeCheck")]
            private static class DoCanSeeCheckPatch
            {
                private static void Postfix(ref bool __result, Actor a, Actor b)
                {
                    if (!Concealment.Enabled.Value || a == null || b == null)
                    {
                        return;
                    }

                    // Only the player is meant to be able to sneak; bots keep seeing each other.
                    var player = LocalPlayer.actor;
                    if (player == null || b != player)
                    {
                        return;
                    }

                    var eye = Concealment.EyePosition(a);
                    var body = Concealment.EyePosition(b);

                    if (!Concealment.Hides(a, eye, body))
                    {
                        // Vanilla's own answer stands; a clear line is what the bot remembers.
                        if (__result)
                        {
                            Concealment.SawPlayer(a);
                        }

                        return;
                    }

                    // Foliage is in the way, so this bot gets no fresh sight of the player. A bot that
                    // already saw them keeps the target and keeps firing at the last known position.
                    if (__result)
                    {
                        Concealment.LogConverted(a);
                    }

                    __result = false;
                    Concealment.HoldTarget(a);
                    Concealment.LogBlocked(a);
                }
            }

            // TransformPool.SetTransforms: vegetation spawned later, e.g. by streaming.
            [HarmonyPatch(typeof(TransformPool), "SetTransforms")]
            private static class TransformPoolSetTransformsPatch
            {
                private static void Postfix()
                {
                    if (!EnableFullVegetationRender.Value)
                    {
                        return;
                    }

                    SweepLodGroupsThrottled();
                }
            }

            // AiActorController.Goto(GotoRequest, bool): the single funnel every path request goes
            // through. Throttling here stops per-frame repath loops without touching the callers.
            [HarmonyPatch]
            private static class GotoPathRequestPatch
            {
                private static MethodBase TargetMethod()
                {
                    return AccessTools.Method(
                        typeof(AiActorController), "Goto",
                        new Type[] { typeof(AiActorController.GotoRequest), typeof(bool) });
                }

                private static bool Prefix(AiActorController __instance,
                                           ref AiActorController.GotoRequest request,
                                           bool isMovementOverride, ref bool __result)
                {
                    BotNav.ClampChaseRequest(__instance, ref request.destination);

                    if (BotNav.ShouldAllowPathRequest(__instance, request.destination, isMovementOverride))
                    {
                        BotNav.SetPendingDestination(__instance, request.destination);
                        return true;
                    }

                    __result = false;
                    return false;
                }

                private static void Postfix(AiActorController __instance,
                                            AiActorController.GotoRequest request, bool __result)
                {
                    Vector3 destination =
                        BotNav.TakePendingDestination(__instance, request.destination);

                    if (__result)
                    {
                        BotNav.CommitPathRequest(__instance, destination);
                    }
                }
            }

            // AiActorController.OnPathComplete(Path): learn which destinations actually failed so
            // unreachable patrol points and chase targets do not get retried every frame, and give
            // the accepted route some variety. The parameter must be named 'p' to match the
            // original - Harmony binds patch arguments by name, not by type.
            [HarmonyPatch(typeof(AiActorController), "OnPathComplete")]
            private static class OnPathCompletePatch
            {
                private static void Postfix(AiActorController __instance, Path p)
                {
                    BotNav.NotePathResult(__instance, p);
                    RouteVariety.Reshape(__instance, p);
                }
            }

            // AiActorController.ExtrapolateLastSeenTargetPosition(float): clamp the chase lead.
            [HarmonyPatch(typeof(AiActorController), "ExtrapolateLastSeenTargetPosition")]
            private static class ExtrapolateLastSeenTargetPositionPatch
            {
                private static void Postfix(AiActorController __instance, ref Vector3 __result)
                {
                    BotNav.ClampChaseDestination(__instance, ref __result);
                }
            }

            // AiActorController.StrafeTarget(): insert a pause between random-direction strafes.
            [HarmonyPatch(typeof(AiActorController), "StrafeTarget")]
            private static class StrafeTargetPatch
            {
                private static bool Prefix(AiActorController __instance)
                {
                    return BotNav.ShouldStrafe(__instance);
                }

                private static void Postfix(AiActorController __instance)
                {
                    BotNav.NoteStrafeStarted(__instance);
                }
            }

            // AiActorController.Velocity(): turn-rate limit the movement direction for infantry.
            [HarmonyPatch(typeof(AiActorController), "Velocity")]
            private static class VelocityPatch
            {
                private static void Postfix(AiActorController __instance, ref Vector3 __result)
                {
                    __result = BotNav.SmoothVelocity(__instance, __result);
                }
            }

            // AiActorController.CancelPath(bool): allow the follow-up order through immediately.
            [HarmonyPatch(typeof(AiActorController), "CancelPath")]
            private static class CancelPathPatch
            {
                private static void Postfix(AiActorController __instance)
                {
                    BotNav.OnPathCancelled(__instance);
                }
            }

            // AiActorController.SpawnAt: actor indices are reused, so clear stale nav state.
            [HarmonyPatch(typeof(AiActorController), "SpawnAt")]
            private static class SpawnAtPatch
            {
                private static void Postfix(AiActorController __instance)
                {
                    BotNav.OnSpawn(__instance);
                    RouteVariety.OnSpawn(__instance);
                    RagdollStance.OnSpawn(__instance.actor);
                }
            }

            // Actor.FinishGettingUp: the ragdoll is over and fallenOver has just been cleared. Put
            // a crouched or prone actor back into the stance it fell in.
            [HarmonyPatch(typeof(Actor), "FinishGettingUp")]
            private static class FinishGettingUpPatch
            {
                private static void Postfix(Actor __instance)
                {
                    RagdollStance.OnFinishedGettingUp(__instance);
                }
            }

            // AiActorController.Crouch/Prone: pin the restored stance for a moment. The AI
            // re-decides its stance every frame, so without this it would stand up on the frame
            // after the get-up and the restore would never be visible.
            [HarmonyPatch(typeof(AiActorController), "Crouch")]
            private static class AiCrouchPatch
            {
                private static void Postfix(AiActorController __instance, ref bool __result)
                {
                    Actor.Stance held;
                    if (RagdollStance.TryGetHeldStance(__instance, out held))
                    {
                        __result = held == Actor.Stance.Crouch;
                    }
                }
            }

            [HarmonyPatch(typeof(AiActorController), "Prone")]
            private static class AiPronePatch
            {
                private static void Postfix(AiActorController __instance, ref bool __result)
                {
                    Actor.Stance held;
                    if (RagdollStance.TryGetHeldStance(__instance, out held))
                    {
                        __result = held == Actor.Stance.Prone;
                    }
                }
            }

            // GameModeBase.SpawnActorListDeferred: the player's spawn is handled here by vanilla.
            // Remove the player from the list and hold their deploy until a full fire team has been
            // reserved; the reserved bots are held out of the waves too until then.
            [HarmonyPatch(typeof(GameModeBase), "SpawnActorListDeferred")]
            private static class SpawnActorListDeferredPatch
            {
                private static bool Prefix(GameModeBase __instance, List<Actor> actorsToSpawn, int team)
                {
                    Lltb.HoldPlayerSpawn(__instance, actorsToSpawn, team);
                    return true;
                }
            }

            // Actor.SpawnAt: the player has actually appeared. Build the fire team and pick the
            // role from the loadout that was just equipped. The prefix redirects a respawning
            // squadmate to the player's capture point.
            [HarmonyPatch(typeof(Actor), "SpawnAt")]
            private static class ActorSpawnAtPatch
            {
                private static void Prefix(Actor __instance, ref Vector3 position)
                {
                    Lltb.RedirectSquadSpawn(__instance, ref position);
                }

                private static void Postfix(Actor __instance)
                {
                    Lltb.OnActorSpawned(__instance);
                }
            }

            // Squad.AddMember: the player's squad is capped at the configured fire-team size.
            [HarmonyPatch(typeof(Squad), "AddMember")]
            private static class SquadAddMemberPatch
            {
                private static bool Prefix(Squad __instance, ActorController a)
                {
                    return Lltb.AllowSquadMember(__instance, a);
                }
            }

            // Squad.AssignOrder / EnterVehicle / ExitVehicle: an AI leading the player's squad says
            // its commands in the chat box.
            [HarmonyPatch(typeof(Squad), "AssignOrder")]
            private static class SquadAssignOrderPatch
            {
                private static void Postfix(Squad __instance, Order order)
                {
                    Lltb.OnSquadOrder(__instance, order);
                }
            }

            [HarmonyPatch(typeof(Squad), "EnterVehicle")]
            private static class SquadEnterVehiclePatch
            {
                private static void Postfix(Squad __instance, Vehicle vehicle)
                {
                    Lltb.OnSquadEnterVehicle(__instance, vehicle);
                }
            }

            [HarmonyPatch(typeof(Squad), "ExitVehicle")]
            private static class SquadExitVehiclePatch
            {
                private static void Postfix(Squad __instance)
                {
                    Lltb.OnSquadExitVehicle(__instance);
                }
            }

            // Actor.Damage: an AI squadmate that is hit reports the shooter. This is what gives a
            // "taking fire" callout a real range when the shooter is known.
            [HarmonyPatch(typeof(Actor), "Damage")]
            private static class ActorDamagePatch
            {
                private static void Postfix(Actor __instance, DamageInfo info)
                {
                    Lltb.OnActorDamaged(__instance, info);
                }
            }
        }
    }

    /// <summary>Terrain-tree specific settings. These are the ones that actually control tree LODs.</summary>
    internal static class Tree
    {
        internal static ConfigEntry<float> LodBias;
        internal static ConfigEntry<int> MaxFullLodCount;
        internal static ConfigEntry<bool> Diagnostic;
    }

    /// <summary>Writes the full-render values onto Unity terrains.</summary>
    internal static class TerrainApplier
    {
        private const float Far = 1e6f;
        private static bool _reapplyQueued;

        internal static void RequestReapply()
        {
            if (_reapplyQueued)
            {
                return;
            }

            _reapplyQueued = true;

            var runner = new GameObject("MissionGunner.TerrainReapply");
            UnityEngine.Object.DontDestroyOnLoad(runner);
            runner.AddComponent<TerrainReapplyRunner>();
        }

        /// <summary>Must be called when a reapply finishes, or every later scene is skipped.</summary>
        internal static void ReapplyHandled()
        {
            _reapplyQueued = false;
        }

        internal static void ApplyAll(bool markDirty)
        {
            var terrains = UnityEngine.Object.FindObjectsOfType<Terrain>();
            for (int i = 0; i < terrains.Length; i++)
            {
                Apply(terrains[i], markDirty);
            }
        }

        internal static void Apply(Terrain terrain, bool markDirty)
        {
            if (terrain == null)
            {
                return;
            }

            terrain.drawTreesAndFoliage = true;
            terrain.drawInstanced = true;

            // Grass and other details: restore density the game reduced, and draw far.
            terrain.detailObjectDensity = 1f;
            terrain.detailObjectDistance = MissionGunnerPlugin.GrassDistance.Value;

            // Never swap the terrain surface for the low-res basemap.
            terrain.basemapDistance = Far;

            // Trees instead of billboards.
            terrain.treeDistance = MissionGunnerPlugin.TreeDistance.Value;
            terrain.treeBillboardDistance = MissionGunnerPlugin.TreeDistance.Value;

            // This is the one that matters for terrain trees. ForceLOD / LODGroup.enabled do nothing
            // to trees - Unity's terrain renderer chooses their LOD itself, and this multiplier scales
            // the whole LOD transition distance.
            terrain.treeLODBiasMultiplier = Tree.LodBias.Value;

            // The full-LOD budget is a hard per-terrain cap. Leaving it at the authored value means
            // everything past it collapses to the cheapest LOD no matter what the bias says.
            terrain.treeMaximumFullLODCount = Tree.MaxFullLodCount.Value;

            // Grass detail is culled in distance order across per-patch entries; the patch layout is
            // fixed when the level is authored, so the distance setting above is what matters here.
            if (markDirty)
            {
                terrain.heightmapPixelError = Mathf.Min(terrain.heightmapPixelError, 5f);
            }

            FixTreePrefabs(terrain);
            LogDiagnostics(terrain);
        }

        /// <summary>
        /// Terrain trees are drawn by Unity's terrain renderer, not by a per-object LODGroup choice,
        /// so ForceLOD and LODGroup.enabled do nothing for them. What the terrain renderer does obey
        /// is the LODGroup stored on the tree *prefab*: it reads those transition thresholds and
        /// switches meshes at range. Collapsing every threshold to 0 keeps the prefab on its first
        /// (highest detail) mesh at any distance, unlike a multiplier which just stretches the scale.
        /// </summary>
        private static readonly HashSet<GameObject> FixedTreePrefabs = new HashSet<GameObject>();

        internal static void FixTreePrefabs(Terrain terrain)
        {
            if (terrain == null || terrain.terrainData == null)
            {
                return;
            }

            var prototypes = terrain.terrainData.treePrototypes;
            for (int i = 0; i < prototypes.Length; i++)
            {
                var prefab = prototypes[i].prefab;
                if (prefab == null || !FixedTreePrefabs.Add(prefab))
                {
                    continue;
                }

                var groups = prefab.GetComponentsInChildren<LODGroup>(true);
                for (int g = 0; g < groups.Length; g++)
                {
                    var lods = groups[g].GetLODs();
                    if (lods == null || lods.Length < 2)
                    {
                        continue;
                    }

                    for (int l = 1; l < lods.Length; l++)
                    {
                        lods[l].screenRelativeTransitionHeight = 0f;
                        lods[l].fadeTransitionWidth = 0f;
                    }

                    groups[g].SetLODs(lods);
                    MissionGunnerPlugin.Log.LogInfo(
                        "tree prefab '" + prefab.name + "': collapsed " + lods.Length + " LOD levels");
                }
            }
        }

        private static int _loggedOnce;

        internal static void ResetDiagnostics()
        {
            _loggedOnce = 0;
        }

        private static void LogDiagnostics(Terrain terrain)
        {
            if (!Tree.Diagnostic.Value || _loggedOnce > 6)
            {
                return;
            }

            _loggedOnce++;

            var data = terrain.terrainData;
            int trees = data == null ? -1 : data.treeInstanceCount;
            int protos = data == null ? -1 : data.treePrototypes.Length;

            MissionGunnerPlugin.Log.LogInfo(
                "terrain '" + terrain.name + "': trees=" + trees + " prototypes=" + protos +
                " treeDistance=" + terrain.treeDistance +
                " billboardDistance=" + terrain.treeBillboardDistance +
                " lodBias=" + terrain.treeLODBiasMultiplier +
                " maxFullLodCount=" + terrain.treeMaximumFullLODCount);

            if (protos > 0)
            {
                for (int i = 0; i < protos && i < 4; i++)
                {
                    var prefab = data.treePrototypes[i].prefab;
                    if (prefab == null)
                    {
                        continue;
                    }

                    var group = prefab.GetComponentInChildren<LODGroup>(true);
                    int lods = group == null ? -1 : group.GetLODs().Length;
                    MissionGunnerPlugin.Log.LogInfo(
                        "  prototype " + i + " '" + prefab.name + "' lodGroup=" + (group != null) +
                        " lodLevels=" + lods);
                }
            }
        }
    }

    /// <summary>Draws the mod's screen overlays. One persistent object for the whole session.</summary>
    internal sealed class HudRunner : MonoBehaviour
    {
        private static HudRunner _instance;

        internal static void Create()
        {
            if (_instance != null)
            {
                return;
            }

            var go = new GameObject("MissionGunner.Hud");
            UnityEngine.Object.DontDestroyOnLoad(go);
            _instance = go.AddComponent<HudRunner>();
        }

        internal static void Destroy()
        {
            if (_instance == null)
            {
                return;
            }

            UnityEngine.Object.Destroy(_instance.gameObject);
            _instance = null;
        }

        private void Update()
        {
            MissionGunnerPlugin.Lltb.Tick();
        }

        private void OnGUI()
        {
            MissionGunnerPlugin.Compass.Draw();
            MissionGunnerPlugin.Lltb.Draw();
        }
    }

    internal sealed class TerrainReapplyRunner : MonoBehaviour
    {
        private int _framesLeft = 3;
        private int _budget = 900;
        private int _sweepsLeft = 6;

        private void Update()
        {
            // MapMagic streams chunks in over time, so keep waiting (up to ~15s) until terrain exists
            // rather than giving up after a fixed number of frames.
            bool terrainExists = UnityEngine.Object.FindObjectsOfType<Terrain>().Length > 0;

            if (terrainExists && --_framesLeft > 0)
            {
                return;
            }

            if (!terrainExists && --_budget > 0)
            {
                return;
            }

            MissionGunnerPlugin.ApplyToLoadedScene();
            TerrainApplier.ReapplyHandled();

            // Vegetation streams in over several seconds; sweep repeatedly before finishing.
            if (--_sweepsLeft > 0)
            {
                _framesLeft = 30;
                return;
            }

            Destroy(gameObject);
        }
    }
}
