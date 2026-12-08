using System;
using System.Collections.Generic;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// The fire team and vehicles, when an AI leads it.
    ///
    /// Vanilla squad vehicles are built for all-AI squads and break a fire team with a player in it:
    ///   * <c>EnterVehicle</c> kicks members out of the squad when the vehicle has fewer seats than
    ///     the AI members, so part of the team drives off and the rest is no longer the team.
    ///   * <c>UpdateVehicleStatus</c> splits off everyone not seated once the vehicle is full - which
    ///     can be the player, who then has a squad of one.
    ///   * <c>FpsActorController.StartSeated</c> takes the player's squad over the vehicle it is
    ///     sitting in on every seat entry, a seat change included, and <c>Vehicle.KickOutSquad</c>
    ///     then exits the claiming squad: with no player leader that is the fire team itself, so it
    ///     bails out of the vehicle it is mounting and the game orders it straight back in.
    ///   * The vehicle waits for every member, the player included, but nobody says where it is.
    ///
    /// Here the fire team rides together or walks together. A vehicle that cannot seat the whole team,
    /// player included, is refused and the team goes on foot - but a vehicle the player has already
    /// got into is theirs, whatever the seat count says, and the team rides what fits. The leader says
    /// where the vehicle is, reminds the player while it waits, and gives up on it if the player does
    /// not come. If the player gets out, the team gets out with them. The fire team is never split by a
    /// vehicle except for members who do not fit once the player is aboard, and it is never made to
    /// abandon a boat the player is sitting in. Changing seats does not make it get out either.
    /// </summary>
    internal static partial class Lltb
    {
        private const float MountReminder = 15f;
        private const float MountGiveUp = 45f;
        private const float RefuseAfterGiveUp = 60f;

        // Vehicle calls, each in several wordings. Placeholders: the vehicle name, the bearing and
        // range phrase from WhereVehicle.
        private static readonly PhraseSet MountNow = new PhraseSet(
            "Mount up!",
            "Everybody in!",
            "Load up, we're moving!",
            "Get in, we're rolling!",
            "On the vehicle, mount up!",
            "Load up, let's go!",
            "Everybody aboard!",
            "In you go, we're moving!");

        private static readonly PhraseSet MountPrompt = new PhraseSet(
            "Mount up, get in the {0}{1}!",
            "Get in the {0}{1}, let's go!",
            "We're on the {0}{1}, mount up!",
            "Come on, the {0}{1}, mount up!",
            "The {0}{1}, get in!",
            "Over here, the {0}{1}!",
            "Onto the {0}{1}, we're rolling!",
            "Your ride, the {0}{1}, get in!");

        private static readonly PhraseSet MountWait = new PhraseSet(
            "Waiting on you, the {0}{1}!",
            "We're holding for you, {0}{1}!",
            "Still waiting on you, {0}{1}!",
            "We need you, the {0}{1}!",
            "Come on, {0}{1}, we're waiting!",
            "We can't go without you, {0}{1}!",
            "Standing by, {0}{1}!",
            "The {0}{1} is waiting on you!");

        private static readonly PhraseSet MountAbandon = new PhraseSet(
            "Forget the {0}, we move on foot!",
            "Leave the {0}, we walk!",
            "The {0} is not happening, on foot!",
            "Abandon the {0}, we go on foot!",
            "The {0} is holding us up, we walk!",
            "No more waiting, we leave the {0}!",
            "Ditch the {0}, on foot!");

        private static readonly PhraseSet NoRoom = new PhraseSet(
            "No room for all of us, we go on foot!",
            "Not enough seats, we walk!",
            "We don't all fit, on foot!",
            "No seats for the team, we walk!",
            "Too many of us, we go on foot!",
            "That's not enough seats, we walk!",
            "We're not splitting, on foot!");

        private static readonly PhraseSet PlayerDismounted = new PhraseSet(
            "Everybody out, we move on foot!",
            "Off the vehicle, we go on foot!",
            "Dismount, we're walking!",
            "Out, we're walking!",
            "Off, everybody, we move!",
            "Dismount, on foot!",
            "Everybody off, we're on foot!");

        private static readonly PhraseSet ExitVehicle = new PhraseSet(
            "Dismount! Everybody out!",
            "Everybody out!",
            "Off the vehicle, go!",
            "Out! Move!",
            "Dismount, move out!",
            "Everybody off, go!",
            "Out of the vehicle!");

        private static Vehicle _mountVehicle;
        private static float _mountSince;
        private static float _mountReminded;
        private static bool _playerWasAboard;
        private static bool _onFootPending;
        private static bool _quietExit;
        private static Vehicle _refusedVehicle;
        private static float _refusedUntil;
        private static Vehicle _loggedSeats;

        private static void ResetVehicles()
        {
            _mountVehicle = null;
            _playerWasAboard = false;
            _onFootPending = false;
            _refusedVehicle = null;
            _refusedUntil = 0f;
            _loggedSeats = null;
        }

        /// <summary>The player's squad, while an AI leads it.</summary>
        private static bool IsAiLedPlayerSquad(Squad squad)
        {
            var fps = LocalPlayer.controller;
            return On && squad != null && fps != null && squad == fps.playerSquad &&
                   LocalPlayer.actor != null && !LocalPlayer.actor.dead && !squad.HasPlayerLeader();
        }

        /// <summary>
        /// Called from the <c>Squad.EnterVehicle</c> prefix. False refuses the vehicle: the claim is
        /// dropped and the fire team carries out its order on foot.
        /// </summary>
        internal static bool AllowSquadVehicle(Squad squad, Vehicle vehicle)
        {
            if (!IsAiLedPlayerSquad(squad) || vehicle == null)
            {
                return true;
            }

            bool refused = vehicle == _refusedVehicle && Time.time < _refusedUntil;
            int seats = SeatsFor(squad, vehicle);

            if (PlayerAboard(vehicle))
            {
                // The player is already in it: their decision wins over the arithmetic. Mounting is
                // what the game has just ordered; refusing here dropped the claim and sent the team
                // off on foot while the player sat in a boat nobody was crewing.
                if (Diagnostic.Value && _loggedSeats != vehicle)
                {
                    _loggedSeats = vehicle;
                    MissionGunnerPlugin.Log.LogInfo(
                        "lltb: mounting " + vehicle.name + " with the player aboard (" + seats +
                        " seats for " + squad.members.Count + ")");
                }

                return true;
            }

            if (refused || seats < squad.members.Count)
            {
                if (Diagnostic.Value)
                {
                    MissionGunnerPlugin.Log.LogInfo(
                        "lltb: refused " + vehicle.name + " for the fire team (" + seats + " seats for " +
                        squad.members.Count + (refused ? ", given up on" : "") + ")");
                }

                if (squad.squadVehicle == vehicle)
                {
                    squad.DropSquadVehicleClaim();
                }

                return false;
            }

            // UpdateOrders calls EnterVehicle again every frame until everyone is seated; only the
            // first call is a command.
            if (_mountVehicle != vehicle)
            {
                _mountVehicle = vehicle;
                _mountSince = Time.time;
                _mountReminded = Time.time;

                var leader = SpeakingLeader(squad);
                if (leader != null)
                {
                    SayAsLeader(leader, "mount:" + vehicle.GetInstanceID(), PlayerAboard(vehicle)
                        ? MountNow.Pick()
                        : MountPrompt.Format(vehicle.name, WhereVehicle(vehicle.transform.position)));
                }
            }

            return true;
        }

        /// <summary>
        /// Called from the <c>Vehicle.KickOutSquad</c> prefix. False leaves the claiming squad where
        /// it is: a squad cannot take a vehicle off itself.
        ///
        /// <c>FpsActorController.StartSeated</c> calls <c>Squad.PlayerSquadTakeOverSquadVehicle</c>
        /// on **every** seat entry, and a seat change is an entry - <c>Actor.SwitchSeat</c> leaves
        /// the old seat and enters the new one through <c>Actor.EnterSeat</c>. Take-over calls
        /// <c>Vehicle.KickOutSquad(false)</c>: with <c>allowKickingPlayerSquad</c> off, the game exits
        /// the squad that claimed the vehicle unless that squad has a player leader. It means "do not
        /// take the vehicle off the player's squad", but it tests for a player *leader*, and an AI-led
        /// fire team (<see cref="IsAiLedPlayerSquad"/>) has none - so the claiming squad is the
        /// player's own and the team is made to bail out of the vehicle it is mounting, the leader
        /// shouting "Everybody out!", only for <c>PlayerOrderEnterVehicle</c>, called right after, to
        /// send it back in. The team gets out and back in on every seat change.
        ///
        /// Only this squad's own claim is protected: another squad's vehicle is the game's intended
        /// take-over, and <c>allowKickingPlayerSquad</c> (a trigger emptying the vehicle) is left
        /// alone.
        /// </summary>
        internal static bool AllowKickOutSquad(Vehicle vehicle, bool allowKickingPlayerSquad)
        {
            if (allowKickingPlayerSquad || vehicle == null || !IsAiLedPlayerSquad(vehicle.claimingSquad))
            {
                return true;
            }

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "lltb: kept the fire team in " + vehicle.name + " instead of kicking it out of its own vehicle");
            }

            return false;
        }

        /// <summary>
        /// Called from the <c>Squad.SplitSquad</c> prefix. False keeps the fire team whole; it gets out
        /// of the vehicle instead, on the next tick (the caller is still using the vehicle).
        ///
        /// The exception is a squad that is already aboard with the player. The game splits a full
        /// vehicle's unseated members off ("Splitting squad because some members are stranded"), which
        /// happens while the last of the team is still walking to it, and it happens every time the
        /// team outnumbers the seats. Dismounting everyone for that dumped the player's own boat
        /// ("No room for all of us, we go on foot!") the moment they took a seat, so when the player
        /// is aboard the stranded members are split off instead and follow on foot. The player keeps
        /// the vehicle they got into.
        /// </summary>
        internal static bool AllowSquadSplit(Squad squad)
        {
            // Only the vehicle splits; scripts and game modes may still split the team on purpose.
            if (!IsAiLedPlayerSquad(squad) || !squad.HasSquadVehicle())
            {
                return true;
            }

            var vehicle = squad.squadVehicle;

            if (vehicle != null && !vehicle.dead && !vehicle.burning && PlayerAboard(vehicle))
            {
                if (Diagnostic.Value)
                {
                    MissionGunnerPlugin.Log.LogInfo(
                        "lltb: split off the members of " + vehicle.name + " that did not fit, keeping the player aboard");
                }

                return true;
            }

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo("lltb: kept the fire team together instead of splitting it");
            }

            _onFootPending = true;
            return false;
        }

        /// <summary>
        /// Called from the <c>Squad.ExitVehicle</c> prefix. False leaves the fire team where it is: it
        /// does not abandon a boat the player is sitting in, out on the water.
        ///
        /// Every way the game dismounts a squad comes through here - a route the vehicle cannot walk
        /// (<c>CarryOutOrder</c>), a leader finishing a segment, a full vehicle splitting its stranded
        /// members, a take-over by someone else. Several of them decided to dismount for reasons that
        /// had nothing to do with the player wanting out, and each of them emptied the boat the player
        /// had just boarded and left the squad swimming, hunting a ground vehicle.
        ///
        /// Only a watercraft in water is held back. A boat that has been beached is meant to be left -
        /// that is what <c>MoveToSpawnPoint</c> plans with its landing zones - and a land vehicle that
        /// stops being useful puts the squad on solid ground, which is what the player can already see
        /// and act on. The player's own way out is unaffected: it arrives as
        /// <see cref="GoOnFoot"/>, which sets <see cref="_quietExit"/>, and so does a wreck.
        /// </summary>
        internal static bool AllowSquadExit(Squad squad)
        {
            if (!IsAiLedPlayerSquad(squad))
            {
                return true;
            }

            var vehicle = squad.squadVehicle;
            if (vehicle == null || vehicle.dead || vehicle.burning)
            {
                return true;
            }

            // Our own dismount: the player left it, or the team gave it up.
            if (_quietExit || !PlayerAboard(vehicle))
            {
                return true;
            }

            // Ashore, or not a boat: getting out is the sensible thing and nothing is lost.
            if (!vehicle.IsWatercraft() || !vehicle.IsInWater())
            {
                return true;
            }

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "lltb: kept the fire team aboard " + vehicle.name + " instead of leaving the player alone at sea");
            }

            return false;
        }

        /// <summary>Called from <see cref="Tick"/>, outside the squad's own update.</summary>
        private static void UpdateSquadVehicle(Squad squad)
        {
            if (!IsAiLedPlayerSquad(squad))
            {
                _mountVehicle = null;
                _playerWasAboard = false;
                _onFootPending = false;
                return;
            }

            var leader = SpeakingLeader(squad);
            var vehicle = squad.squadVehicle;

            if (_onFootPending)
            {
                _onFootPending = false;
                if (vehicle != null)
                {
                    GoOnFoot(squad, vehicle, NoRoom.Pick());
                }

                return;
            }

            if (vehicle == null || vehicle.dead)
            {
                _mountVehicle = null;
                _playerWasAboard = false;
                return;
            }

            if (PlayerAboard(vehicle))
            {
                _playerWasAboard = true;
                return;
            }

            if (_playerWasAboard)
            {
                // The player got out of the team's vehicle: the team goes with them.
                _playerWasAboard = false;
                GoOnFoot(squad, vehicle, PlayerDismounted.Pick());
                return;
            }

            if (_mountVehicle != vehicle)
            {
                _mountVehicle = vehicle;
                _mountSince = Time.time;
                _mountReminded = Time.time;
            }

            float waited = Time.time - _mountSince;
            if (waited >= MountGiveUp)
            {
                GoOnFoot(squad, vehicle, MountAbandon.Format(vehicle.name));
                return;
            }

            if (Time.time - _mountReminded >= MountReminder && leader != null)
            {
                _mountReminded = Time.time;
                SayAsLeader(leader, "remind:" + vehicle.GetInstanceID(),
                            MountWait.Format(vehicle.name, WhereVehicle(vehicle.transform.position)));
            }
        }

        private static void GoOnFoot(Squad squad, Vehicle vehicle, string message)
        {
            _refusedVehicle = vehicle;
            _refusedUntil = Time.time + RefuseAfterGiveUp;
            _mountVehicle = null;
            _playerWasAboard = false;

            // The leader says why instead of the plain "Dismount!" the ExitVehicle postfix would add.
            _quietExit = true;
            try
            {
                squad.ContinueOnFoot();
            }
            finally
            {
                _quietExit = false;
            }

            var leader = SpeakingLeader(squad);
            if (leader != null)
            {
                SayAsLeader(leader, "onfoot:" + vehicle.GetInstanceID(), message);
            }
        }

        /// <summary>Seats the fire team could use: empty ones and ones its own members already hold.</summary>
        private static int SeatsFor(Squad squad, Vehicle vehicle)
        {
            int seats = 0;
            for (int i = 0; i < vehicle.seats.Count; i++)
            {
                var seat = vehicle.seats[i];
                if (!seat.IsOccupied() || (seat.occupant != null && squad.members.Contains(seat.occupant.controller)))
                {
                    seats++;
                }
            }

            return seats;
        }

        private static bool PlayerAboard(Vehicle vehicle)
        {
            var player = LocalPlayer.actor;
            return player != null && player.IsSeated() && player.seat != null && player.seat.vehicle == vehicle;
        }

        internal static bool WaitingForPlayer(AiActorController driver)
        {
            if (driver == null || driver.actor == null || driver.actor.dead || !driver.actor.IsSeated() ||
                driver.actor.seat == null || !driver.actor.IsDriver() || !IsAiLedPlayerSquad(driver.squad)) { return false; }
            var vehicle = driver.actor.seat.vehicle;
            return vehicle != null && !vehicle.dead && !vehicle.burning &&
                driver.squad.squadVehicle == vehicle && !PlayerAboard(vehicle) &&
                LocalPlayer.actor != null && !LocalPlayer.actor.dead;
        }

        /// <summary>
        /// Called from the <c>Actor.EnterSeat</c> prefix: gives the player the seat they aimed at
        /// even when a squadmate is sitting in it.
        ///
        /// <c>Actor.EnterSeat</c> refuses an occupied seat when the vehicle's
        /// <c>allowPlayerSeatSwap</c> is off - which is how a small vehicle like a boat is usually
        /// authored - even though the player's own use ray asks to kick the occupant out. So once the
        /// fire team has boarded, every passenger seat is "taken" and the only seat the player can
        /// get into is the driver's, whichever one they aimed at. It reads as the game forcing the
        /// player to drive.
        ///
        /// A squadmate standing up is the right answer: the player's choice of seat comes first in
        /// their own vehicle, and the bot takes another free seat, or walks.
        /// </summary>
        internal static bool TakeSeatFromSquadmate(Actor actor, Seat seat, bool kickOutOccupant)
        {
            if (!kickOutOccupant || actor == null || seat == null || LocalPlayer.actor != actor)
            {
                return false;
            }

            var vehicle = seat.vehicle;
            var occupant = seat.occupant;
            if (vehicle == null || vehicle.allowPlayerSeatSwap || occupant == null || occupant == actor ||
                occupant.dead || !occupant.aiControlled)
            {
                return false;
            }

            var squad = LocalPlayer.controller != null ? LocalPlayer.controller.playerSquad : null;
            if (squad == null || occupant.controller == null || !squad.members.Contains(occupant.controller))
            {
                return false;
            }

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo(
                    "lltb: moved a squadmate out of " + vehicle.name + "'s seat " + vehicle.seats.IndexOf(seat) +
                    " for the player");
            }

            occupant.LeaveSeat(false);
            return true;
        }

        /// <summary>Gives the squad a direction and range to a vehicle the player needs to walk to.</summary>
        private static string WhereVehicle(Vector3 position)
        {
            var player = LocalPlayer.actor;
            if (player == null)
            {
                return "";
            }

            if (Flat(position - player.Position()).sqrMagnitude < 100f)
            {
                return "";
            }

            var squad = PlayerSquad();
            Vector3 center = SquadCalloutOrigin(squad, player.Position());
            return ", " + SquadDirectionWords(squad, center, Compass.BearingOf(center, position)) +
                   ", " + FormatDistance(Flat(position - center).magnitude);
        }
    }
}
