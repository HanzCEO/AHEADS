using System;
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

        /// <summary>Full vegetation render is on, and the "AHEADS: Full Vegetation Render" mutator is ticked.</summary>
        internal static bool FullVegetationOn
        {
            get { return EnableFullVegetationRender.Value && Mutators.Active(Mutators.Feature.Vegetation); }
        }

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

            Tactics.Enabled = Config.Bind(
                "Squad tactics", "Enabled", true,
                "Master switch for squad and team tactics: cover when engaged, keeping squads together, " +
                "watching the squad's contact, flanking support between squads and an AI commander that " +
                "reacts to what its team has seen. Applies to both teams.");

            Tactics.CoverWhenEngaged = Config.Bind(
                "Squad tactics", "Cover when engaged", true,
                "A bot under fire takes cover facing the enemy anywhere on the map, not only in " +
                "close-quarters areas, including from a shooter nobody has seen yet. The squad still gets " +
                "up and moves on after the game's own temporary-cover time.");

            Tactics.KeepSquadTogether = Config.Bind(
                "Squad tactics", "Keep squad together", true,
                "A squad leader does not sprint ahead while its followers lag behind, on every order. " +
                "Vanilla only does this on attack orders.");

            Tactics.WatchContact = Config.Bind(
                "Squad tactics", "Watch the contact", true,
                "Squadmates with nothing to shoot at watch the squad's last contact, fanned out a few " +
                "degrees apart, instead of looking at random spawn points.");

            Tactics.FlankSupport = Config.Bind(
                "Squad tactics", "Flanking support", true,
                "When a squad is in a firefight, one nearby squad that is not fighting moves to a point " +
                "beside the enemy, on the side it is already on, then returns to its own order.");

            Tactics.FlankRange = Config.Bind(
                "Squad tactics", "Flanking range (metres)", 250f,
                new ConfigDescription(
                    "How far from the enemy a squad may be to be sent round its flank.",
                    new AcceptableValueRange<float>(80f, 600f)));

            Tactics.CommanderAwareness = Config.Bind(
                "Squad tactics", "Commander awareness", true,
                "The AI commander adjusts order priorities from enemies its bots have spotted: it " +
                "reinforces points the enemy is closing on, counter-attacks a point it just lost, takes " +
                "empty neutral points, and stops feeding squads one at a time into a point held in strength.");

            Tactics.Diagnostic = Config.Bind(
                "Squad tactics", "Log diagnostics", false,
                "Writes flanking moves and lost points to the BepInEx log.");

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

            Lltb.ThreatMemory = Config.Bind(
                "Long Live The Brotherhood", "Threat memory (seconds)", 45f,
                new ConfigDescription(
                    "How long the squad remembers an enemy it has not seen or been shot by. Squadmates only " +
                    "report what the squad does not know yet: a new enemy, fire from a new direction, an " +
                    "enemy that comes close or moves round the flank. A forgotten enemy is reported afresh.",
                    new AcceptableValueRange<float>(10f, 300f)));

            Lltb.RadioGap = Config.Bind(
                "Long Live The Brotherhood", "Radio gap (seconds)", 4f,
                new ConfigDescription(
                    "At least this many seconds between two reports. Reports in between wait, the most " +
                    "important first, and are dropped if they wait more than 6 seconds.",
                    new AcceptableValueRange<float>(0f, 30f)));

            Lltb.CalloutRange = Config.Bind(
                "Long Live The Brotherhood", "Callout range (metres)", 300f,
                new ConfigDescription(
                    "Enemy infantry further away than this is not reported; vehicles always are.",
                    new AcceptableValueRange<float>(50f, 2000f)));

            Lltb.ChatDuration = Config.Bind(
                "Long Live The Brotherhood", "Chat line lifetime (seconds)", 24f,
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

            Lltb.VoiceEnabled = Config.Bind(
                "Squad voices", "Enabled", true,
                "Squadmates speak their chat lines out loud. The voices are made on this machine by " +
                "the voice server next to the plugin (voice\\MissionGunner.Voice.exe), which runs while " +
                "the AHEADS: Squad Voices mutator is ticked, on the device picked in its settings.");

            Lltb.VoiceVolume = Config.Bind(
                "Squad voices", "Volume", 1f,
                new ConfigDescription("Volume of squad voices.", new AcceptableValueRange<float>(0f, 1f)));

            Lltb.VoiceStressed = Config.Bind(
                "Squad voices", "Stressed reports", true,
                "Contact and incoming-fire reports are spoken in each actor's stressed voice, orders in " +
                "their calm one. Off: every line in the calm voice.");

            Lltb.VoiceOverlap = Config.Bind(
                "Squad voices", "Overlapping voices", 3,
                new ConfigDescription(
                    "How many squadmates may talk on the radio at once. A firefight is " +
                    "loud; 1 plays one line at a time.",
                    new AcceptableValueRange<int>(1, 6)));

            EarPro.Enabled = Config.Bind(
                "Ear pro", "Enabled", true,
                "Master switch for electronic hearing protection modelled on the US Army's TCAPS: the " +
                "world is heard through the earpieces' microphones, quiet sounds raised and loud ones " +
                "clamped, squad radio in the ear, and a short deafness after a blast. Its settings are " +
                "on the AHEADS: Ear Pro mutator.");

            Platoon.Enabled = Config.Bind(
                "Platoon coordination", "Enabled", true,
                "Master switch. Nearby friendly squads talk on the platoon net - contacts, objectives taken " +
                "and lost, where they are moving - ask each other for support, and answer the support key.");

            Platoon.Range = Config.Bind(
                "Platoon coordination", "Platoon range (metres)", 400f,
                new ConfigDescription(
                    "Friendly squads whose leader is this close to you can be in your platoon: you hear them on " +
                    "the platoon net and they can answer your call for support.",
                    new AcceptableValueRange<float>(100f, 1500f)));

            Platoon.Squads = Config.Bind(
                "Platoon coordination", "Platoon squads", 4,
                new ConfigDescription(
                    "Squads in the platoon, your own included: yours and the nearest others. The rest of the " +
                    "team is not on the net. A real platoon is 2 to 4 squads.",
                    new AcceptableValueRange<int>(Platoon.MinSquads, Platoon.MaxSquads)));

            Platoon.SupportKey = Config.Bind(
                "Platoon coordination", "Call for support", new KeyboardShortcut(KeyCode.N),
                "Calls in the spot under your crosshair: the nearest free platoon squad answers and moves to " +
                "flank it, or says it is committed.");

            Platoon.Diagnostic = Config.Bind(
                "Platoon coordination", "Log diagnostics", false,
                "Logs every platoon transmission and support call.");

            Suppression.Enabled = Config.Bind(
                "Suppression", "Enabled", true,
                "Master switch. Rounds passing close to you darken the edges of the screen, a nearby " +
                "blast flashes the screen white and leaves a smeared afterimage of the moment it " +
                "landed, and bots are reluctant to advance into ground that is under fire. Hearing is " +
                "left to the game's own deafened mix. The feel settings are on the AHEADS: Suppression " +
                "mutator.");

            Suppression.NearMissRadius = Config.Bind(
                "Suppression", "Near-miss radius (metres)", 5f,
                new ConfigDescription(
                    "An enemy round passing this close to you darkens the screen edges, more the " +
                    "closer it went. 0 turns the player's vignette off.",
                    new AcceptableValueRange<float>(0f, 20f)));

            Suppression.ConcussionRadius = Config.Bind(
                "Suppression", "Concussion radius (metres)", 20f,
                new ConfigDescription(
                    "A blast this close flashes the screen and leaves a smeared afterimage of the " +
                    "moment it landed. It fades with distance, and a wall between you and the blast " +
                    "takes most of it.",
                    new AcceptableValueRange<float>(1f, 100f)));

            Suppression.BotRadius = Config.Bind(
                "Suppression", "Bot fire-zone radius (metres)", 8f,
                new ConfigDescription(
                    "A bot will not start an advance to a spot this close to where enemy rounds have " +
                    "been passing. 0 turns it off.",
                    new AcceptableValueRange<float>(0f, 40f)));

            Suppression.BotHold = Config.Bind(
                "Suppression", "Bot reluctance (seconds)", 2.5f,
                new ConfigDescription(
                    "How long a bot waits for the fire to lift before it goes anyway. 0 makes bots " +
                    "ignore fire altogether.",
                    new AcceptableValueRange<float>(0f, 15f)));

            Suppression.Diagnostic = Config.Bind(
                "Suppression", "Log diagnostics", false,
                "Logs concussions, bots going to ground, and every advance a bot holds off.");

            Suppression.BotDownSeconds = Config.Bind(
                "Suppression", "Bot time down (seconds)", 1.6f,
                new ConfigDescription(
                    "A bot with enemy rounds passing within the fire-zone radius stops where it is, " +
                    "gets low, and stays down this long after the last round. This is what makes " +
                    "suppressive fire work on a bot that is already walking. 0 turns it off.",
                    new AcceptableValueRange<float>(0f, 10f)));

            Visor.Enabled = Config.Bind(
                "Harp visor", "Enabled", true,
                "Master switch. A combat visor you always wear: enemies you can see are bracketed " +
                "with their range, your fire team is marked, the squad's known contacts are shown " +
                "where they were last seen, and a key switches the view to thermal. Its feel " +
                "settings are on the AHEADS: Harp Visor mutator.");

            Visor.ThermalKey = Config.Bind(
                "Harp visor", "Thermal vision", new KeyboardShortcut(KeyCode.T),
                "Toggles thermal vision. The whole view is replaced with a heat picture of it, on a " +
                "palette from cold black through ironbow to white-hot, with bodies glowing. The " +
                "game's HUD and the visor's own markers still draw over it.");

            Visor.ThermalWidth = Config.Bind(
                "Harp visor", "Thermal resolution", 384,
                new ConfigDescription(
                    "How many pixels across the heat picture is; the height follows the screen's " +
                    "shape. Real thermal sights are low resolution, and this is what keeps the " +
                    "per-frame work small. It is smoothed back up to the full screen.",
                    new AcceptableValueRange<int>(160, 960)));

            Visor.SpottingRange = Config.Bind(
                "Harp visor", "Spotting range (metres)", 350f,
                new ConfigDescription(
                    "Enemies further away than this are not bracketed, however plainly you can see " +
                    "them. Nothing is marked without line of sight.",
                    new AcceptableValueRange<float>(0f, 2000f)));

            Visor.SquadRange = Config.Bind(
                "Harp visor", "Squad range (metres)", 400f,
                new ConfigDescription(
                    "How far away a squadmate is still marked. 0 turns the fire team markers off.",
                    new AcceptableValueRange<float>(0f, 2000f)));

            Visor.Diagnostic = Config.Bind(
                "Harp visor", "Log diagnostics", false,
                "Logs thermal vision being switched and any problem reading the frame back.");

            Milsim.Enabled = Config.Bind(
                "Milsim movement", "Enabled", true,
                "Master switch. Bots move like a trained section: squads advance by bounds under " +
                "fire, walk instead of sprinting into a fight, check their corners and keep their " +
                "spacing. Its feel settings are on the AHEADS: Milsim Movement mutator.");

            Milsim.Bound = Config.Bind(
                "Milsim movement", "Bound by fire teams", true,
                "Under contact a squad splits in two: one half moves while the other holds and " +
                "covers, then they swap. Off makes squads advance as one group.");

            Milsim.NoSprintRange = Config.Bind(
                "Milsim movement", "Walk inside (metres)", 120f,
                new ConfigDescription(
                    "A bot stops sprinting once a target it has seen is closer than this, and while " +
                    "it is taking fire. Sprinting is for crossing ground nobody is shooting at. 0 " +
                    "turns the limit off.",
                    new AcceptableValueRange<float>(0f, 600f)));

            Milsim.Diagnostic = Config.Bind(
                "Milsim movement", "Log diagnostics", false,
                "Logs bots bounding and bots checking corners.");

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
            Mutators.ProbeGpus(Lltb.VoiceExe);
            Application.quitting += Lltb.StopVoice;
        }

        private void OnDestroy()
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
            HudRunner.Destroy();
            Application.quitting -= Lltb.StopVoice;
            Lltb.StopVoice();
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
            Tactics.Reset();
            RouteVariety.Reset();
            RagdollStance.Reset();
            EarPro.Reset();
            Platoon.Reset();
            Suppression.Reset();
            Visor.Reset();
            Milsim.Reset();

            // Squad callsigns are handed out per squad object; the squads belong to the old level.
            Callsigns.Reset();

            // Terrain/MapMagic sets its own values while the level builds, so re-apply once it settles.
            TerrainApplier.RequestReapply();
        }

        /// <summary>Runs after the game finishes its own vegetation setup.</summary>
        internal static void ApplyToLoadedScene()
        {
            if (!FullVegetationOn)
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
        internal static void SweepLodGroupsThrottled()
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

        internal static void ConfigureLodDisable(LodDisable lodDisable)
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
    }
}
