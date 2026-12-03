using UnityEngine;

namespace MissionGunner
{
    /// <summary>Current geometry, shared by visor and bots. Never falls back to seeing through a wall.</summary>
    internal static class SightRules
    {
        private const int Mask = 8392705; // world, vehicle hulls, visibility occluders; even when seated
        private static readonly RaycastHit[] Hits = new RaycastHit[64];

        internal static bool Visible(Actor viewer, Actor target, Vector3 eye)
        {
            if (viewer == null || target == null || target.dead || viewer == target) { return false; }
            Vector3 body = target.CenterPosition();
            if (Concealment.On && Concealment.HidesTarget(viewer, target, eye, body)) { return false; }
            // Two anatomical points allow a head above cover, not a guessed point above a prone man.
            return Clear(eye, body, viewer, target) ||
                   Clear(eye, Concealment.EyePosition(target), viewer, target);
        }

        internal static bool Clear(Vector3 from, Vector3 to, Actor viewer, Actor target)
        {
            Vector3 delta = to - from;
            float distance = delta.magnitude;
            if (distance < 0.02f) { return true; }
            // Reverse test also catches a camera clipped inside solid geometry (Unity rays starting
            // inside a collider do not hit that collider). A full buffer is ambiguous: fail closed.
            return Unblocked(from, delta / distance, distance, viewer, target) &&
                   Unblocked(to, -delta / distance, distance, viewer, target);
        }

        private static bool Unblocked(Vector3 origin, Vector3 direction, float distance, Actor viewer, Actor target)
        {
            int count = Physics.RaycastNonAlloc(origin, direction, Hits, distance, Mask, QueryTriggerInteraction.Collide);
            if (count == Hits.Length) { return false; }
            var ownVehicle = CalloutContext.VehicleOf(viewer);
            for (int i = 0; i < count; i++)
            {
                var collider = Hits[i].collider;
                if (collider == null) { continue; }
                var actor = collider.GetComponentInParent<Actor>();
                if (actor == viewer || actor == target) { continue; }
                if (ownVehicle != null && collider.GetComponentInParent<Vehicle>() == ownVehicle) { continue; }
                return false;
            }
            return true;
        }
    }
}
