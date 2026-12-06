using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Where the player's own squad is being taken: the one place the whole HUD can point at and
    /// call "there". The squad's leader - the AI leading the fire team when the player is not the
    /// one leading it - is given his orders by the game's own OrderManager, and the player already
    /// hears them on the squad radio (feature 7). This is the same order made visible: the platoon
    /// map marks the destination (feature 10) and the compass points at its bearing (feature 6),
    /// so the order can be followed without hunting for the spoken bearing.
    ///
    /// Nothing is recorded here. The player's squad's current order is read straight from the game
    /// each time it is wanted, so the marker cannot go stale: a re-planned order, a taken
    /// objective, a squad that is disbanded are all reflected the frame they happen, and there is
    /// nothing to reset between lives. Only orders with a single destination are pointed at -
    /// attack, defend, move and patrol-base. Roam and waypoint patrol have no one place to point
    /// at, and neither has an order to repair.
    /// </summary>
    internal static class SquadObjective
    {
        /// <summary>
        /// The squad's objective, if it has one. The position is where the order points this frame
        /// - an order on another squad moves with that squad - and the label is the order in words
        /// readable at a glance, "ATTACK Hilltop", or the verb alone when the order names no place.
        /// </summary>
        internal static bool TryGet(out Vector3 position, out string label)
        {
            var fps = LocalPlayer.controller;
            return TryGet(fps != null ? fps.playerSquad : null, out position, out label);
        }

        internal static bool TryGet(Squad squad, out Vector3 position, out string label)
        {
            position = Vector3.zero;
            label = null;
            if (squad == null || squad.disbanded)
            {
                return false;
            }

            if (Lltb.TryGetPositionOrder(squad, out position, out label)) { return true; }

            var order = squad.order;
            if (order == null ||
                (order.target == null && order.targetSquad == null && !order.hasOverrideTargetPosition))
            {
                return false;
            }

            string verb;
            switch (order.type)
            {
                case Order.OrderType.Attack: verb = "ATTACK"; break;
                case Order.OrderType.Defend: verb = "DEFEND"; break;
                case Order.OrderType.Move: verb = "MOVE"; break;
                case Order.OrderType.PatrolBase: verb = "PATROL"; break;
                default: return false; // roam, repair and waypoint patrol name no one place
            }

            position = order.ResolveCurrentTargetPosition();

            // The place's own name when the order names a place; the verb alone when it does not.
            if (order.target != null && !string.IsNullOrEmpty(order.target.shortName))
            {
                label = verb + " " + PlaceNames.Of(order.target);
            }
            else
            {
                label = verb;
            }

            return true;
        }
    }
}
