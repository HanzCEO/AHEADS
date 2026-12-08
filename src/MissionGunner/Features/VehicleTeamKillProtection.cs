using System.Runtime.CompilerServices;
using UnityEngine;

namespace MissionGunner
{
    internal static class VehicleTeamKillProtection
    {
        private sealed class DriverHistory
        {
            internal int BotTeam;
        }

        private static readonly ConditionalWeakTable<Vehicle, DriverHistory> PreviousDrivers =
            new ConditionalWeakTable<Vehicle, DriverHistory>();

        internal static void RememberDriver(Vehicle vehicle, Seat seat, Actor leaver)
        {
            if (vehicle.seats.Count == 0 || seat != vehicle.seats[0])
            {
                return;
            }

            PreviousDrivers.Remove(vehicle);
            if (leaver != null && leaver.aiControlled)
            {
                // Ravenfield clears ownerTeam when the last occupant leaves. A moving vehicle
                // can still ram infantry or crash into another vehicle after its driver exits.
                PreviousDrivers.Add(vehicle, new DriverHistory { BotTeam = leaver.team });
            }
        }

        internal static bool IsFriendlyRam(Vehicle vehicle, Actor victim)
        {
            return VehicleSense.On && victim != null && (victim.aiControlled || VehicleSense.Natural) && victim.team >= 0 &&
                   victim.team == BotDriverTeam(vehicle);
        }

        internal static bool IsFriendlyCrash(Vehicle vehicle, Collider otherCollider)
        {
            if (!VehicleSense.On || otherCollider == null)
            {
                return false;
            }

            Hitbox hitbox = otherCollider.GetComponent<Hitbox>();
            Actor actor = hitbox != null ? hitbox.parent as Actor : null;
            if (actor == null)
            {
                actor = otherCollider.GetComponentInParent<Actor>();
            }

            if (IsFriendlyRam(vehicle, actor))
            {
                return true;
            }

            Vehicle otherVehicle = otherCollider.GetComponentInParent<Vehicle>();
            if (otherVehicle == null || otherVehicle == vehicle)
            {
                return false;
            }

            int team = BotDriverTeam(otherVehicle);
            if (team < 0)
            {
                return false;
            }

            foreach (Seat seat in vehicle.seats)
            {
                Actor occupant = seat != null ? seat.occupant : null;
                if (occupant != null && occupant.aiControlled && occupant.team == team)
                {
                    return true;
                }
            }

            return false;
        }

        private static int BotDriverTeam(Vehicle vehicle)
        {
            if (vehicle == null)
            {
                return -1;
            }

            Actor driver = vehicle.seats.Count > 0 && vehicle.seats[0] != null ? vehicle.Driver() : null;
            if (driver != null)
            {
                return driver.aiControlled ? driver.team : -1;
            }

            DriverHistory previous;
            return PreviousDrivers.TryGetValue(vehicle, out previous) ? previous.BotTeam : -1;
        }
    }
}
