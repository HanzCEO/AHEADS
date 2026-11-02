using System;
using System.Collections.Generic;
using BepInEx.Configuration;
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
        internal static ConfigEntry<bool> CommandsEnabled;
        internal static ConfigEntry<KeyboardShortcut> CoverKey;
        internal static ConfigEntry<KeyboardShortcut> BreakKey;
        internal static ConfigEntry<float> CoverSeconds;
        internal static ConfigEntry<bool> CommandDiagnostic;

        private enum Drill
        {
            None,
            Cover,
            Break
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
        }

        private const float AimRange = 800f;
        private const float NameRange = 40f;          // how close a point has to be to be named
        private const float BoundStep = 18f;          // metres between two bounds
        private const float BoundArrived = 3f;
        private const float MinPhase = 0.8f;          // no phase is shorter than this
        private const float SetSeconds = 1.6f;        // a covering element gets set
        private const float BoundSeconds = 6f;        // a bound that is not done by then is left
        private const float BreakSeconds = 26f;       // hard end of the whole drill
        private const float TickGap = 0.2f;

        private static readonly List<FieldCommand> Commands = new List<FieldCommand>();
        private static readonly List<AiActorController> Holders = new List<AiActorController>();
        private static readonly List<AiActorController> First = new List<AiActorController>();
        private static readonly List<AiActorController> Second = new List<AiActorController>();

        private static Drill _drill;
        private static Squad _drillSquad;
        private static float _drillUntil;
        private static float _nextDrillTick;
        private static int _drillSerial;

        private static int _breakPhase;
        private static float _breakPhaseStart;
        private static Vector3 _breakThreat;
        private static Vector3 _breakP1;
        private static Vector3 _breakP2;
        private static Vector3 _breakP3;

        private static string _drillStatus;
        private static int _loggedCommands;

        // Several ways of saying each line, so two drills in a row do not sound the same.
        private static readonly PhraseSet CoverMeCall = new PhraseSet(
            "I'm going {0}, riflemen stay and cover me!",
            "Riflemen, hold here and cover me, I'm going {0}!",
            "Moving to {0}. Riflemen, stay on overwatch and cover me!",
            "I'm going {0}. Riflemen, cover me from here!");

        private static readonly PhraseSet CoverMeCallNoTarget = new PhraseSet(
            "I'm moving up, riflemen stay and cover me!",
            "Riflemen, hold here and cover my move!",
            "I'm moving! Riflemen, cover me from here!");

        private static readonly PhraseSet CoverMeAnswer = new PhraseSet(
            "Copy, we've got you covered!",
            "Roger, we're set. Go, we've got you!",
            "Copy that, covering you. Move!",
            "We're set on you, go!");

        private static readonly PhraseSet RegroupCall = new PhraseSet(
            "On me, rally up!",
            "Come on, on me!",
            "We're done here, on me!");

        private static readonly PhraseSet BreakContactCall = new PhraseSet(
            "Break contact!",
            "Break contact! We're falling back!",
            "Breaking contact. Fall back!");

        private static readonly PhraseSet BreakContactAck = new PhraseSet(
            "Copy, break contact! First team, set!",
            "Roger, breaking contact! First team, set and cover!",
            "Break contact! First team, get set!");

        private static readonly PhraseSet SetCall = new PhraseSet(
            "Set!",
            "Set, covering!",
            "Set! We've got them!");

        private static readonly PhraseSet OnCall = new PhraseSet(
            "On!",
            "On, moving!",
            "On! Bound back!");

        private static readonly PhraseSet OnOtherCall = new PhraseSet(
            "First team, on!",
            "First team, on me, move!",
            "First team, go, on!");

        private static readonly PhraseSet BreakDone = new PhraseSet(
            "Contact broken! On me!",
            "We're clear! On me, rally up!",
            "That's it, we're clear! On me!");

        private static void ResetCommands()
        {
            ReleaseCommands();
            Holders.Clear();
            First.Clear();
            Second.Clear();
            _drill = Drill.None;
            _drillSquad = null;
            _drillUntil = 0f;
            _nextDrillTick = 0f;
            _breakPhase = 0;
            _breakPhaseStart = 0f;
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

            if (CommandsEnabled.Value)
            {
                if (CoverKey.Value.IsDown())
                {
                    CoverMe();
                }

                if (BreakKey.Value.IsDown())
                {
                    BreakContact();
                }
            }

            ReleaseExpired();

            if (_drill == Drill.None || Time.time < _nextDrillTick)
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

            if (_drill == Drill.Cover)
            {
                TickCover();
            }
            else
            {
                TickBreak();
            }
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
            if (_drill == Drill.Cover)
            {
                EndDrill(DrillLine.Regroup);
                return;
            }

            // Only one drill at a time: the other one is abandoned where it stands.
            if (_drill != Drill.None)
            {
                EndDrill(DrillLine.None);
            }

            var squad = PlayerSquad();
            var player = LocalPlayer.actor;
            if (squad == null || player == null || _rallyRoutine != null)
            {
                return;
            }

            Holders.Clear();
            FillHolders(squad, Holders);
            if (Holders.Count == 0)
            {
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
            _drillUntil = Time.time + Mathf.Clamp(CoverSeconds.Value, 5f, 300f);
            _drillStatus = "COVERING";

            for (int i = 0; i < Holders.Count; i++)
            {
                HoldAtCover(Holders[i], direction, _drillUntil);
            }

            PlayerChat(aimed ? CoverMeCall.Format(WhereWords(objective)) : CoverMeCallNoTarget.Pick());
            SayLeader("cover", CoverMeAnswer.Pick());

            if (CommandDiagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "lltb: cover me - " + Holders.Count + " of " + squad.aiMembers.Count +
                    " squadmates hold " + WhereWords(objective) + " for " +
                    Mathf.RoundToInt(_drillUntil - Time.time) + "s");
            }
        }

        private static void TickCover()
        {
            Prune(Holders);
            if (Holders.Count == 0)
            {
                EndDrill(DrillLine.None);
                return;
            }

            if (Time.time >= _drillUntil)
            {
                EndDrill(DrillLine.Regroup);
            }
        }

        /// <summary>
        /// The squadmates who make up the base of fire: the rifleman and automatic rifleman roles.
        /// The leader is never one of them - it moves with the player.
        ///
        /// When the player is a rifleman himself the bots are left with the other three roles, so
        /// there may be no rifleman among them at all; the first follower takes the job instead,
        /// because a drill that does nothing reads as a broken key.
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
        private static void BreakContact()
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
            if (squad == null || player == null || _rallyRoutine != null)
            {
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
            _breakP1 = NextBound(player.Position(), away);
            _breakP2 = NextBound(_breakP1, away);
            _breakP3 = NextBound(_breakP2, away);

            _drill = Drill.Break;
            _drillSquad = squad;
            _drillSerial++;
            _drillUntil = Time.time + BreakSeconds;
            _drillStatus = "BREAKING CONTACT";
            _breakPhase = 1;
            _breakPhaseStart = Time.time;

            // First element gets set: it is the one that covers the first bound.
            for (int i = 0; i < First.Count; i++)
            {
                HoldAtCover(First[i], _breakThreat - First[i].actor.Position(), _drillUntil);
            }

            PlayerChat(BreakContactCall.Pick());
            SayLeader("break", BreakContactAck.Pick());

            if (CommandDiagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "lltb: break contact - first team " + First.Count + ", second team " + Second.Count +
                    ", bound " + Mathf.RoundToInt(Vector3.Distance(player.Position(), _breakP3)) +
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

            switch (_breakPhase)
            {
                case 1:
                    if (since < SetSeconds)
                    {
                        return;
                    }

                    SayElement(First, "set:1", SetCall.Pick());
                    SayLeader("on:1", OnCall.Pick());
                    BoundElement(Second, _breakP1, _drillUntil);
                    NextPhase(2);
                    break;

                case 2:
                    if (since < BoundSeconds && !AllArrived(Second))
                    {
                        return;
                    }

                    CoverElement(Second);
                    SayElement(Second, "set:2", SetCall.Pick());
                    SayLeader("on:2", OnOtherCall.Pick());
                    BoundElement(First, _breakP2, _drillUntil);
                    NextPhase(3);
                    break;

                case 3:
                    if (since < BoundSeconds && !AllArrived(First))
                    {
                        return;
                    }

                    CoverElement(First);
                    SayElement(First, "set:3", SetCall.Pick());
                    SayLeader("on:3", OnCall.Pick());
                    BoundElement(Second, _breakP3, _drillUntil);
                    NextPhase(4);
                    break;

                default:
                    if (since < BoundSeconds && !AllArrived(Second))
                    {
                        return;
                    }

                    CoverElement(Second);
                    SayElement(Second, "set:4", SetCall.Pick());
                    EndDrill(DrillLine.BreakDone);
                    break;
            }
        }

        private static void NextPhase(int phase)
        {
            _breakPhase = phase;
            _breakPhaseStart = Time.time;
        }

        /// <summary>A bound of one step away from the contact, or the same spot if the map ends.</summary>
        private static Vector3 NextBound(Vector3 from, Vector3 away)
        {
            Vector3 point = from + away * BoundStep;
            if (Tactics.SnapToNavmesh(ref point))
            {
                return point;
            }

            point = from + away * (BoundStep * 0.5f);
            return Tactics.SnapToNavmesh(ref point) ? point : from;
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
                if (ai.HasPath())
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
        /// The cover move has to be issued before the movement override: <c>FindCoverTowards</c>
        /// ends in <c>Goto</c>, and with the override already set the game drops that request. Once
        /// the path exists the bot walks it while the override is in place - the override stops new
        /// path requests, not the movement it is already doing.
        ///
        /// A bot that cannot find cover is still held: standing where it is and shooting at the
        /// enemy is what "stay and cover me" asks for.
        /// </summary>
        private static void HoldAtCover(AiActorController ai, Vector3 direction, float until)
        {
            if (!Usable(ai))
            {
                return;
            }

            if (!ai.HasCover())
            {
                ai.FindCoverTowards(direction);
            }

            ai.OverrideDefaultMovement();

            var command = CommandFor(ai);
            command.Moving = false;
            command.Point = Vector3.zero;
            command.Until = until;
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
            bool wasBreak = _drill == Drill.Break;
            int serial = _drillSerial;

            // The speaker has to be picked before the state is cleared: it is the squad, not the
            // drill, that says the last line.
            var speaker = line != DrillLine.None ? DrillSpeaker(_drillSquad) : null;

            ReleaseCommands();
            Holders.Clear();
            First.Clear();
            Second.Clear();

            _drill = Drill.None;
            _drillSquad = null;
            _drillUntil = 0f;
            _breakPhase = 0;
            _drillStatus = null;

            if (speaker != null)
            {
                SayAsLeader(speaker,
                            "drill:" + serial + (line == DrillLine.BreakDone ? ":done:break" : ":done:cover"),
                            line == DrillLine.BreakDone ? BreakDone.Pick() : RegroupCall.Pick());
            }

            if (CommandDiagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo("lltb: " + (wasBreak ? "break contact" : "cover me") +
                                                " finished; the squad is free to move again");
            }
        }

        // ------------------------------------------------------------------ helpers

        private static Squad PlayerSquad()
        {
            var fps = LocalPlayer.controller;
            return fps != null ? fps.playerSquad : null;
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

        /// <summary>
        /// The AI squadmate who speaks for a drill: the squad leader, or - when the player leads -
        /// the senior member, because the player's own lines are not voiced.
        /// </summary>
        private static AiActorController DrillSpeaker(Squad squad)
        {
            if (squad == null || LocalPlayer.actor == null || LocalPlayer.actor.dead)
            {
                return null;
            }

            var leader = squad.Leader() as AiActorController;
            if (leader != null && leader.actor != null && !leader.actor.dead)
            {
                return leader;
            }

            for (int i = 0; i < squad.aiMembers.Count; i++)
            {
                var ai = squad.aiMembers[i];
                if (ai != null && ai.actor != null && !ai.actor.dead)
                {
                    return ai;
                }
            }

            return null;
        }

        private static void SayLeader(string key, string message)
        {
            var speaker = DrillSpeaker(_drillSquad);
            if (speaker != null)
            {
                SayAsLeader(speaker, "drill:" + _drillSerial + ":" + key, message);
            }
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
        /// player when it is only a spot on the ground.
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
                return nearest.shortName;
            }

            Vector3 from = player.Position();
            return "the point at bearing " + Mathf.RoundToInt(Compass.BearingOf(from, point)) % 360 + ", " +
                   FormatDistance(Vector3.Distance(from, point));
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
                    ai.target.team != ai.actor.team)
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
                return _drillStatus;
            }

            return _drillStatus + " " + Mathf.Max(0, Mathf.RoundToInt(_drillUntil - Time.time)) + "s";
        }
    }
}
