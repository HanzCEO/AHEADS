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
    /// This plugin forces the far/cheap stage off inside the full-detail distance, and then hands
    /// the far field back to the cheap stages instead of drawing the whole level at full detail:
    /// see <see cref="VegetationCuller"/>.
    /// </summary>
    [BepInPlugin(Guid, "Mission Gunner", Version)]
    public sealed class MissionGunnerPlugin : BaseUnityPlugin
    {
        public const string Guid = "local.missiongunner";
        public const string Version = "0.7.0";

        internal static ManualLogSource Log;

        internal static MissionGunnerPlugin Instance;

        internal static ConfigEntry<bool> EnableFullVegetationRender;

        /// <summary>Full vegetation render is on, and the "AHEADS: Full Vegetation Render" mutator is ticked.</summary>
        internal static bool FullVegetationOn
        {
            get { return EnableFullVegetationRender.Value && Mutators.Active(Mutators.Feature.Vegetation); }
        }

        private readonly Harmony _harmony = new Harmony(Guid);
        private readonly Harmony _workshopBootstrap = new Harmony(Guid + ".workshop");
        private bool _workshopChecked;
        private ulong _workshopAccount;
        private float _nextWorkshopCheck;

        private void Awake()
        {
            Log = Logger;
            Instance = this;

            EnableFullVegetationRender = Config.Bind(
                "Vegetation", "Full vegetation render", true,
                "Master switch. Trees and ground cover keep their full-detail meshes close to the " +
                "camera instead of switching to billboards / LOD levels / culled grass. The draw " +
                "distances themselves are on the AHEADS: Full Vegetation Render mutator, saved with " +
                "the match setup.");

            // First: the game starts loading mods as soon as its manager is up, and the cache has to
            // know its settings by then.
            ModCache.Bind(Config);
            ModLoadProfile.Bind(Config);

            Concealment.Enabled = Config.Bind(
                "Concealment", "Enabled", true,
                "Master switch for foliage concealment. When on, foliage blocks bot sight of the " +
                "player, and bots cannot acquire the player through it.");

            Concealment.RequiresCoverage = Mutators.Expose(Mutators.Feature.Concealment, "concealmentRequiresCoverage", Config.Bind(
                "Concealment", "Require full cover", true,
                "On: foliage only conceals when the line between the bot's eyes and the player's " +
                "body actually passes through a canopy. Off: standing inside any canopy is enough, " +
                "even if the bot has an angle past the leaves."));

            Concealment.VehicleMode = Mutators.ExposeChoice(Mutators.Feature.Concealment, "concealmentVehicleMode", Config.Bind(
                "Concealment", "Vehicle concealment", Concealment.VehicleCover.EnclosedSeats,
                "Off: vehicles never hide you. EnclosedSeats: a tank or APC hull hides you, but an " +
                "open jeep or helicopter seat does not, because you are plainly visible in it. " +
                "AnySeat: any seat hides you, open vehicles included."), new[] { "Off", "Enclosed seats", "Any seat" },
                new[] { Concealment.VehicleCover.Off, Concealment.VehicleCover.EnclosedSeats, Concealment.VehicleCover.AnySeat });

            Concealment.MemorySeconds = Mutators.Expose(Mutators.Feature.Concealment, "concealmentMemorySeconds", Config.Bind(
                "Concealment", "Sight memory (seconds)", 10f,
                new ConfigDescription(
                    "How long a bot keeps hunting the player after losing sight of them, instead of " +
                    "instantly forgetting. This is what makes entering a bush while already spotted " +
                    "still get you shot at. 0 turns it into instant-forget.",
                    new AcceptableValueRange<float>(0f, 120f))));

            GrassCover.Enabled = Mutators.Expose(Mutators.Feature.Concealment, "concealmentGrassEnabled", Config.Bind(
                "Concealment", "Grass conceals", true,
                "A player lying in grass, crouching in tall grass, or standing in reeds taller than a " +
                "man is hidden from bots that are not close by. Running through it, firing from it, or " +
                "a bot looking down into it from above gives the player away."));

            GrassCover.SeenWithinMetres = Mutators.Expose(Mutators.Feature.Concealment, "concealmentSeenWithinMetres", Config.Bind(
                "Concealment", "Seen in grass within (m)", 8f,
                new ConfigDescription(
                    "How close a bot has to be to see a player in the thickest, tallest grass. Thinner " +
                    "or shorter grass is seen through from further, up to four times this.",
                    new AcceptableValueRange<float>(1f, 60f))));

            Concealment.Diagnostic = Mutators.Expose(Mutators.Feature.Concealment, "concealmentDiagnostic", Config.Bind(
                "Concealment", "Log diagnostics", false,
                "Writes concealment setup and per-detection results to the BepInEx log."));

            BotNav.Enabled = Config.Bind(
                "Bot navigation", "Enabled", true,
                "Master switch for the navigation stabiliser. Stops bots re-issuing paths every " +
                "frame, chasing a moving last-seen position, and zig-zagging in close combat.");

            BotNav.PathCooldown = Mutators.Expose(Mutators.Feature.BotNavigation, "navPathCooldown", Config.Bind(
                "Bot navigation", "Path request cooldown", 0.35f,
                new ConfigDescription(
                    "Minimum seconds between new A* path requests from the same bot. Stops the " +
                    "per-frame repath loops that make bots twitch on the spot. 0 disables the limit.",
                    new AcceptableValueRange<float>(0f, 2f))));

            BotNav.RepathDeadzone = Mutators.Expose(Mutators.Feature.BotNavigation, "navRepathDeadzone", Config.Bind(
                "Bot navigation", "Repath deadzone", 3f,
                new ConfigDescription(
                    "A destination this close to the previous one counts as the same order. Requests " +
                    "inside this radius are held off for the cooldown instead of starting a new path.",
                    new AcceptableValueRange<float>(0.5f, 20f))));

            BotNav.FailedPathBackoff = Mutators.Expose(Mutators.Feature.BotNavigation, "navFailedPathBackoff", Config.Bind(
                "Bot navigation", "Failed path backoff", 1f,
                new ConfigDescription(
                    "After A* fails to find a path, the bot waits this long before asking again. " +
                    "Without it, an unreachable patrol or order destination causes a path request " +
                    "every single frame.",
                    new AcceptableValueRange<float>(0f, 10f))));

            BotNav.ChaseLeadLimit = Mutators.Expose(Mutators.Feature.BotNavigation, "navChaseLeadLimit", Config.Bind(
                "Bot navigation", "Chase lead limit", 4f,
                new ConfigDescription(
                    "Maximum metres a bot may extrapolate the last-seen position forward when " +
                    "chasing a target it cannot currently see. Vanilla projects the target's last " +
                    "velocity several seconds ahead, so the destination keeps sliding and the bot " +
                    "repaths constantly. 0 sends it to the exact last-seen spot.",
                    new AcceptableValueRange<float>(0f, 30f))));

            BotNav.StrafeCooldown = Mutators.Expose(Mutators.Feature.BotNavigation, "navStrafeCooldown", Config.Bind(
                "Bot navigation", "Strafe cooldown", 1f,
                new ConfigDescription(
                    "Seconds a bot waits after finishing a combat strafe before it may start another. " +
                    "Vanilla starts a new random-direction strafe immediately, which produces the " +
                    "close-range back-and-forth shuffle.",
                    new AcceptableValueRange<float>(0f, 6f))));

            BotNav.TurnRate = Mutators.Expose(Mutators.Feature.BotNavigation, "navTurnRate", Config.Bind(
                "Bot navigation", "Movement turn rate", 720f,
                new ConfigDescription(
                    "Maximum degrees per second an infantry bot steers toward its path. " +
                    "Bots ease their pace for turns, slopes and arrivals. Set to 0 to disable " +
                    "ground locomotion smoothing.",
                    new AcceptableValueRange<float>(0f, 3600f))));

            BotNav.Diagnostic = Mutators.Expose(Mutators.Feature.BotNavigation, "navDiagnostic", Config.Bind(
                "Bot navigation", "Log diagnostics", false,
                "Writes detected path storms, repeated direction reversals and stuck bots to the " +
                "BepInEx log. Useful for finding a specific map or order that still misbehaves."));

            Tactics.Enabled = Config.Bind(
                "Squad tactics", "Enabled", true,
                "Master switch for squad and team tactics: cover when engaged, keeping squads together, " +
                "watching the squad's contact, flanking support between squads and an AI commander that " +
                "reacts to what its team has seen. Applies to both teams.");

            Tactics.CoverWhenEngaged = Mutators.Expose(Mutators.Feature.Tactics, "tacticsCoverWhenEngaged", Config.Bind(
                "Squad tactics", "Cover when engaged", true,
                "A bot under fire takes cover facing the enemy anywhere on the map, not only in " +
                "close-quarters areas, including from a shooter nobody has seen yet. The squad still gets " +
                "up and moves on after the game's own temporary-cover time."));

            Tactics.KeepSquadTogether = Mutators.Expose(Mutators.Feature.Tactics, "tacticsKeepSquadTogether", Config.Bind(
                "Squad tactics", "Keep squad together", true,
                "A squad leader does not sprint ahead while its followers lag behind, on every order. " +
                "Vanilla only does this on attack orders."));

            Tactics.WatchContact = Mutators.Expose(Mutators.Feature.Tactics, "tacticsWatchContact", Config.Bind(
                "Squad tactics", "Watch the contact", true,
                "Squadmates with nothing to shoot at watch the squad's last contact, fanned out a few " +
                "degrees apart, instead of looking at random spawn points."));

            Tactics.FlankSupport = Mutators.Expose(Mutators.Feature.Tactics, "tacticsFlankSupport", Config.Bind(
                "Squad tactics", "Flanking support", true,
                "When a squad is in a firefight, one nearby squad that is not fighting moves to a point " +
                "beside the enemy, on the side it is already on, then returns to its own order."));

            Tactics.InfantryManeuvers = Mutators.Expose(Mutators.Feature.Tactics, "tacticsInfantryManeuvers", Config.Bind(
                "Squad tactics", "Infantry maneuvers", true,
                "AI infantry squads divide into a covering element and a maneuver element. " +
                "They hook around infantry contacts, advance in short bounds, or withdraw by turns under heavy fire."));

            Tactics.FlankRange = Mutators.Expose(Mutators.Feature.Tactics, "tacticsFlankRange", Config.Bind(
                "Squad tactics", "Flanking range (metres)", 250f,
                new ConfigDescription(
                    "How far from the enemy a squad may be to be sent round its flank.",
                    new AcceptableValueRange<float>(80f, 600f))));

            Tactics.CommanderAwareness = Mutators.Expose(Mutators.Feature.Tactics, "tacticsCommanderAwareness", Config.Bind(
                "Squad tactics", "Commander awareness", true,
                "The AI commander adjusts order priorities from enemies its bots have spotted: it " +
                "reinforces points the enemy is closing on, counter-attacks a point it just lost, takes " +
                "empty neutral points, and stops feeding squads one at a time into a point held in strength."));

            Tactics.HoldOrders = Mutators.Expose(Mutators.Feature.Tactics, "tacticsHoldOrders", Config.Bind(
                "Squad tactics", "Hold the objective", true,
                "A squad keeps the objective it was given for two minutes instead of asking for a new " +
                "one. Vanilla counts three seconds with no leader path as being stuck and re-tasks the " +
                "squad, which includes simply waiting for the player, for a lift or to mount up, so " +
                "orders changed every few seconds and a squad in a boat could be sent ashore to look " +
                "for a ground vehicle."));

            Tactics.BetterCover = Mutators.Expose(Mutators.Feature.Tactics, "tacticsBetterCover", Config.Bind(
                "Squad tactics", "Better cover", true,
                "A bot under fire picks its cover for quality, not distance: every cover point within " +
                "reach is scored on how well it blocks the actual threat direction and whether the bot " +
                "can fight from it, instead of vanilla's closest-vacant-point. A bot already in cover " +
                "re-checks when the threat moves, so a squad no longer hides from an enemy that walked " +
                "round its flank."));

            Tactics.SupportPositions = Mutators.Expose(Mutators.Feature.Tactics, "tacticsSupportPositions", Config.Bind(
                "Squad tactics", "Support firing positions", true,
                "The squad's automatic rifleman fights from a firing position: cover that both protects " +
                "against the contact and can see it, so the squad's heaviest weapon keeps firing from " +
                "behind something instead of hiding in the closest hole vanilla found for it."));

            Tactics.SuppressFire = Mutators.Expose(Mutators.Feature.Tactics, "tacticsSuppressFire", Config.Bind(
                "Squad tactics", "Suppressive fire", true,
                "A squad that knows where the enemy is but has nobody shooting at it keeps the ground " +
                "around that position dangerous: one member - the support weapon when it can - fires " +
                "real rounds at the contact's known position in short bursts, with real ammunition, " +
                "noise and trajectories. The squad's engagement rules still decide whether that " +
                "enemy may be shot at."));

            Tactics.Diagnostic = Mutators.Expose(Mutators.Feature.Tactics, "tacticsDiagnostic", Config.Bind(
                "Squad tactics", "Log diagnostics", false,
                "Writes flanking moves, lost points and orders held to the BepInEx log."));

            RouteVariety.Enabled = Config.Bind(
                "Bot route variety", "Enabled", true,
                "Master switch for route variation. A* returns only the corner points of a path, " +
                "so on open ground every bot - and every respawn - walks the exact same straight " +
                "line. This bends each bot's route slightly so no two look identical.");

            RouteVariety.BowDistance = Mutators.Expose(Mutators.Feature.RouteVariety, "routeBowDistance", Config.Bind(
                "Bot route variety", "Bow distance", 3.5f,
                new ConfigDescription(
                    "Maximum metres a route may deviate sideways from the straight A* line. Each " +
                    "bot gets its own stable amount for its lifetime. 0 disables the curve.",
                    new AcceptableValueRange<float>(0f, 15f))));

            RouteVariety.SideBias = Mutators.Expose(Mutators.Feature.RouteVariety, "routeSideBias", Config.Bind(
                "Bot route variety", "Side bias", 2f,
                new ConfigDescription(
                    "How strongly each bot prefers one side of the straight line. This is what " +
                    "stops a squad walking in a single identical column. 0 makes every bot weave " +
                    "around the centre instead.",
                    new AcceptableValueRange<float>(0f, 10f))));

            RouteVariety.WaypointSpacing = Mutators.Expose(Mutators.Feature.RouteVariety, "routeWaypointSpacing", Config.Bind(
                "Bot route variety", "Waypoint spacing", 7f,
                new ConfigDescription(
                    "Metres between inserted waypoints on a long straight segment. Smaller values " +
                    "give a smoother curve at a slightly higher movement cost.",
                    new AcceptableValueRange<float>(2f, 20f))));

            RouteVariety.Diagnostic = Mutators.Expose(Mutators.Feature.RouteVariety, "routeDiagnostic", Config.Bind(
                "Bot route variety", "Log diagnostics", false,
                "Logs how many routes were reshaped, how far they were bent, and how many points " +
                "had to be rejected for leaving the navmesh."));

            RagdollStance.Enabled = Config.Bind(
                "Ragdoll stance", "Enabled", true,
                "Master switch. An actor knocked over while crouched or prone goes back into that " +
                "stance when it gets up, instead of standing. Applies to the player and to bots.");

            RagdollStance.HoldSeconds = Mutators.Expose(Mutators.Feature.RagdollStance, "stanceHoldSeconds", Config.Bind(
                "Ragdoll stance", "Bot stance hold (seconds)", 2.5f,
                new ConfigDescription(
                    "How long a bot keeps the restored stance before its own AI stance logic takes " +
                    "over again. Without this the bot stands up on the very next frame, because the " +
                    "AI re-decides its stance every frame. The player is not affected - their " +
                    "crouch/prone toggle is simply restored.",
                    new AcceptableValueRange<float>(0f, 10f))));

            RagdollStance.Diagnostic = Mutators.Expose(Mutators.Feature.RagdollStance, "stanceDiagnostic", Config.Bind(
                "Ragdoll stance", "Log diagnostics", false,
                "Logs every stance restored after a ragdoll."));

            Compass.Enabled = Config.Bind(
                "Compass", "Enabled", true,
                "Shows a bearing strip at the top centre of the screen. It reads the facing of the " +
                "actor it is tracking, which defaults to the local player.");

            Compass.StripWidth = Mutators.Expose(Mutators.Feature.Compass, "compassStripWidth", Config.Bind(
                "Compass", "Strip width", 520f,
                new ConfigDescription(
                    "Width of the compass strip in pixels at 1080p. The HUD scales with resolution.",
                    new AcceptableValueRange<float>(240f, 1200f))));

            Lltb.Enabled = Config.Bind(
                "Long Live The Brotherhood", "Enabled", true,
                "Master switch. Holds the player's spawn until a full fire team is ready, forms the " +
                "squad, assigns roles from the player's weapon selection, and enables squad callouts.");

            Lltb.SquadSize = Mutators.Expose(Mutators.Feature.Brotherhood, "fireTeamSize", Config.Bind(
                "Long Live The Brotherhood", "Squad size", 4,
                new ConfigDescription(
                    "How many actors the player's fire team contains, including the player. The default " +
                    "is a four-man team: the player plus three bots.",
                    new AcceptableValueRange<int>(2, 8))), label: "Fire team size");

            Lltb.MaxWait = Mutators.Expose(Mutators.Feature.Brotherhood, "fireTeamMaxWait", Config.Bind(
                "Long Live The Brotherhood", "Give up waiting for squad after (seconds)", 0f,
                new ConfigDescription(
                    "By default the player waits for a full squad. If the wait stalls for about two waves " +
                    "or this time limit expires, the fire team can deploy with fewer members and draft " +
                    "living teammates. Deployment waits until a teammate is available when the team has eligible bots.",
                    new AcceptableValueRange<float>(0f, 600f))));

            Lltb.ThreatMemory = Mutators.Expose(Mutators.Feature.Brotherhood, "fireTeamThreatMemory", Config.Bind(
                "Long Live The Brotherhood", "Threat memory (seconds)", 45f,
                new ConfigDescription(
                    "How long the squad remembers an enemy it has not seen or been shot by. Squadmates only " +
                    "report what the squad does not know yet: a new enemy, fire from a new direction, an " +
                    "enemy that comes close or moves round the flank. A forgotten enemy is reported afresh.",
                    new AcceptableValueRange<float>(10f, 300f))));

            Lltb.RadioGap = Mutators.Expose(Mutators.Feature.Brotherhood, "fireTeamRadioGap", Config.Bind(
                "Long Live The Brotherhood", "Radio gap (seconds)", 4f,
                new ConfigDescription(
                    "At least this many seconds between two reports. Reports in between wait, the most " +
                    "important first, and are dropped if they wait more than 6 seconds.",
                    new AcceptableValueRange<float>(0f, 30f))));

            Lltb.CalloutRange = Mutators.Expose(Mutators.Feature.Brotherhood, "fireTeamCalloutRange", Config.Bind(
                "Long Live The Brotherhood", "Callout range (metres)", 300f,
                new ConfigDescription(
                    "Maximum range for infantry and ground vehicle reports. Aircraft need evidence of a nearby attack.",
                    new AcceptableValueRange<float>(50f, 2000f))));

            Lltb.ChatDuration = Mutators.Expose(Mutators.Feature.Brotherhood, "fireTeamChatDuration", Config.Bind(
                "Long Live The Brotherhood", "Chat line lifetime (seconds)", 24f,
                new ConfigDescription(
                    "How long a squad callout stays in the chat box.",
                    new AcceptableValueRange<float>(2f, 60f))));

            Lltb.RallySeconds = Mutators.Expose(Mutators.Feature.Brotherhood, "fireTeamRallySeconds", Config.Bind(
                "Long Live The Brotherhood", "Rally seconds", 5f,
                new ConfigDescription(
                    "How long a freshly spawned fire team holds a loose circle around its leader " +
                    "before it starts moving. 0 disables the rally.",
                    new AcceptableValueRange<float>(0f, 20f))));

            Lltb.Diagnostic = Mutators.Expose(Mutators.Feature.Brotherhood, "fireTeamDiagnostic", Config.Bind(
                "Long Live The Brotherhood", "Log diagnostics", false,
                "Logs spawn holds, squad composition, role assignment and every callout."));

            Lltb.CommandsEnabled = Mutators.Expose(Mutators.Feature.Brotherhood, "ordersCommandsEnabled", Config.Bind(
                "Fire team orders", "Enabled", true,
                "Enables fire team drills, the squad command wheel, and infantry hold and defend orders."),
                label: "Fire team orders enabled", header: "Fire Team Orders");

            Lltb.CommandMenuKey = Mutators.Expose(Mutators.Feature.Brotherhood, "ordersCommandMenuKey", Config.Bind("Fire team orders", "Command menu key",
                new KeyboardShortcut(KeyCode.B), "Open or close the squad command wheel."));
            Lltb.CommandMenuLayout = Mutators.Expose(Mutators.Feature.Brotherhood, "ordersCommandMenuLayout", Config.Bind("Fire team orders", "Command menu layout",
                "Cover,Support,Break,Regroup,HoldHere,HoldThere",
                "Six comma-separated actions clockwise from the top. Options: Cover, Support, Break, Regroup, HoldHere, HoldThere."));

            Lltb.CoverKey = Mutators.Expose(Mutators.Feature.Brotherhood, "ordersCoverKey", Config.Bind(
                "Fire team orders", "Cover me", new KeyboardShortcut(KeyCode.H),
                "Leaves the squad's riflemen on overwatch where they are and sends them the way the " +
                "player is going (the spot under the crosshair, or straight ahead). Press again to " +
                "recall them."), label: "Cover me key");

            Lltb.BreakKey = Mutators.Expose(Mutators.Feature.Brotherhood, "ordersBreakKey", Config.Bind(
                "Fire team orders", "Break contact", new KeyboardShortcut(KeyCode.J),
                "Runs the break-contact drill: the squad bounds back away from the enemy, one element " +
                "covering while the other moves, then rallies on the player."), label: "Break contact key");

            Lltb.CoverSeconds = Mutators.Expose(Mutators.Feature.Brotherhood, "ordersCoverSeconds", Config.Bind(
                "Fire team orders", "Riflemen cover for (seconds)", 120f,
                new ConfigDescription(
                    "The longest the riflemen will hold their overwatch after Cover me. They come " +
                    "back when the move is over - you have reached the point you named, or you have " +
                    "been standing still out in the open - and this only caps a move that never " +
                    "settles. Pressing the key again recalls them by bounds straight away.",
                    new AcceptableValueRange<float>(5f, 300f))));

            Lltb.CommandDiagnostic = Mutators.Expose(Mutators.Feature.Brotherhood, "ordersCommandDiagnostic", Config.Bind(
                "Fire team orders", "Log diagnostics", false,
                "Logs every drill: who holds where, who bounds where, and when a drill ends."));

            Lltb.VoiceEnabled = Config.Bind(
                "Squad voices", "Enabled", true,
                "Squadmates speak their chat lines through the local voice server while Squad Voices " +
                "is enabled on the AHEADS: The Brotherhood mutator.");
            Lltb.BeginVoiceWarmup(Config);

            Lltb.VoiceVolume = Mutators.Expose(Mutators.Feature.Voices, "voicesVoiceVolume", Config.Bind(
                "Squad voices", "Volume", 1f,
                new ConfigDescription("Volume of squad voices.", new AcceptableValueRange<float>(0f, 1f))), label: "Voice volume");

            Lltb.VoiceStressed = Mutators.Expose(Mutators.Feature.Voices, "voicesVoiceStressed", Config.Bind(
                "Squad voices", "Stressed reports", true,
                "Contact and incoming-fire reports are spoken in each actor's stressed voice, orders in " +
                "their calm one. Off: every line in the calm voice."));

            Lltb.VoiceOverlap = Mutators.Expose(Mutators.Feature.Voices, "voicesVoiceOverlap", Config.Bind(
                "Squad voices", "Overlapping voices", 3,
                new ConfigDescription(
                    "How many squadmates may talk on the radio at once. A firefight is " +
                    "loud; 1 plays one line at a time.",
                    new AcceptableValueRange<int>(1, 6))));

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

            Platoon.Range = Mutators.Expose(Mutators.Feature.Platoon, "platoonRange", Config.Bind(
                "Platoon coordination", "Platoon range (metres)", 400f,
                new ConfigDescription(
                    "Friendly squads whose leader is this close to you can be in your platoon: you hear them on " +
                    "the platoon net and they can answer your call for support.",
                    new AcceptableValueRange<float>(100f, 1500f))));

            Platoon.Squads = Mutators.Expose(Mutators.Feature.Platoon, "platoonSquads", Config.Bind(
                "Platoon coordination", "Platoon squads", 4,
                new ConfigDescription(
                    "Squads in the platoon, your own included: yours and the nearest others. The rest of the " +
                    "team is not on the net. A real platoon is 2 to 4 squads.",
                    new AcceptableValueRange<int>(Platoon.MinSquads, Platoon.MaxSquads))));

            Platoon.SupportKey = Mutators.Expose(Mutators.Feature.Platoon, "platoonSupportKey", Config.Bind(
                "Platoon coordination", "Call for support", new KeyboardShortcut(KeyCode.N),
                "Calls in the spot under your crosshair: the nearest free platoon squad answers and moves to " +
                "flank it, or says it is committed."), label: "Call for support key");

            Platoon.Diagnostic = Mutators.Expose(Mutators.Feature.Platoon, "platoonDiagnostic", Config.Bind(
                "Platoon coordination", "Log diagnostics", false,
                "Logs every platoon transmission and support call."));

            SquadMap.Enabled = Mutators.Expose(Mutators.Feature.Platoon, "platoonMapCallsigns", Config.Bind(
                "Platoon coordination", "Squad callsigns on map", true,
                "While the map is open, every friendly squad is named at its leader's position with " +
                "its callsign in NATO short form - Alpha-One is A1, Charlie-Two is C2 - the same name " +
                "the platoon net uses. Your own squad is boxed, and where your squad's order is taking " +
                "it is marked with a gold diamond and named under it; the compass points at the same " +
                "spot while the map is closed."));

            Suppression.Enabled = Config.Bind(
                "Suppression", "Enabled", true,
                "Master switch. Nearby rounds darken the edges of the screen and play positional " +
                "flybys. A nearby blast leaves a flash and afterimage, and bots are reluctant to " +
                "cross ground under fire. The feel settings are on the AHEADS: Suppression mutator.");

            Suppression.NearMissRadius = Mutators.Expose(Mutators.Feature.Suppression, "suppressionNearMissRadius", Config.Bind(
                "Suppression", "Near-miss radius (metres)", 7.5f,
                new ConfigDescription(
                    "Distance within which an exposed enemy round can startle the player. " +
                    "0 disables bullet suppression effects for the player.",
                    new AcceptableValueRange<float>(0f, 20f))));

            Suppression.ConcussionRadius = Mutators.Expose(Mutators.Feature.Suppression, "suppressionConcussionRadius", Config.Bind(
                "Suppression", "Concussion radius (metres)", 20f,
                new ConfigDescription(
                    "Ceiling on how far a blast can flash the screen. Each explosion's own damage " +
                    "radius decides its reach - a grenade is not treated as being the size of a " +
                    "shell - and this only caps it. Nothing flashes through a wall you are fully " +
                    "behind, and a blast too small to have a shock wave does nothing.",
                    new AcceptableValueRange<float>(1f, 100f))));

            Suppression.BotRadius = Mutators.Expose(Mutators.Feature.Suppression, "suppressionBotRadius", Config.Bind(
                "Suppression", "Bot fire-zone radius (metres)", 10f,
                new ConfigDescription(
                    "Maximum distance from recent enemy fire that bots consider for ducking " +
                    "or crossing a lane. 0 disables both bot reactions.",
                    new AcceptableValueRange<float>(0f, 40f))));

            Suppression.BotHold = Mutators.Expose(Mutators.Feature.Suppression, "suppressionBotHold", Config.Bind(
                "Suppression", "Bot reluctance (seconds)", 2.5f,
                new ConfigDescription(
                    "Maximum time a bot waits to cross a lane under sustained fire. " +
                    "0 disables crossing holds.",
                    new AcceptableValueRange<float>(0f, 15f))));

            Suppression.Diagnostic = Mutators.Expose(Mutators.Feature.Suppression, "suppressionDiagnostic", Config.Bind(
                "Suppression", "Log diagnostics", false,
                "Logs concussions, bots going to ground, and every advance a bot holds off."));

            Suppression.BotDownSeconds = Mutators.Expose(Mutators.Feature.Suppression, "suppressionBotDownSeconds", Config.Bind(
                "Suppression", "Bot time down (seconds)", 1.6f,
                new ConfigDescription(
                    "How long a bot stays low after close or sustained fire. Lighter fire " +
                    "clears sooner. 0 disables ducking under fire.",
                    new AcceptableValueRange<float>(0f, 10f))));

            Visor.Enabled = Config.Bind(
                "Harp visor", "Enabled", true,
                "Master switch. Marks visible enemies and your fire team. Both teams share fresh " +
                "sightings with nearby bots. The visor shows nearby contacts and marks team sightings " +
                "on the open minimap. Its feel settings are on the Harp Visor group of " +
                "the AHEADS: Vision Pro mutator.");

            Visor.SpottingRange = Mutators.Expose(Mutators.Feature.HarpVisor, "spottingRange", Config.Bind(
                "Harp visor", "Spotting range (metres)", 350f,
                new ConfigDescription(
                    "Enemies further away than this are not bracketed, however plainly you can see " +
                    "them. Nothing is marked without line of sight.",
                    new AcceptableValueRange<float>(0f, 2000f))), label: "Spotting range (m)");

            Visor.ToggleKey = Mutators.Expose(Mutators.Feature.HarpVisor, "visorToggleKey", Config.Bind("Harp visor", "Toggle key", new KeyboardShortcut(KeyCode.P),
                "Toggle visor display during play. Does not change the mutator or bot perception rules."));

            Visor.SquadRange = Mutators.Expose(Mutators.Feature.HarpVisor, "visorSquadRange", Config.Bind(
                "Harp visor", "Squad range (metres)", 400f,
                new ConfigDescription(
                    "How far away a squadmate is still marked. 0 turns the fire team markers off.",
                    new AcceptableValueRange<float>(0f, 2000f))));

            Visor.Diagnostic = Mutators.Expose(Mutators.Feature.HarpVisor, "visorDiagnostic", Config.Bind(
                "Harp visor", "Log diagnostics", false,
                "Logs the visor finding no camera, which happens for a frame or two while a level " +
                "is loading."));

            Milsim.Enabled = Mutators.Expose(Mutators.Feature.BotNavigation, "movementEnabled", Config.Bind(
                "Milsim movement", "Enabled", true,
                "Master switch. Bots move like a trained section: squads advance by bounds under " +
                "fire, walk instead of sprinting into a fight, check their corners and keep their " +
                "spacing. Its feel settings are on the Bot Navigation group of the AHEADS: Bot " +
                "Mechanics mutator, which also switches it on for a match."), label: "Movement doctrine enabled", header: "Milsim Movement");

            Milsim.Bound = Mutators.Expose(Mutators.Feature.BotNavigation, "movementBound", Config.Bind(
                "Milsim movement", "Bound by fire teams", true,
                "Under contact an advancing squad splits into two elements: one bounds forward " +
                "while the other holds and covers, then they swap. The squad leader always keeps " +
                "walking. Off makes squads advance as one group."));

            Milsim.NoSprintRange = Mutators.Expose(Mutators.Feature.BotNavigation, "movementNoSprintRange", Config.Bind(
                "Milsim movement", "Walk inside (metres)", 120f,
                new ConfigDescription(
                    "A bot stops sprinting once a target it has seen is closer than this, and while " +
                    "it is taking fire. Sprinting is for crossing ground nobody is shooting at. 0 " +
                    "turns the limit off.",
                    new AcceptableValueRange<float>(0f, 600f))));

            Milsim.Diagnostic = Mutators.Expose(Mutators.Feature.BotNavigation, "movementDiagnostic", Config.Bind(
                "Milsim movement", "Log diagnostics", false,
                "Logs bots bounding and bots checking corners."));

            NerveSystem.Enabled = Config.Bind(
                "Nerve system", "Enabled", true,
                "Master switch. What the player feels rather than what the bots do. It starts with " +
                "dying: being killed closes the edges of the screen in to black instead of cutting " +
                "the view away, and the black lifts after a moment - or holds until the next spawn. " +
                "The look settings are on the AHEADS: Nerve System mutator.");

            Fx.Enabled = Config.Bind(
                "Explosion FX", "Enabled", true,
                "Master switch. Blasts get a flash, a fireball that rises and cools, a shockwave, " +
                "sparks, debris and smoke that hangs where the explosion went off; a close one " +
                "whites out the screen, shakes the camera and lights the ground. Drawn on top of the " +
                "game's own explosion. The size, the smoke and the shake are on the AHEADS: FX " +
                "mutator.");

            Inventory.Enabled = Config.Bind(
                "Inventory system", "Enabled", true,
                "Master switch for the backpack, nearby loot, quick weapon pickup and bot kit drops. " +
                "Controls and item lifetime are on the AHEADS: Inventory mutator.");
            Inventory.RegisterBuiltInItems();

            ViewControls.LookKey = Mutators.Expose(Mutators.Feature.ViewControls, "freelookKey",
                Config.Bind("View controls", "Freelook key", new KeyboardShortcut(KeyCode.Mouse4),
                    "Hold while on foot to look around without turning the weapon."));
            WeaponHandling.BlindKey = Mutators.Expose(Mutators.Feature.WeaponHandling, "blindFireKey",
                Config.Bind("Weapon handling", "Blind fire key", new KeyboardShortcut(KeyCode.X),
                    "Hold while crouched or prone to raise the weapon."));
            WeaponHandling.SteadyKey = Mutators.Expose(Mutators.Feature.WeaponHandling, "steadyAimKey",
                Config.Bind("Weapon handling", "Steady aim key", new KeyboardShortcut(KeyCode.Mouse3),
                    "Hold while aiming to steady the weapon. Uses stamina if the stamina mutator is active."));

            Penetration.Enabled = Config.Bind(
                "Shoot through walls", "Enabled", true,
                "Master switch. A round that hits cover it can get through keeps going instead of " +
                "stopping at it, with less energy on the far side: fences, glass and thin walls cost " +
                "a rifle little, thick masonry stops it, and a rocket passes a fence and detonates " +
                "on the wall behind. How hard rounds hit the world is on the AHEADS: Shoot Through " +
                "Walls mutator.");

            var awake = AccessTools.Method(typeof(GameManager), "Awake");
            var afterAwake = AccessTools.Method(typeof(MissionGunnerPlugin), "AfterGameManagerAwake");
            _workshopBootstrap.Patch(awake, postfix: new HarmonyMethod(afterAwake));
            if (GameManager.instance != null) { CheckWorkshopAtStartup(); }
        }

        private static void AfterGameManagerAwake()
        {
            if (Instance != null) { Instance.CheckWorkshopAtStartup(); }
        }

        private void CheckWorkshopAtStartup()
        {
            if (_workshopChecked) { return; }
            _workshopChecked = true;
            _workshopAccount = WorkshopAccess.SubscribedAccount();
            if (_workshopAccount == 0)
            {
                Logger.LogWarning("AHEADS is inactive. Subscribe to AHEADS DE on Steam Workshop and restart Ravenfield.");
                return;
            }

            try { StartRuntime(); }
            catch (Exception e)
            {
                Logger.LogError("AHEADS could not start: " + e);
                DisableRuntime();
            }
        }

        private void StartRuntime()
        {
            Logger.LogInfo("Mission Gunner loaded. AHEADS DE Workshop subscription verified.");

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
            ViewControls.Attach();

            HudRunner.Create();
            VegetationRunner.Create();
            Mutators.ProbeGpus(Lltb.VoiceDevicesExe);
            Application.quitting += Lltb.StopVoice;
        }

        private void OnDestroy()
        {
            _workshopBootstrap.UnpatchSelf();
            if (_workshopAccount != 0) { DisableRuntime(); }
            if (Instance == this) { Instance = null; }
        }

        private void Update()
        {
            if (_workshopAccount == 0 || Time.realtimeSinceStartup < _nextWorkshopCheck) { return; }
            _nextWorkshopCheck = Time.realtimeSinceStartup + 2f;
            if (_workshopAccount == WorkshopAccess.SubscribedAccount()) { return; }
            Logger.LogWarning("AHEADS stopped because the active Steam account no longer has the required subscription. Restart Ravenfield after subscribing.");
            DisableRuntime();
        }

        private void DisableRuntime()
        {
            _workshopAccount = 0;
            _harmony.UnpatchSelf();
            SceneManager.sceneLoaded -= OnSceneLoaded;
            Application.quitting -= Lltb.StopVoice;
            Lltb.StopVoice();
            Mutators.RemoveFromPicker();
            ViewControls.Detach();
            EarPro.Reset();
            Suppression.Reset();
            NerveSystem.Reset();
            WeaponHandling.Reset();
            Injuries.Reset();
            Stamina.Reset();
            Inventory.Reset();
            FieldMap.Close();
            HudRunner.Destroy();
            VegetationRunner.Destroy();
        }

        private static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            try
            {
                ResetSceneState();
            }
            catch (Exception e)
            {
                // A failing mod reset must allow Ravenfield's scene-loaded handler to run.
                Log.LogError("scene reset failed for " + scene.name + ": " + e);
            }
        }

        private static void ResetSceneState()
        {
            // Bot sight memory must not survive into a new level.
            Concealment.ResetSight();
            GrassCover.Reset();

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
            SquadPerception.Reset();
            Milsim.Reset();
            Stamina.Reset();
            Injuries.Reset();
            ViewControls.Reset();
            WeaponHandling.Reset();
            NerveSystem.Reset();
            Fx.Reset();
            Inventory.Reset();
            Penetration.Reset();
            BotDirector.Reset();
            SquadMap.Reset();
            FieldMap.Close();

            // Squad callsigns are handed out per squad object; the squads belong to the old level.
            Callsigns.Reset();

            // The vegetation objects registered by the culler belong to the old level.
            VegetationCuller.Reset();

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

            // Every vegetation object the culler manages is registered here, then refreshed
            // incrementally as MapMagic streams the rest in.
            VegetationCuller.ScanScene();
            VegetationCuller.Tick();
        }

        internal static void ConfigureLodDisable(LodDisable lodDisable)
        {
            // This pass disables a LODGroup once the camera is past maxDist, and a disabled group
            // stops culling its other levels - it draws all of them at once. That is the behaviour
            // this feature exists to fix, so the pass is switched off while the culler owns the
            // vegetation.
            //
            // Disabling the component does not stop a pass that is already running, so the pool
            // walk is stopped outright and its distance pushed out of reach in case anything
            // restarts it. Left at its 500 m default it would fight the distance bands.
            lodDisable.StopAllCoroutines();
            lodDisable.processing = false;
            lodDisable.maxDist = 1e6f;
            lodDisable.enabled = false;
        }
    }
}
