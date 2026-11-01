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
    ///   * The vehicle waits for every member, the player included, but nobody says where it is.
    ///
    /// Here the fire team rides together or walks together. A vehicle that cannot seat the whole team,
    /// player included, is refused and the team goes on foot. The leader says where the vehicle is,
    /// reminds the player while it waits, and gives up on it if the player does not come. If the
    /// player gets out, the team gets out with them. The fire team is never split.
    /// </summary>
    internal static partial class Lltb
    {
        private const float MountReminder = 15f;
        private const float MountGiveUp = 45f;
        private const float RefuseAfterGiveUp = 60f;

        // Vehicle calls, each in several wordings. Placeholders: the vehicle name, the bearing and
        // range phrase from WhereFromPlayer.
        private static readonly PhraseSet MountNow = new PhraseSet(
            "Mount up!",
            "Everybody in!",
            "Load up, we're moving!");

        private static readonly PhraseSet MountPrompt = new PhraseSet(
            "Mount up, get in the {0}{1}!",
            "Get in the {0}{1}, let's go!",
            "We're on the {0}{1}, mount up!",
            "Come on, the {0}{1}, mount up!");

        private static readonly PhraseSet MountWait = new PhraseSet(
            "Waiting on you, the {0}{1}!",
            "We're holding for you, {0}{1}!",
            "Still waiting on you, {0}{1}!");

        private static readonly PhraseSet MountAbandon = new PhraseSet(
            "Forget the {0}, we move on foot!",
            "Leave the {0}, we walk!",
            "The {0} is not happening, on foot!");

        private static readonly PhraseSet NoRoom = new PhraseSet(
            "No room for all of us, we go on foot!",
            "Not enough seats, we walk!",
            "We don't all fit, on foot!");

        private static readonly PhraseSet PlayerDismounted = new PhraseSet(
            "Everybody out, we move on foot!",
            "Off the vehicle, we go on foot!",
            "Dismount, we're walking!");

        private static readonly PhraseSet ExitVehicle = new PhraseSet(
            "Dismount! Everybody out!",
            "Everybody out!",
            "Off the vehicle, go!");

        private static Vehicle _mountVehicle;
        private static float _mountSince;
        private static float _mountReminded;
        private static bool _playerWasAboard;
        private static bool _onFootPending;
        private static bool _quietExit;
        private static Vehicle _refusedVehicle;
        private static float _refusedUntil;

        private static void ResetVehicles()
        {
            _mountVehicle = null;
            _playerWasAboard = false;
            _onFootPending = false;
            _refusedVehicle = null;
            _refusedUntil = 0f;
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
                        : MountPrompt.Format(vehicle.name, WhereFromPlayer(vehicle.transform.position)));
                }
            }

            return true;
        }

        /// <summary>
        /// Called from the <c>Squad.SplitSquad</c> prefix. False keeps the fire team whole; it gets out
        /// of the vehicle instead, on the next tick (the caller is still using the vehicle).
        /// </summary>
        internal static bool AllowSquadSplit(Squad squad)
        {
            // Only the vehicle splits; scripts and game modes may still split the team on purpose.
            if (!IsAiLedPlayerSquad(squad) || !squad.HasSquadVehicle())
            {
                return true;
            }

            if (Diagnostic.Value)
            {
                MissionGunnerPlugin.Log.LogInfo("lltb: kept the fire team together instead of splitting it");
            }

            _onFootPending = true;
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
                            MountWait.Format(vehicle.name, WhereFromPlayer(vehicle.transform.position)));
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

        /// <summary>", bearing 120, 40 meters" from the player, who is the one who has to walk there.</summary>
        private static string WhereFromPlayer(Vector3 position)
        {
            var player = LocalPlayer.actor;
            if (player == null)
            {
                return "";
            }

            Vector3 from = player.Position();
            float distance = Flat(position - from).magnitude;
            if (distance < 10f)
            {
                return "";
            }

            return ", bearing " + (Mathf.RoundToInt(Compass.BearingOf(from, position)) % 360) + ", " +
                   FormatDistance(distance);
        }
    }
}
