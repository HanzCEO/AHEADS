using System;
using System.Collections.Generic;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Fire team orders: the two drills the player gives the fire team by voice.
    ///
    /// The game's squad command wheel only has whole-squad orders - attack, defend, move, mount,
    /// dismount - so the player can either take the team everywhere with them or leave all of it
    /// somewhere. A fire team leader's two other options are missing, and they are the two a section
    /// actually uses:
    ///
    ///   * <b>Cover me.</b> "I'm going [somewhere], riflemen stay and cover me." The riflemen and the
    ///     automatic rifleman - the squad's base of fire - take cover where they stand, facing the
    ///     fight, and hold while the player moves with the leader and the specialists. They are
    ///     recalled after the configured time, or at once by pressing the key again.
    ///   * <b>Break contact.</b> The drill, not a retreat: "Break contact!", "<i>Set!</i>",
    ///     "<i>On!</i>". One element takes cover and covers, the other bounds back, they leapfrog
    ///     away from the enemy, and the drill ends with the team rallied on the player.
    ///
    /// Both are built on one fact about the game: a bot whose
    /// <c>isDefaultMovementOverridden</c> is set ignores every path request except the ones passed
    /// with <c>isMovementOverride</c> - its own follower logic, combat movement, cover reactions,
    /// anti-stuck repaths, all of it. That is the switch the spawn rally uses to hold a team in its
    /// ring. Here it is the drill's own channel: while it is set the squad's formation logic cannot
    /// drag a rifleman off his cover, and <see cref="Bound"/> and <see cref="HoldAtCover"/> are the
    /// only things that move him.
    ///
    /// Two things fall out of that and are handled here:
    ///   * The switch is a lease with an expiry, like the rally's, because a drill that fails
    ///     halfway must not leave a squadmate frozen for the rest of the match. See
    ///     <see cref="ReleaseExpired"/>.
    ///   * Everything that would otherwise decide this bot's movement is told to stand down for the
    ///     duration: <see cref="Drilling"/> is read by the rally's safety net, by the movement
    ///     director, by the bounding doctrine and by the temporary-cover reaction.
    /// </summary>
    internal static partial class Lltb
    {
        internal static Mutators.Setting<bool> CommandsEnabled;
        internal static Mutators.Setting<float> CoverSeconds;
        internal static Mutators.Setting<bool> CommandDiagnostic;

        private enum Drill
        {
            None,
            Cover,
            Break,
            Peel,
            LeaderCover,
            Support,
            Consolidate,
            Position
        }

        /// <summary>The line a drill says as it ends, if any.</summary>
        private enum DrillLine
        {
            None,
            Regroup,
            BreakDone
        }

        /// <summary>
        /// A squadmate a drill is moving or holding, and when that ends. <see cref="Point"/> is only
        /// read while <see cref="Moving"/>: a holding bot is not re-issued a destination, it is left
        /// where it took cover.
        /// </summary>
        private sealed class FieldCommand
        {
            internal AiActorController Ai;
            internal float Until;
            internal Vector3 Point;
            internal bool Moving;
            internal bool WatchLane;
            internal Vector3 Lane;
            internal Vector3 HoldOrigin;
            internal Vector3 CoverThreat;
            internal CoverPoint FailedCover;
            internal float NextCoverCheck;
            internal bool Sheltered;
            internal float CoverReach;
            internal float NextMoveCheck;
            internal int MoveAttempts;
            internal float LastProgress;
            internal Vector3 ProgressPosition;
            internal bool FellShort;
        }

        private const float AimRange = 800f;
        private const float NameRange = 40f;          // how close a point has to be to be named
        private const float BoundStep = 18f;          // metres between two bounds
        private const float BoundLateral = 6f;        // each bound is offset to a side, so the route is not a straight line
        private const int MaxBounds = 6;              // hard limit: six bounds is a long way out of a fight
        private const float BoundArrived = 3f;
        private const float HoldCoverReach = 12f;
        private const float HoldCoverCheck = 2f;
        private const float MinPhase = 0.8f;          // no phase is shorter than this
        private const float SetSeconds = 1.6f;        // a covering element gets set
        private const float BoundSeconds = 6f;        // a bound that is not done by then is left
        private const float BreakSeconds = 80f;       // hard end of the whole drill, a safety net and nothing else
        private const float BreakQuiet = 2.5f;        // fire has to have lifted this long to call contact broken
        private const float CoverStillSeconds = 3.5f; // the player standing still this long ends the move
        private const float CoverArrived = 10f;       // or reaching the spot under the crosshair
        private const float PeelSeconds = 20f;        // hard end of the recall
        private const float PeelBoundSeconds = 5f;
        private const float TickGap = 0.2f;

        // The leader's own cover order: how often the AI leader may call one, how long the base of
        // fire holds, and how often the trigger is looked at.
        private const float LeaderCoverCooldown = 45f;
        private const float LeaderCoverSeconds = 25f;
        private const float LeaderCoverCheck = 0.5f;

        // The advance the order is covering: how far the leader bounds each time, and how often it
        // is given the next one. A fire team does not walk its leader forward and leave him there.
        private const float LeaderBoundMetres = 20f;
        private const float LeaderReboundSeconds = 7f;

        private static readonly List<FieldCommand> Commands = new List<FieldCommand>();
        private static readonly List<AiActorController> Holders = new List<AiActorController>();
        private static readonly List<AiActorController> First = new List<AiActorController>();
        private static readonly List<AiActorController> Second = new List<AiActorController>();
        private static readonly List<Vector3> BreakPoints = new List<Vector3>();

        private static Drill _drill;
        private static Squad _drillSquad;
        private static float _drillUntil;
        private static float _nextDrillTick;
        private static int _drillSerial;
        private static int _drillStrength;

        private static int _breakPhase;
        private static float _breakPhaseStart;
        private static Vector3 _breakThreat;
        private static int _breakBounds;
        private static float _breakQuietSince;

        private static bool _coverMarked;
        private static bool _coverMarkFar;
        private static bool _coverMoved;
        private static Vector3 _coverMark;
        private static Vector3 _coverStart;
        private static Vector3 _coverLastPlayer;
        private static float _coverStillSince;

        private static int _peelPhase;
        private static float _peelPhaseStart;
        private static Vector3 _peelThreat;

        private static string _drillStatus;
        private static int _loggedCommands;
        private static float _lastNoDrillLog = -999f;

        // The AI leader's own cover order, which is a different thing from the player's key: the
        // leader names the base of fire and holds it while it advances.
        private static float _nextLeaderCoverCheck;
        private static float _lastLeaderCover = -999f;
        private static int _leaderCoverSerial;

        // The element the leader takes with it - itself and the specialists - and where it is going.
        private static readonly List<AiActorController> LeaderMovers = new List<AiActorController>();
        private static Vector3 _leaderAdvance;
        private static float _leaderReboundAt;

        // Several ways of saying each line, so two drills in a row do not sound the same. A drill is
        // the line the player hears most often, so each of these has a long list: the same sentence
        // twice in a match is the thing that makes a voice sound like a sound effect.
        private static readonly PhraseSet CoverMeCall = new PhraseSet(
            "I'm going {0}, riflemen stay and cover me!",
            "Riflemen, hold here and cover me, I'm going {0}!",
            "Moving to {0}. Riflemen, stay on overwatch and cover me!",
            "I'm going {0}. Riflemen, cover me from here!",
            "Riflemen, cover me, I'm going {0}!",
            "Heading for {0}! Riflemen, hold and cover!",
            "I'm on {0}. Riflemen, keep them off me!",
            "Riflemen, watch my move, I'm going {0}!",
            "Going to {0}! Riflemen, cover me!",
            "Riflemen, stay set, I'm going {0}!",
            "On the move to {0}. Riflemen, cover me!",
            "I'm taking {0}. Riflemen, hold this ground and cover!");

        private static readonly PhraseSet CoverMeCallNoTarget = new PhraseSet(
            "I'm moving up, riflemen stay and cover me!",
            "Riflemen, hold here and cover my move!",
            "I'm moving! Riflemen, cover me from here!",
            "Riflemen, cover me, I'm moving up!",
            "I'm pushing forward, riflemen cover me!",
            "Riflemen, stay put and cover my move!",
            "Riflemen, hold what you've got, I'm moving!",
            "Cover me, riflemen, I'm pushing!",
            "Riflemen, keep them off me, I'm moving!",
            "I'm going up! Riflemen, cover me!");

        private static readonly PhraseSet CoverMeAnswer = new PhraseSet(
            "Copy, we've got you covered!",
            "Roger, we're set. Go, we've got you!",
            "Copy that, covering you. Move!",
            "We're set on you, go!",
            "Roger, covering!",
            "We've got you, go!",
            "Copy, cover fire coming!",
            "Wilco, you're covered, move!",
            "Set, covering your move!",
            "Copy, we're on them, go!",
            "Roger, we've got you, move up!",
            "Copy, covering! Go!",
            "Roger, we're on them, move!");

        private static readonly PhraseSet RegroupCall = new PhraseSet(
            "On me, rally up!",
            "Come on, on me!",
            "We're done here, on me!",
            "Rally on me!",
            "Everybody on me!",
            "Back to me, rally up!",
            "All right, on me, form up!",
            "Squad, on me!",
            "That's enough, on me!",
            "Rally up, on me!",
            "Come on, back to me!");

        private static readonly PhraseSet BreakContactCall = new PhraseSet(
            "Break contact!",
            "Break contact! We're falling back!",
            "Breaking contact. Fall back!",
            "Breaking contact, back to the last bound!",
            "Peel off, break contact!",
            "Break contact, on me, back!",
            "We're breaking contact, move!",
            "Break contact, get back!",
            "That's too much, break contact!");

        private static readonly PhraseSet BreakContactAck = new PhraseSet(
            "Copy, break contact! First team, set!",
            "Roger, breaking contact! First team, set and cover!",
            "Break contact! First team, get set!",
            "Copy, covering! Peel back!",
            "Breaking! First team, cover us!",
            "Copy, we're peeling. First team, set!",
            "Wilco, break contact. First team, hold them!",
            "Roger, break contact, first team set!",
            "Copy, breaking! First team, set!",
            "Roger, peel back! First team, cover!",
            "Break contact, first team, hold them!");

        private static readonly PhraseSet SetCall = new PhraseSet(
            "Set!",
            "Set, covering!",
            "Set! We've got them!",
            "Set, laying it down!",
            "Set here, go!",
            "I'm set, move!",
            "Set, we're up!",
            "Set! Bring it back!",
            "Set, covering your move!",
            "Set! Go!",
            "We're set!",
            "Set, I have them!");

        private static readonly PhraseSet OnCall = new PhraseSet(
            "On!",
            "On, moving!",
            "On! Bound back!",
            "On, coming through!",
            "On, bounding!",
            "On, past you!",
            "On, moving back!",
            "On! I'm with you!",
            "On, passing you now!",
            "On, going!",
            "On, moving past!",
            "On, I'm across!");

        private static readonly PhraseSet OnOtherCall = new PhraseSet(
            "First team, on!",
            "First team, on me, move!",
            "First team, go, on!",
            "First team, moving!",
            "First team, on, go!",
            "First team, bounding back!",
            "First team, on you, move!",
            "First team, we're on!",
            "First team, up and moving!",
            "First team, on, coming through!",
            "First team, we're going!",
            "First team, on now!");

        private static readonly PhraseSet BreakDone = new PhraseSet(
            "Contact broken! On me!",
            "We're clear! On me, rally up!",
            "That's it, we're clear! On me!",
            "Contact broken, on me!",
            "We're clear, rally on me!",
            "Clear! Everybody on me!",
            "Contact broken! Rally up!",
            "That's us clear, on me!",
            "Nobody behind us. On me!",
            "Clear, on me, rally up!",
            "Contact broken, we're clear! On me!");

        private static readonly PhraseSet BreakAllPresent = new PhraseSet(
            "Contact broken, all present! On me!",
            "We're clear, everybody's up! On me!",
            "Contact broken, squad's whole! On me!",
            "Contact broken, all present!",
            "We're clear, everybody's up, on me!",
            "Contact broken, all accounted for!",
            "Everyone up, contact broken!",
            "All present, on me!",
            "Contact broken, nobody missing!",
            "Contact broken, all present, rally up!",
            "Everybody up, we're clear!");

        // The AI leader's cover order. The base of fire is addressed by role - "Rifleman" - and never
        // by name: a squad leader tells his riflemen to hold, and whoever is saying the line already
        // has their own name on it. Singular when the player is the only one holding, plural when
        // there is a bot rifleman holding with them.
        private static readonly PhraseSet LeaderCoverRiflemen = new PhraseSet(
            "Riflemen, hold! Cover me, I'm pushing forward!",
            "Riflemen, hold here and cover my move, I'm pushing up!",
            "Riflemen, set here! Cover me, I'm pushing forward!",
            "Riflemen, hold! I'm pushing forward!",
            "Riflemen, cover me, I'm pushing up!",
            "Riflemen, hold here, cover my move!",
            "Riflemen, stay set, I'm moving up!",
            "Keep them off me, riflemen, I'm pushing!",
            "Riflemen, hold your ground, I'm moving!",
            "Riflemen, cover me. Going forward!");

        private static readonly PhraseSet LeaderCoverRifleman = new PhraseSet(
            "Rifleman, hold! Cover me, I'm pushing forward!",
            "Rifleman, hold here and cover my move!",
            "Rifleman, set here and cover me, I'm pushing up!",
            "Rifleman, hold! I'm pushing forward!",
            "Rifleman, cover me, I'm moving up!",
            "Rifleman, stay set, cover my move!",
            "Rifleman, keep them off me, I'm pushing!",
            "Rifleman, hold here, I'm moving!",
            "Rifleman, cover me. Going forward!");

        private static void ResetCommands()
        {
            CloseCommandMenu();
            if (_commandView != null) { _commandView.Overlay.Destroy(); _commandView = null; }
            ReleaseCommands();
            Holders.Clear();
            First.Clear();
            Second.Clear();
            BreakPoints.Clear();
            _drill = Drill.None;
            _drillSquad = null;
            _drillUntil = 0f;
            _nextDrillTick = 0f;
            _drillSerial = 0;
            _drillStrength = 0;
            _breakPhase = 0;
            _breakPhaseStart = 0f;
            _breakBounds = 0;
            _breakQuietSince = 0f;
            _coverMarked = false;
            _coverMarkFar = false;
            _coverMoved = false;
            _coverMark = Vector3.zero;
            _coverStart = Vector3.zero;
            _coverLastPlayer = Vector3.zero;
            _coverStillSince = 0f;
            _peelPhase = 0;
            _peelPhaseStart = 0f;
            _peelThreat = Vector3.zero;
            _nextLeaderCoverCheck = 0f;
            _lastLeaderCover = -999f;
            _leaderCoverSerial = 0;
            LeaderMovers.Clear();
            _leaderAdvance = Vector3.zero;
            _leaderReboundAt = 0f;
            _lastNoDrillLog = -999f;
            _drillStatus = null;
        }

        /// <summary>
        /// Called from <see cref="Tick"/> before anything is throttled: the keys are read every
        /// frame, so a tap cannot fall between two of the 0.2 s housekeeping passes.
        /// </summary>
        internal static void TickCommands()
        {
            try
            {
                RunCommands();
            }
            catch (Exception e)
            {
                // A drill bug must not take the squad radio down with it, and a squadmate left
                // holding the movement override would be frozen for the rest of the match.
                if (_loggedCommands++ < 5)
                {
                    MissionGunnerPlugin.Log.LogWarning("lltb: drill: " + e);
                }

                EndDrill(DrillLine.None);
            }
        }

        private static void RunCommands()
        {
            TickCommandMenu();
            if (!On)
            {
                if (_drill != Drill.None || Commands.Count > 0)
                {
                    EndDrill(DrillLine.None);
                }

                return;
            }

            var player = LocalPlayer.actor;
            if (player == null || player.dead || GameManager.instance == null)
            {
                if (_drill != Drill.None)
                {
                    EndDrill(DrillLine.None);
                }

                return;
            }

            if (CommandsEnabled.Value && HudLayers.GameplayInputAvailable)
            {
                if (AheadsInput.Pressed(AheadsInput.Action.SupportGunner)) { AssignSupport(); }
                else if (AheadsInput.Pressed(AheadsInput.Action.Cover)) { CoverMe(); }
                if (AheadsInput.Pressed(AheadsInput.Action.BreakContact)) { BreakContact(); }
            }

            ReleaseExpired();

            if (_drill == Drill.None)
            {
                // The AI leader gives the same order to its own base of fire. It only ever starts a
                // drill when the player has not, so the two never fight over the same squadmates.
                TickLeaderBreakContact();
                if (_drill == Drill.None) { TickLeaderCoverOrders(); }
                return;
            }

            if (Time.time < _nextDrillTick)
            {
                return;
            }

            _nextDrillTick = Time.time + TickGap;

            var squad = PlayerSquad();
            if (squad == null || squad != _drillSquad || player.IsSeated() || squad.HasSquadVehicle())
            {
                EndDrill(DrillLine.None);
                return;
            }

            if (_drill == Drill.Position && (!CommandsEnabled.Value || !squad.HasPlayerLeader()))
            {
                EndDrill(DrillLine.None);
                return;
            }

            foreach (var command in Commands)
            {
                if (!command.Moving) { CheckHeldCover(command); }
            }

            if (_drill == Drill.Position)
            {
                TickPositionOrders();
                return;
            }

            if (_drill == Drill.Cover)
            {
                TickCover();
                return;
            }

            if (_drill == Drill.Break)
            {
                TickBreak();
                return;
            }

            if (_drill == Drill.LeaderCover)
            {
                if (Time.time >= _drillUntil)
                {
                    BeginConsolidation();
                    return;
                }

                TickLeaderAdvance();
                return;
            }

            if (_drill == Drill.Support)
            {
                TickSupport();
                return;
            }
            if (_drill == Drill.Consolidate)
            {
                TickConsolidation();
                return;
            }

            TickPeel();
        }

        private static void AssignSupport()
        {
            var squad = PlayerSquad();
            var player = LocalPlayer.actor;
            if (squad == null || player == null || !squad.HasPlayerLeader()) { NoDrill("only the leader assigns support"); return; }
            Vector3 point;
            if (!AimMark(out point))
            {
                NoDrill("aim at a reachable support position");
                return;
            }
            AssignSupport(squad, point, Forward());
        }

        private static AiActorController SupportRifleman(Squad squad)
        {
            foreach (var ai in squad.aiMembers)
            {
                if (!Usable(ai)) { continue; }
                SquadRole role;
                if (!Roles.TryGetValue(ai.actor.actorIndex, out role)) { role = DetectRole(ai.actor); }
                if (role == SquadRole.AutomaticRifleman) { return ai; }
            }
            return null;
        }

        private static bool AssignSupport(Squad squad, Vector3 point, Vector3 direction)
        {
            var support = SupportRifleman(squad);
            if (support == null || !Tactics.SnapToNavmesh(ref point))
            {
                NoDrill(support == null ? "no support rifleman available" : "choose a reachable support position");
                return false;
            }
            ReleaseRally();
            if (_drill != Drill.None) { EndDrill(DrillLine.None); }
            _drill = Drill.Support;
            _drillSquad = squad;
            _drillSerial++;
            _drillUntil = Time.time + Mathf.Clamp(CoverSeconds.Value, 5f, 300f);
            _drillStatus = "SUPPORT MOVING";
            Bound(support, point, _drillUntil);
            var command = CommandFor(support);
            command.WatchLane = true;
            direction = direction.ToGround();
            if (direction.sqrMagnitude < 1f) { direction = Forward(); }
            command.Lane = point + direction.normalized * 100f;
            PlayerChat("Support rifleman, move to " + WhereWords(point) + " and watch ahead!", true);
            return true;
        }

        internal static bool TryGetSupportPosition(Squad squad, out Vector3 point)
        {
            point = Vector3.zero;
            if (!On || _drill != Drill.Support || _drillSquad != squad || Commands.Count == 0) { return false; }
            point = Commands[0].Point;
            return true;
        }

        internal static bool CanOrderFromMap()
        {
            var player = LocalPlayer.actor;
            var squad = PlayerSquad();
            return On && CommandsEnabled.Value && (SquadMap.CommanderMapOpen || FieldMap.Open) &&
                !GameManager.IsPaused() && !GameManager.gameplayIsFrozen && !PlayerView.Spectating() &&
                player != null && !player.dead && squad != null && !squad.disbanded &&
                squad.HasPlayerLeader() && squad.aiMembers.Count > 0;
        }

        internal static bool CanAssignMapSupport()
        {
            return CanOrderFromMap() && !LocalPlayer.actor.IsSeated() && !PlayerSquad().HasSquadVehicle() &&
                SupportRifleman(PlayerSquad()) != null;
        }

        internal static bool AssignMapSupport(Vector3 point)
        {
            return CanAssignMapSupport() && AssignSupport(PlayerSquad(), point, point - LocalPlayer.actor.Position());
        }

        internal static void BeforePlayerOrder(string method, object[] arguments)
        {
            var squad = PlayerSquad();
            if (!On || squad == null || !squad.HasPlayerLeader()) { return; }
            ReleaseRally();
            if (_drill != Drill.None) { EndDrill(DrillLine.None); }

            if (method == "SquadOrderRegroup")
            {
                RegroupPlayerMembers(squad);
            }

            if (!CanOrderFromMap()) { return; }
            switch (method)
            {
                case "SquadOrderGoto":
                    PlayerChat("Squad, move to " + WhereWords((Vector3)arguments[0]) + "!", true);
                    break;
                case "SquadOrderAttack":
                    PlayerChat("Squad, attack " + (PlaceNames.Of((SpawnPoint)arguments[0]) ?? "the marked objective") + "!", true);
                    break;
                case "SquadOrderDefend":
                    PlayerChat("Squad, defend " + (PlaceNames.Of((SpawnPoint)arguments[0]) ?? "the marked objective") + "!", true);
                    break;
                case "SquadOrderRegroup":
                    PlayerChat(RegroupCall.Pick(), true);
                    break;
            }
        }

        internal static void BeforePlayerMove(Squad squad)
        {
            if (!On || squad == null || squad != PlayerSquad() || !squad.HasPlayerLeader()) { return; }
            ReleaseRally();
            if (_drill != Drill.None) { EndDrill(DrillLine.None); }
            foreach (var ai in squad.aiMembers)
            {
                if (ai == null || ai.actor == null || ai.actor.dead || ai.IsEnteringVehicle() ||
                    ai.IsFollowingScriptedPath() || ai.isDefaultMovementOverridden) { continue; }
                // Vanilla marks this after Goto. Set it first so BotNav accepts the one-shot path.
                BotNav.StopMovement(ai);
                ai.MarkCompletingPlayerMoveOrder();
            }
        }

        private static void TickSupport()
        {
            if (Time.time >= _drillUntil || Commands.Count == 0) { BeginConsolidation(); return; }
            var command = Commands[0];
            if (!Usable(command.Ai)) { EndDrill(DrillLine.None); return; }
            if (command.Moving)
            {
                if ((command.Ai.actor.Position() - command.Point).ToGround().sqrMagnitude > BoundArrived * BoundArrived)
                {
                    Reissue(new List<AiActorController> { command.Ai });
                    return;
                }
                HoldAtCover(command.Ai, command.Lane - command.Ai.actor.Position(), _drillUntil);
                _drillStatus = "SUPPORT COVERING";
            }
        }

        internal static bool TryGetSupportLane(AiActorController ai, out Vector3 point)
        {
            point = Vector3.zero;
            var command = FindCommand(ai);
            if (command == null || !command.WatchLane || command.Moving || Time.time >= command.Until) { return false; }
            point = command.Lane;
            return true;
        }

        private static void BeginConsolidation()
        {
            var squad = _drillSquad;
            var leader = squad != null ? squad.Leader() : null;
            if (leader == null || leader.actor == null || leader.actor.dead) { EndDrill(DrillLine.None); return; }
            ReleaseCommands();
            if (squad.HasPlayerLeader())
            {
                squad.Regroup();
                RegroupPlayerMembers(squad);
                if (StrategyUi.instance != null) { StrategyUi.HideSquadOrderMarker(); }
            }
            _drill = Drill.Consolidate;
            _drillUntil = Time.time + 45f;
            _drillStatus = "CONSOLIDATE ON LEADER";
            SayLeader("consolidate", "Consolidate! Return to formation on the leader!");
        }

        private static void RegroupPlayerMembers(Squad squad)
        {
            foreach (var ai in squad.aiMembers)
            {
                if (!Usable(ai) || ai.IsEnteringVehicle() || ai.IsFollowingScriptedPath() ||
                    ai.isDefaultMovementOverridden) { continue; }
                if (ai.isCompletingPlayerMoveOrder) { BotNav.StopMovement(ai); }
                ai.isCompletingPlayerMoveOrder = false;
                ai.LeaveCover();
            }
        }

        private static void TickConsolidation()
        {
            var leader = _drillSquad != null ? _drillSquad.Leader() : null;
            var player = LocalPlayer.actor;
            if (leader == null || leader.actor == null || leader.actor.dead || player == null || player.dead)
            {
                EndDrill(DrillLine.None);
                return;
            }
            bool together = (leader.actor.Position() - player.Position()).ToGround().sqrMagnitude <= 12f * 12f;
            foreach (var ai in _drillSquad.aiMembers)
            {
                if (Usable(ai) && (leader.actor.Position() - ai.actor.Position()).ToGround().sqrMagnitude > 12f * 12f)
                {
                    together = false;
                }
            }
            if (together || Time.time >= _drillUntil) { EndDrill(DrillLine.Regroup); }
        }

        internal static bool HoldingForConsolidation(AiActorController ai)
        {
            return _drill == Drill.Consolidate && _drillSquad != null &&
                _drillSquad.Leader() == ai && !_drillSquad.IsTakingFire() &&
                !CalloutContext.HasRelevantContact(_drillSquad);
        }

        // ------------------------------------------------------------------ cover me

        /// <summary>
        /// "Riflemen, stay and cover me." The base of fire takes cover where it stands, facing the
        /// squad's fight (or the ground the player is walking into when nothing has been seen), and
        /// holds while the player moves. The leader and the specialists go with the player: a
        /// section that leaves its leader behind has nobody to run the next bound.
        /// </summary>
        private static void CoverMe()
        {
            if (_drill == Drill.Support)
            {
                BeginConsolidation();
                return;
            }
            if (_drill == Drill.Cover)
            {
                // Recalled: the riflemen do not just stand up and walk back in a crowd. They come
                // back by bounds, half the base of fire covering while the other half moves.
                BeginPeel();
                return;
            }

            // Only one drill at a time: the other one is abandoned where it stands.
            if (_drill != Drill.None)
            {
                EndDrill(DrillLine.None);
            }

            var squad = PlayerSquad();
            var player = LocalPlayer.actor;
            if (squad == null || player == null)
            {
                NoDrill("no fire team");
                return;
            }

            if (_rallyRoutine != null)
            {
                NoDrill("the team is still rallying after its spawn");
                return;
            }

            Holders.Clear();
            FillHolders(squad, Holders);
            if (Holders.Count == 0)
            {
                NoDrill("no rifleman to hold (the squad has " + squad.aiMembers.Count + " AI members)");
                return;
            }

            Vector3 mark;
            bool aimed = AimMark(out mark);
            Vector3 objective = aimed ? mark : player.Position() + Forward() * 80f;

            // What the riflemen expect to be shot at from: the enemy the squad is fighting, or the
            // ground the player is moving into. Cover that does not cover the player's advance is
            // just a squadmate standing behind a rock.
            Vector3 threat;
            Vector3 direction = ThreatPosition(squad, player.Position(), out threat)
                ? threat - player.Position()
                : objective - player.Position();

            if (direction.ToGround().sqrMagnitude < 1f)
            {
                direction = Forward();
            }

            direction = direction.ToGround().normalized;

            _drill = Drill.Cover;
            _drillSquad = squad;
            _drillSerial++;
            _drillStrength = squad.members.Count;
            _drillUntil = Time.time + Mathf.Clamp(CoverSeconds.Value, 5f, 300f);
            _drillStatus = "COVERING";

            // The drill ends on the signal that matters - the move being over - rather than on a
            // clock. A base of fire pulled off overwatch while the player is still going forward is
            // the one failure "cover me" exists to prevent, so the configured time is only a
            // safety net for a move that never settles.
            _coverMarked = aimed;
            _coverMark = objective;
            _coverMarkFar = aimed && Vector3.Distance(player.Position(), mark) > CoverArrived * 2f;
            _coverMoved = false;
            _coverStart = player.Position();
            _coverLastPlayer = player.Position();
            _coverStillSince = Time.time;

            for (int i = 0; i < Holders.Count; i++)
            {
                HoldAtCover(Holders[i], direction, _drillUntil);
            }

            PlayerChat(aimed ? CoverMeCall.Format(WhereWords(objective)) : CoverMeCallNoTarget.Pick(),
                squad.HasPlayerLeader());
            var responder = Reporter(squad);
            if (responder != null) { SayAsLeader(responder, "drill:" + _drillSerial + ":cover", CoverMeAnswer.Pick()); }

            // Always, not just with diagnostics: a key that never seems to do anything has to leave
            // a trace of what it did.
            MissionGunnerPlugin.Log.LogInfo(
                "lltb: cover me - " + Holders.Count + " riflemen hold " + WhereWords(objective) +
                " for " + Mathf.RoundToInt(_drillUntil - Time.time) + "s");
        }

        private static void TickCover()
        {
            Prune(Holders);
            if (Holders.Count == 0)
            {
                EndDrill(DrillLine.None);
                return;
            }

            if (CoverMoveIsOver() || Time.time >= _drillUntil)
            {
                BeginPeel();
            }
        }

        // ------------------------------------------------------------------ the leader's cover order

        /// <summary>
        /// The other half of "cover me": the AI leader giving the order, not the player.
        ///
        /// A fire team leader advancing into contact leaves its base of fire where it is and takes
        /// the rest forward. Until now that only happened if the player pressed the key, so an
        /// AI-led squad walked its riflemen into the open with everyone else. Here the leader tells
        /// its riflemen to hold - by role, never by name, because a squad leader addresses the base
        /// of fire and not the individual in it - and goes on with the specialists.
        ///
        /// It is deliberately rare: one advance order in contact, at most once every
        /// <see cref="LeaderCoverCooldown"/> seconds. A squad that shouts this every few seconds is
        /// the same problem as one that never shouts it.
        /// </summary>
        private static void TickLeaderCoverOrders()
        {
            if (!CommandsEnabled.Value || Time.time < _nextLeaderCoverCheck)
            {
                return;
            }

            _nextLeaderCoverCheck = Time.time + LeaderCoverCheck;

            var player = LocalPlayer.actor;
            var squad = PlayerSquad();
            if (player == null || player.dead || squad == null || squad.aiMembers == null)
            {
                return;
            }

            // Only an AI leader gives this order. When the player is the team leader the key above
            // is how the base of fire is told, and the mod does not talk over the player.
            var leader = squad.Leader() as AiActorController;
            if (leader == null || leader.actor == null || leader.actor.dead)
            {
                return;
            }

            if (Time.time - _lastLeaderCover < LeaderCoverCooldown || squad.HasSquadVehicle())
            {
                return;
            }

            // It covers an advance, so there has to be one, and the squad has to be in contact.
            var order = squad.order;
            if (order == null ||
                (order.type != Order.OrderType.Attack && order.type != Order.OrderType.Move))
            {
                return;
            }

            // Do not start an infantry assault drill against a flyover or an air attack.
            if (!CalloutContext.HasGroundCombatContact(squad))
            {
                return;
            }

            Vector3 threat;
            Vector3 direction = ThreatPosition(squad, player.Position(), out threat)
                ? threat - player.Position()
                : Forward() * 60f;

            if (direction.ToGround().sqrMagnitude < 1f)
            {
                direction = Forward();
            }

            direction = direction.ToGround().normalized;

            // Where the advance is going: the squad's own objective when it has one close enough to
            // be a bound away, otherwise an axis forward of the leader.
            Vector3 goal = order.ResolveCurrentTargetPosition();
            if ((goal - leader.actor.Position()).ToGround().magnitude < 8f)
            {
                goal = leader.actor.Position() + direction * (LeaderBoundMetres * 2f);
            }

            // The base of fire: the rifleman and automatic rifleman roles, never the leader. The
            // grenadier and the assaulters are the manoeuvre element and go with the leader.
            float until = Time.time + LeaderCoverSeconds;
            int held = 0;

            LeaderMovers.Clear();

            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (!Usable(ai) || ai == leader)
                {
                    continue;
                }

                SquadRole role;
                if (!Roles.TryGetValue(ai.actor.actorIndex, out role))
                {
                    role = DetectRole(ai.actor);
                }

                if (role == SquadRole.Rifleman || role == SquadRole.AutomaticRifleman)
                {
                    HoldAtCover(ai, direction, until);
                    var command = CommandFor(ai);
                    command.WatchLane = true;
                    command.Lane = ai.actor.Position() + direction * 100f;
                    held++;
                }
                else
                {
                    // The specialists go with the leader.
                    LeaderMovers.Add(ai);
                }
            }

            // The player can be the rifleman: their kit chooses their role. The leader asks them
            // rather than holding them - a mod does not take the player's movement away - and the
            // order is worth giving even when there is no bot rifleman left to hold.
            bool playerCovers = _playerRole == SquadRole.Rifleman ||
                                _playerRole == SquadRole.AutomaticRifleman;

            int holding = held + (playerCovers ? 1 : 0);

            if (holding == 0)
            {
                return;
            }

            // The leader itself leads the advance. Saying "I'm moving up" and then standing still is
            // worse than never saying it: the player is being asked to hold a line for a move that is
            // not happening. The leader and the specialists are given a bound now and another one
            // every few seconds, so the element actually goes somewhere - and the overwatch is
            // covering something. The drill's own movement override is what stops the squad's
            // follower logic from dragging them back.
            LeaderMovers.Insert(0, leader);
            _leaderAdvance = goal;
            _leaderReboundAt = Time.time + LeaderReboundSeconds;
            Advance(until);

            _lastLeaderCover = Time.time;
            _drill = Drill.LeaderCover;
            _drillSquad = squad;
            _leaderCoverSerial++;
            _drillUntil = until;
            _drillStatus = "COVERING";

            string line = holding > 1 ? LeaderCoverRiflemen.Pick() : LeaderCoverRifleman.Pick();

            SayAsLeader(leader, "leadercover:" + _leaderCoverSerial, line);
            if (playerCovers)
            {
                SayAsLeader(leader, "leaderlane:" + _leaderCoverSerial,
                    "Support, hold your position and watch " + WhereWords(player.Position() + direction * 100f) + "!");
            }

            // Always logged, like the player's own drill: a callout that does not match what the
            // squad then does has to be traceable in the log.
            MissionGunnerPlugin.Log.LogInfo(
                "lltb: the leader calls cover me - " + holding + " holding, " + LeaderMovers.Count +
                " advance to within " +
                Mathf.RoundToInt((goal - leader.actor.Position()).ToGround().magnitude) + "m: " + line);
        }

        /// <summary>
        /// Gives the advancing element its next bound. Called once when the order is given and then
        /// again as each bound finishes, until the drill's time is up.
        /// </summary>
        private static void Advance(float until)
        {
            for (int i = 0; i < LeaderMovers.Count; i++)
            {
                var ai = LeaderMovers[i];
                if (!Usable(ai))
                {
                    continue;
                }

                Vector3 at = ai.actor.Position();
                Vector3 point = NextBound(at, _leaderAdvance);

                Bound(ai, point, until);
            }
        }

        /// <summary>
        /// The next point along the advance: <see cref="LeaderBoundMetres"/> from where the bot is,
        /// toward the goal, never past it. The last bound is the goal itself, so an advance of forty
        /// metres does not end forty metres short of where the order pointed.
        /// </summary>
        private static Vector3 NextBound(Vector3 from, Vector3 goal)
        {
            Vector3 delta = (goal - from).ToGround();
            float distance = delta.magnitude;

            if (distance <= LeaderBoundMetres)
            {
                return new Vector3(goal.x, from.y, goal.z);
            }

            Vector3 point = from + delta / distance * LeaderBoundMetres;
            return new Vector3(point.x, from.y, point.z);
        }

        /// <summary>
        /// Keeps the advancing element moving for the length of the drill: a fresh bound every
        /// <see cref="LeaderReboundSeconds"/>, measured from where each bot actually is, so the
        /// element keeps closing on the objective instead of stopping after one bound.
        /// </summary>
        private static void TickLeaderAdvance()
        {
            if (Time.time < _leaderReboundAt)
            {
                return;
            }

            _leaderReboundAt = Time.time + LeaderReboundSeconds;
            Advance(_drillUntil);
        }

        /// <summary>
        /// Whether the move the riflemen are covering has finished: the player has reached the spot
        /// they named, or has been standing still long enough that there is no move left to cover.
        /// </summary>
        private static bool CoverMoveIsOver()
        {
            var player = LocalPlayer.actor;
            if (player == null || player.dead)
            {
                return true;
            }

            Vector3 at = player.Position();
            if ((at - _coverLastPlayer).ToGround().sqrMagnitude > 2.25f)
            {
                // 1.5 m of movement: still on the move, start the still timer over.
                _coverLastPlayer = at;
                _coverStillSince = 0f;
            }

            if (!_coverMoved && (at - _coverStart).ToGround().magnitude >= 5f)
            {
                // The move has actually begun. Until it has, standing still means the assault has
                // not started yet, not that it is over - the player says "cover me" from where they
                // are, and often shoots from there for a while before they go.
                _coverMoved = true;
            }

            if (_coverStillSince <= 0f)
            {
                _coverStillSince = Time.time;
            }

            if (_coverMoved && Time.time - _coverStillSince >= CoverStillSeconds)
            {
                return true;
            }

            return _coverMarkFar && (at - _coverMark).ToGround().magnitude <= CoverArrived;
        }

        /// <summary>
        /// Brings the base of fire back by bounds instead of releasing it all at once. The first
        /// element bounds to the player while the second stays set and covers, then they swap; only
        /// then is every bot handed back to its own AI. Without this the riflemen stood up together
        /// at the end of a drill and walked back across the ground they had been covering.
        /// </summary>
        private static void BeginPeel()
        {
            var player = LocalPlayer.actor;
            if (player == null || player.dead || Holders.Count == 0)
            {
                BeginConsolidation();
                return;
            }

            First.Clear();
            Second.Clear();
            for (int i = 0; i < Holders.Count; i++)
            {
                if (i % 2 == 0)
                {
                    First.Add(Holders[i]);
                }
                else
                {
                    Second.Add(Holders[i]);
                }
            }

            // One element has to stay and cover, even when there is only one holder.
            if (First.Count == 0)
            {
                First.Add(Holders[0]);
            }

            _drill = Drill.Peel;
            _peelPhase = 1;
            _peelPhaseStart = Time.time;
            _drillUntil = Time.time + PeelSeconds;
            _drillStatus = "REGROUPING";

            // What the covering half faces while the other half moves: the squad's fight, or the
            // ground the player came from when nothing has been seen.
            Vector3 threat;
            if (!ThreatPosition(_drillSquad, player.Position(), out threat))
            {
                threat = player.Position() + Forward() * 40f;
            }

            _peelThreat = threat;

            // Second holds and covers while First moves; then they swap.
            CoverElementToward(Second, _peelThreat, _drillUntil);
            BoundElement(First, PeelPoint(0), _drillUntil);

            if (CommandDiagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo("lltb: recalling the base of fire by bounds");
            }
        }

        private static void TickPeel()
        {
            float now = Time.time;
            Prune(First);
            Prune(Second);

            if (First.Count == 0 && Second.Count == 0)
            {
                EndDrill(DrillLine.None);
                return;
            }

            if (now >= _drillUntil)
            {
                BeginConsolidation();
                return;
            }

            Reissue(First);
            Reissue(Second);

            if (now - _peelPhaseStart < MinPhase)
            {
                return;
            }

            if (_peelPhase == 1)
            {
                if (now - _peelPhaseStart < PeelBoundSeconds && !AllArrived(First))
                {
                    return;
                }

                // First is back. Now the covering element moves, and the element that has just
                // arrived at the player is the one watching its back.
                BoundElement(Second, PeelPoint(1), _drillUntil);
                _peelPhase = 2;
                _peelPhaseStart = now;
                return;
            }

            if (now - _peelPhaseStart < PeelBoundSeconds && !AllArrived(Second))
            {
                return;
            }

            BeginConsolidation();
        }

        /// <summary>A spot just behind the player, fanned out so a returning element does not stack up on them.</summary>
        private static Vector3 PeelPoint(int slot)
        {
            var player = LocalPlayer.actor;
            Vector3 center = player != null ? player.Position() : _peelThreat;
            float angle = (slot * 90f + 180f) * Mathf.Deg2Rad;
            var point = center + new Vector3(Mathf.Sin(angle), 0f, Mathf.Cos(angle)) * 2.5f;
            point.y = center.y;
            return Tactics.SnapToNavmesh(ref point) ? point : center;
        }

        /// <summary>Cover from a given world point rather than a direction, for the recall.</summary>
        private static void CoverElementToward(List<AiActorController> element, Vector3 threat, float until)
        {
            for (int i = 0; i < element.Count; i++)
            {
                var ai = element[i];
                if (!Usable(ai))
                {
                    continue;
                }

                HoldAtCover(ai, threat - ai.actor.Position(), until);
            }
        }

        /// <summary>
        /// The squadmates who make up the base of fire: the rifleman and automatic rifleman roles.
        /// The leader is never one of them - it moves with the player.
        ///
        /// When the player is a rifleman himself the bots are left with the other roles, so there may
        /// be no rifleman among them at all; the first follower takes the job instead, because a
        /// drill that does nothing reads as a broken key.
        /// </summary>
        private static void FillHolders(Squad squad, List<AiActorController> into)
        {
            var leader = squad.Leader() as AiActorController;

            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (!Usable(ai) || ai == leader)
                {
                    continue;
                }

                SquadRole role;
                if (!Roles.TryGetValue(ai.actor.actorIndex, out role))
                {
                    role = DetectRole(ai.actor);
                }

                if (role == SquadRole.Rifleman || role == SquadRole.AutomaticRifleman)
                {
                    into.Add(ai);
                }
            }

            if (into.Count > 0)
            {
                return;
            }

            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (!Usable(ai) || ai == leader)
                {
                    continue;
                }

                into.Add(ai);
                return;
            }
        }

        // ------------------------------------------------------------------ break contact

        /// <summary>
        /// The break drill. The squad splits into two elements: one gets set in cover and covers,
        /// the other bounds back past it, then they swap. The leader bounds with the first element -
        /// a covering element with no leader has nobody to call the next bound. Two bounds each is
        /// one drill; the team ends rallied on the player.
        /// </summary>
        private static void TickLeaderBreakContact()
        {
            if (!CommandsEnabled.Value || Time.time - _lastLeaderCover < LeaderCoverCooldown) { return; }
            var squad = PlayerSquad();
            var player = LocalPlayer.actor;
            var leader = squad != null ? squad.Leader() as AiActorController : null;
            if (player == null || player.dead || leader == null || leader.actor == null || leader.actor.dead ||
                squad.HasSquadVehicle() || !squad.IsTakingFire() || !CalloutContext.HasGroundCombatContact(squad))
            {
                return;
            }
            bool badlyHurt = leader.actor.health <= leader.actor.maxHealth * 0.5f ||
                player.health <= player.maxHealth * 0.5f;
            if (!badlyHurt) { return; }
            _lastLeaderCover = Time.time;
            BreakContact(true);
        }

        private static void BreakContact(bool leaderOrdered = false)
        {
            if (_drill == Drill.Break)
            {
                EndDrill(DrillLine.BreakDone);
                return;
            }

            // Only one drill at a time: the other one is abandoned where it stands.
            if (_drill != Drill.None)
            {
                EndDrill(DrillLine.None);
            }

            var squad = PlayerSquad();
            var player = LocalPlayer.actor;
            if (squad == null || player == null)
            {
                NoDrill("no fire team");
                return;
            }

            if (_rallyRoutine != null)
            {
                NoDrill("the team is still rallying after its spawn");
                return;
            }

            First.Clear();
            Second.Clear();

            var leader = squad.Leader() as AiActorController;
            int turn = 0;
            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (!Usable(ai))
                {
                    continue;
                }

                if (ai == leader || turn++ % 2 == 1)
                {
                    Second.Add(ai);
                }
                else
                {
                    First.Add(ai);
                }
            }

            if (First.Count == 0 && Second.Count == 0)
            {
                return;
            }

            // Somebody has to stay back and cover, even if that has to be the leader's element.
            if (First.Count == 0)
            {
                var cover = Second[Second.Count - 1];
                Second.RemoveAt(Second.Count - 1);
                First.Add(cover);
            }

            Vector3 threat;
            if (!ThreatPosition(squad, player.Position(), out threat))
            {
                threat = player.Position() + Forward() * 60f;
            }

            Vector3 away = (player.Position() - threat).ToGround();
            if (away.sqrMagnitude < 4f)
            {
                away = -Forward();
            }

            away = away.normalized;

            _breakThreat = threat;
            _drillStrength = squad.members.Count;
            BreakPoints.Clear();

            // The bounds are a plan, not a single leap: each one steps further out and a little to
            // alternating sides, so the withdrawal is not a straight line back down the enemy's
            // sights. Six bounds is about a hundred metres of ground, far enough to be out of a
            // rifle fight if the map allows it.
            Vector3 from = player.Position();
            Vector3 lateral = Vector3.Cross(Vector3.up, away);
            for (int i = 0; i < MaxBounds; i++)
            {
                Vector3 point = from + away * (BoundStep * (i + 1)) +
                                lateral * ((i % 2 == 0 ? 1f : -1f) * BoundLateral);
                if (!Tactics.SnapToNavmesh(ref point))
                {
                    point = from + away * (BoundStep * (i + 1));
                    if (!Tactics.SnapToNavmesh(ref point))
                    {
                        break;
                    }
                }

                BreakPoints.Add(point);
            }

            if (BreakPoints.Count == 0)
            {
                return;
            }

            _drill = Drill.Break;
            _drillSquad = squad;
            _drillSerial++;
            _drillUntil = Time.time + BreakSeconds;
            _drillStatus = "BREAKING CONTACT";
            _breakPhase = 1;
            _breakPhaseStart = Time.time;
            _breakBounds = 0;
            _breakQuietSince = 0f;

            // First element gets set: it is the one that covers the first bound.
            for (int i = 0; i < First.Count; i++)
            {
                HoldAtCover(First[i], _breakThreat - First[i].actor.Position(), _drillUntil);
            }

            if (leaderOrdered || squad.HasPlayerLeader()) { SayLeader("break", BreakContactCall.Pick()); }
            else
            {
                PlayerChat(BreakContactCall.Pick());
                SayLeader("break", BreakContactAck.Pick());
            }

            if (CommandDiagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "lltb: break contact - first team " + First.Count + ", second team " + Second.Count +
                    ", " + BreakPoints.Count + " bounds, " +
                    Mathf.RoundToInt(Vector3.Distance(player.Position(), BreakPoints[BreakPoints.Count - 1])) +
                    " m away from the contact");
            }
        }

        private static void TickBreak()
        {
            float now = Time.time;

            Prune(First);
            Prune(Second);

            if (First.Count == 0 && Second.Count == 0)
            {
                EndDrill(DrillLine.None);
                return;
            }

            if (now >= _drillUntil)
            {
                EndDrill(DrillLine.BreakDone);
                return;
            }

            Reissue(First);
            Reissue(Second);

            float since = now - _breakPhaseStart;
            if (since < MinPhase)
            {
                return;
            }

            if (_breakPhase == 1)
            {
                if (since < SetSeconds)
                {
                    return;
                }

                // The first element is set; the second bounds.
                SayElement(First, "set:1", SetCall.Pick());
                SayLeader("on:1", OnCall.Pick());
                if (!IssueBound(Second))
                {
                    EndDrill(DrillLine.BreakDone);
                    return;
                }

                NextPhase(2);
                return;
            }

            // The element that bounded during the phase before this one.
            var moved = _breakPhase % 2 == 0 ? First : Second;
            if (since < BoundSeconds && !AllArrived(moved))
            {
                return;
            }

            CoverElement(moved);
            SayElement(moved, "set:" + _breakPhase, SetCall.Pick());

            // Out of contact is what ends a break, not a clock. Two bounds with the fire lifted is
            // a break; bounds that are still drawing fire carry on, because the squad is still in
            // the beaten zone however far it has come.
            if ((_breakBounds >= 2 && Quiet(now)) || _breakBounds >= BreakPoints.Count)
            {
                EndDrill(DrillLine.BreakDone);
                return;
            }

            var next = moved == First ? Second : First;
            if (!IssueBound(next))
            {
                EndDrill(DrillLine.BreakDone);
                return;
            }

            SayLeader("on:" + _breakPhase, _breakPhase % 2 == 0 ? OnOtherCall.Pick() : OnCall.Pick());
            NextPhase(_breakPhase + 1);
        }

        /// <summary>Sends one element to the next bound in the withdrawal.</summary>
        private static bool IssueBound(List<AiActorController> element)
        {
            if (_breakBounds >= BreakPoints.Count)
            {
                return false;
            }

            BoundElement(element, BreakPoints[_breakBounds], _drillUntil);
            _breakBounds++;
            return true;
        }

        /// <summary>
        /// Whether the fire has lifted: no member of the squad has been shot at for
        /// <see cref="BreakQuiet"/>. This is the end condition of a break, because a squad that has
        /// stopped taking fire has broken contact and one that has not, has not.
        /// </summary>
        private static bool Quiet(float now)
        {
            var squad = _drillSquad;
            bool taking = squad != null && squad.IsTakingFire();

            for (int i = 0; !taking && squad != null && i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai != null && ai.actor != null && !ai.actor.dead && ai.IsTakingFire())
                {
                    taking = true;
                }
            }

            if (taking)
            {
                _breakQuietSince = 0f;
                return false;
            }

            if (_breakQuietSince <= 0f)
            {
                _breakQuietSince = now;
            }

            return now - _breakQuietSince >= BreakQuiet;
        }

        private static void NextPhase(int phase)
        {
            _breakPhase = phase;
            _breakPhaseStart = Time.time;
        }

        private static void CoverElement(List<AiActorController> element)
        {
            for (int i = 0; i < element.Count; i++)
            {
                var ai = element[i];
                if (!Usable(ai))
                {
                    continue;
                }

                HoldAtCover(ai, _breakThreat - ai.actor.Position(), _drillUntil);
            }
        }

        /// <summary>Sends a whole element back on one bound.</summary>
        private static void BoundElement(List<AiActorController> element, Vector3 point, float until)
        {
            for (int i = 0; i < element.Count; i++)
            {
                var ai = element[i];
                if (!Usable(ai))
                {
                    continue;
                }

                // A bound is a spread, not a column: the element walks to points either side of the
                // one the drill aimed at, so it does not bunch up in the open.
                Vector3 offset = Vector3.zero;
                if (element.Count > 1)
                {
                    float side = (i - (element.Count - 1) * 0.5f) * 4f;
                    offset = Vector3.Cross(Vector3.up, (point - ai.actor.Position()).ToGround().normalized) * side;
                }

                Vector3 place = point + offset;
                if (!Tactics.SnapToNavmesh(ref place))
                {
                    place = point;
                }

                Bound(ai, place, until);
            }
        }

        private static bool AllArrived(List<AiActorController> element)
        {
            bool any = false;

            for (int i = 0; i < element.Count; i++)
            {
                var ai = element[i];
                if (!Usable(ai))
                {
                    continue;
                }

                any = true;
                var command = FindCommand(ai);
                if (command != null && command.Moving &&
                    (ai.actor.Position() - command.Point).sqrMagnitude > BoundArrived * BoundArrived)
                {
                    return false;
                }
            }

            return any;
        }

        /// <summary>
        /// A bound that lost its path before it got there - the path request failed while the bot
        /// was already calculating one, or an anti-stuck transfer dropped it - is issued again.
        /// Without this a bot can be left standing between two bounds with the drill waiting on it.
        /// </summary>
        private static void Reissue(List<AiActorController> element)
        {
            for (int i = 0; i < element.Count; i++)
            {
                var ai = element[i];
                if (!Usable(ai) || ai.HasPath())
                {
                    continue;
                }

                var command = FindCommand(ai);
                if (command == null || !command.Moving ||
                    (ai.actor.Position() - command.Point).magnitude <= BoundArrived)
                {
                    continue;
                }

                ai.Goto(command.Point, true);
            }
        }

        // ------------------------------------------------------------------ holding and moving

        /// <summary>
        /// Takes cover facing <paramref name="direction"/> and holds there.
        ///
        /// The hold keeps its original position as the limit for any later cover changes.
        /// </summary>
        private static void HoldAtCover(AiActorController ai, Vector3 direction, float until,
                                        float reach = HoldCoverReach)
        {
            if (!Usable(ai))
            {
                return;
            }

            var command = CommandFor(ai);
            command.HoldOrigin = ai.actor.Position();
            command.CoverThreat = command.HoldOrigin + Vector3.up * Tactics.CrouchedHeadHeight +
                direction.ToGround().normalized * 100f;
            command.FailedCover = null;
            command.NextCoverCheck = Time.time;
            command.Sheltered = false;
            command.CoverReach = reach;
            command.Moving = false;
            command.Until = until;
            // Drop the old route even if there is nowhere to take cover.
            if (!ai.IsInCover()) { BotNav.StopMovement(ai); ai.LeaveCover(); }
            CheckHeldCover(command, true);
            ai.OverrideDefaultMovement();
        }

        private static void CheckHeldCover(FieldCommand command, bool starting = false)
        {
            var ai = command.Ai;
            if (Time.time < command.NextCoverCheck || !CanAdjustHold(ai)) { return; }
            command.NextCoverCheck = Time.time + HoldCoverCheck;

            Vector3 threat = command.CoverThreat;
            if (_drill == Drill.Position && ai.HasSpottedTarget() && ai.target != null && !ai.target.dead &&
                CalloutContext.GroundCombatTarget(ai, ai.target))
            {
                threat = ai.target.CenterPosition();
            }
            threat = Tactics.PrioritizeIncomingFire(ai, threat);
            var current = Tactics.CurrentCover(ai);
            if (current != null && ai.IsMovingToCover() && !ai.HasPath())
            {
                command.FailedCover = current;
                BotNav.StopMovement(ai);
                ai.LeaveCover();
                current = null;
            }
            command.Sheltered = Tactics.ProtectsFrom(current, threat);
            if (command.Sheltered || (!starting && current == null && !ai.IsTakingFire())) { return; }

            var next = Tactics.PickCover(command.HoldOrigin, threat, command.CoverReach, false,
                command.WatchLane, command.FailedCover);
            if (next == null)
            {
                if (ai.IsMovingToCover()) { BotNav.StopMovement(ai); ai.LeaveCover(); }
                return;
            }

            BotNav.StopMovement(ai);
            ai.ReleaseDefaultMovementOverride();
            try { command.Sheltered = ai.EnterCover(next); }
            finally { ai.OverrideDefaultMovement(); }
        }

        private static bool CanAdjustHold(AiActorController ai)
        {
            return Usable(ai) && !ai.actor.fallenOver && !ai.actor.IsSwimming() && !ai.actor.IsOnLadder() &&
                !ai.actor.parachuteDeployed && !BotDirector.Traversing(ai.actor) &&
                !ai.IsFollowingScriptedPath() && !ai.IsEnteringVehicle();
        }

        internal static bool CrouchOnHold(AiActorController ai)
        {
            var command = FindCommand(ai);
            return command != null && !command.Moving && Time.time < command.Until && CanAdjustHold(ai) &&
                !ai.HasPath() && (!command.Sheltered || !ai.IsInCover());
        }

        /// <summary>Sends a squadmate to a point and keeps the squad's own movement off it.</summary>
        private static void Bound(AiActorController ai, Vector3 point, float until)
        {
            if (!Usable(ai))
            {
                return;
            }

            // A bot in cover does not walk away from it until it is told it is not in cover.
            if (ai.HasCover())
            {
                ai.LeaveCover();
            }

            ai.OverrideDefaultMovement();
            BotNav.StopMovement(ai);
            ai.Goto(point, true);

            var command = CommandFor(ai);
            command.Moving = true;
            command.Point = point;
            command.Until = until;
        }

        private static FieldCommand CommandFor(AiActorController ai)
        {
            var command = FindCommand(ai);
            if (command != null)
            {
                return command;
            }

            command = new FieldCommand { Ai = ai };
            Commands.Add(command);
            return command;
        }

        private static FieldCommand FindCommand(AiActorController ai)
        {
            for (int i = 0; i < Commands.Count; i++)
            {
                if (Commands[i].Ai == ai)
                {
                    return Commands[i];
                }
            }

            return null;
        }

        /// <summary>
        /// Hands back every bot whose drill lease has run out, and every bot that can no longer be
        /// drilled - dead, seated in a vehicle, or gone from the game. This is the safety net that
        /// keeps the movement override from becoming permanent: the rally's own copy of it stranded
        /// bots for the rest of a match.
        /// </summary>
        private static void ReleaseExpired()
        {
            float now = Time.time;

            for (int i = Commands.Count - 1; i >= 0; i--)
            {
                var command = Commands[i];
                var ai = command.Ai;

                if (ai != null && ai.actor != null && !ai.actor.dead && !ai.actor.IsSeated() &&
                    ai.GetSquad() == _drillSquad &&
                    now < command.Until)
                {
                    continue;
                }

                Release(ai);
                Commands.RemoveAt(i);
            }
        }

        /// <summary>
        /// Hands a bot back to its own AI. The cover point is dropped as well: a bot standing in one
        /// stops following while the squad's order is Defend (<c>IsFollowing</c> answers false), so
        /// leaving the cover set would strand it where the drill left it even though the drill is
        /// over.
        /// </summary>
        private static void Release(AiActorController ai)
        {
            if (ai == null)
            {
                return;
            }

            if (ai.actor != null && !ai.actor.IsSeated() && !ai.IsFollowingScriptedPath() && !ai.IsEnteringVehicle())
            {
                BotNav.StopMovement(ai);
            }
            ai.ReleaseDefaultMovementOverride();

            if (ai.HasCover())
            {
                ai.LeaveCover();
            }
        }

        /// <summary>
        /// Hands every drilled bot back, one at a time. One bot that cannot be handed back must not
        /// keep the rest frozen: a single bad object would hold a squad still for the rest of the
        /// match, which is exactly the failure this whole lease exists to avoid.
        /// </summary>
        private static void ReleaseCommands()
        {
            for (int i = 0; i < Commands.Count; i++)
            {
                try
                {
                    Release(Commands[i].Ai);
                }
                catch (Exception)
                {
                    // Nothing more to do here; the lease expiry is the second attempt.
                }
            }

            Commands.Clear();
        }

        /// <summary>
        /// Whether a drill owns this bot's movement. Every other feature that moves bots reads this
        /// and stands down: the player's drill is the order, and the squad's follower logic, the
        /// bounding doctrine and the temporary-cover reaction would each cancel it.
        /// </summary>
        internal static bool Drilling(AiActorController ai)
        {
            if (ai == null)
            {
                return false;
            }

            for (int i = 0; i < Commands.Count; i++)
            {
                if (Commands[i].Ai == ai && Commands[i].Until > Time.time)
                {
                    return true;
                }
            }

            return false;
        }

        private static void EndDrill(DrillLine line)
        {
            bool wasPosition = _drill == Drill.Position;
            bool wasBreak = _drill == Drill.Break;
            bool wasPeel = _drill == Drill.Peel;
            int serial = _drillSerial;

            // The speaker has to be picked before the state is cleared: it is the squad, not the
            // drill, that says the last line.
            var squad = _drillSquad;

            // A break ends with a headcount, the way one does: the squad either has everybody or it
            // does not, and the leader is the one who has to say which.
            string message = null;
            if (line == DrillLine.BreakDone)
            {
                message = squad != null && _drillStrength > 0
                    ? "Contact broken. " + SquadHeadcount(squad, _drillStrength)
                    : BreakDone.Pick();
            }
            else if (line == DrillLine.Regroup)
            {
                message = RegroupCall.Pick();
            }

            ReleaseCommands();
            Holders.Clear();
            First.Clear();
            Second.Clear();
            BreakPoints.Clear();
            LeaderMovers.Clear();
            _leaderAdvance = Vector3.zero;
            _leaderReboundAt = 0f;

            _drill = Drill.None;
            _drillSquad = null;
            _drillUntil = 0f;
            _breakPhase = 0;
            _breakBounds = 0;
            _breakQuietSince = 0f;
            _drillStrength = 0;
            _peelPhase = 0;
            _coverMarked = false;
            _coverMoved = false;
            _coverStillSince = 0f;
            _drillStatus = null;

            if (message != null)
            {
                SayDrillLeader(squad, "drill:" + serial + (line == DrillLine.BreakDone ? ":done:break" : ":done:cover"),
                    message);
            }

            if (CommandDiagnostic.Value)
            {
                string what = wasPosition ? "position order" : wasBreak ? "break contact" : wasPeel ? "recall" : "cover me";
                MissionGunnerPlugin.Log.LogInfo("lltb: " + what +
                                                " finished; the squad is free to move again");
            }
        }

        // ------------------------------------------------------------------ helpers

        private static Squad PlayerSquad()
        {
            var fps = LocalPlayer.controller;
            return fps != null ? fps.playerSquad : null;
        }

        /// <summary>
        /// A key that does nothing is indistinguishable from a broken key, so the reason a drill
        /// could not start is written to the log even with diagnostics off. It is throttled, because
        /// a player leaning on the key while dead would otherwise fill the file.
        /// </summary>
        private static void NoDrill(string why)
        {
            if (Time.time - _lastNoDrillLog < 5f)
            {
                return;
            }

            _lastNoDrillLog = Time.time;
            MissionGunnerPlugin.Log.LogInfo("lltb: the drill did nothing - " + why);
        }

        private static bool Usable(AiActorController ai)
        {
            return ai != null && ai.actor != null && !ai.actor.dead && !ai.actor.IsSeated();
        }

        private static void Prune(List<AiActorController> element)
        {
            for (int i = element.Count - 1; i >= 0; i--)
            {
                if (!Usable(element[i]))
                {
                    element.RemoveAt(i);
                }
            }
        }

        private static void SayDrillLeader(Squad squad, string key, string message)
        {
            if (squad == null || LocalPlayer.actor == null || LocalPlayer.actor.dead) { return; }
            if (squad.HasPlayerLeader())
            {
                float last;
                if (LastCallout.TryGetValue(key, out last) && Time.time - last < 10f) { return; }
                LastCallout[key] = Time.time;
                PlayerChat(message, true);
                return;
            }
            var speaker = Reporter(squad);
            if (speaker != null) { SayAsLeader(speaker, key, message); }
        }

        private static void SayLeader(string key, string message)
        {
            SayDrillLeader(_drillSquad, "drill:" + _drillSerial + ":" + key, message);
        }

        /// <summary>The senior member of an element reports for it.</summary>
        private static void SayElement(List<AiActorController> element, string key, string message)
        {
            for (int i = 0; i < element.Count; i++)
            {
                var ai = element[i];
                if (ai == null || ai.actor == null || ai.actor.dead)
                {
                    continue;
                }

                SayAsLeader(ai, "drill:" + _drillSerial + ":" + key, message);
                return;
            }
        }

        private static Vector3 Forward()
        {
            var player = LocalPlayer.actor;
            if (player != null)
            {
                Vector3 forward = player.transform.forward.ToGround();
                if (forward.sqrMagnitude > 0.001f)
                {
                    return forward.normalized;
                }
            }

            return Vector3.forward;
        }

        /// <summary>
        /// The spot under the player's crosshair: the objective in "I'm going [somewhere]". False
        /// when the player is aiming at the sky.
        /// </summary>
        private static bool AimMark(out Vector3 mark)
        {
            mark = Vector3.zero;

            var camera = PlayerView.Current();
            if (camera == null)
            {
                return false;
            }

            RaycastHit hit;
            if (!Physics.Raycast(camera.transform.position, camera.transform.forward, out hit, AimRange,
                                 Projectile.HIT_MASK_NO_FIRST_PERSON_MODEL_COLLISION,
                                 QueryTriggerInteraction.Ignore))
            {
                return false;
            }

            mark = hit.point;
            return true;
        }

        /// <summary>
        /// A point as words: the objective's own name when it is one, and bearing and range from the
        /// squad when it is only a spot on the ground.
        /// </summary>
        private static string WhereWords(Vector3 point)
        {
            var player = LocalPlayer.actor;
            if (player == null)
            {
                return "up ahead";
            }

            var points = ActorManager.instance != null ? ActorManager.instance.spawnPoints : null;
            SpawnPoint nearest = null;
            float best = NameRange;

            for (int i = 0; points != null && i < points.Length; i++)
            {
                if (points[i] == null || string.IsNullOrEmpty(points[i].shortName))
                {
                    continue;
                }

                float d = Vector3.Distance(points[i].transform.position, point);
                if (d < best)
                {
                    best = d;
                    nearest = points[i];
                }
            }

            if (nearest != null)
            {
                return PlaceNames.Of(nearest);
            }

            var squad = PlayerSquad();
            Vector3 center = SquadCalloutOrigin(squad, player.Position());
            return "the point " + SquadDirectionWords(squad, center, Compass.BearingOf(center, point)) +
                   ", " + FormatDistance(Flat(point - center).magnitude);
        }

        /// <summary>
        /// Where the squad's fight is, from what the squad itself knows: the nearest enemy a member
        /// has spotted, or the direction a member is being shot from. False when the squad has no
        /// contact, which is the case where the player's own aim has to stand in for the enemy.
        /// </summary>
        private static bool ThreatPosition(Squad squad, Vector3 from, out Vector3 threat)
        {
            threat = Vector3.zero;
            bool found = false;
            float best = float.MaxValue;

            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai == null || ai.actor == null || ai.actor.dead)
                {
                    continue;
                }

                if (ai.HasSpottedTarget() && ai.target != null && !ai.target.dead &&
                    CalloutContext.GroundCombatTarget(ai, ai.target))
                {
                    float d = (ai.target.Position() - from).sqrMagnitude;
                    if (!found || d < best)
                    {
                        found = true;
                        best = d;
                        threat = ai.target.Position();
                    }

                    continue;
                }

                if (found || !ai.IsTakingFire())
                {
                    continue;
                }

                Vector3 direction = ai.takingFireDirection.ToGround();
                if (direction.sqrMagnitude > 0.001f)
                {
                    threat = ai.actor.Position() + direction.normalized * 60f;
                }
            }

            return found;
        }

        /// <summary>The drill's own status line for the squad bar, or null.</summary>
        private static string DrillStatus()
        {
            if (_drill == Drill.None || string.IsNullOrEmpty(_drillStatus))
            {
                return null;
            }

            if (_drill != Drill.Cover)
            {
                if (_drill == Drill.Consolidate && _drillSquad != null && _drillSquad.Leader() != null &&
                    _drillSquad.Leader().actor != null)
                {
                    var leader = _drillSquad.Leader().actor;
                    var player = LocalPlayer.actor;
                    if (player != null && leader != player)
                    {
                        return _drillStatus + " " + WhereWords(leader.Position()) + " " +
                            Mathf.RoundToInt(Vector3.Distance(player.Position(), leader.Position())) + "m";
                    }
                }
                return _drillStatus;
            }

            return _drillStatus + " " + Mathf.Max(0, Mathf.RoundToInt(_drillUntil - Time.time)) + "s";
        }
    }
}
