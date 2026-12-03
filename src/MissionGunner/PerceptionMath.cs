using UnityEngine;

namespace MissionGunner
{
    internal static class PerceptionMath
    {
        private static readonly string[] Directions =
        {
            "to our front", "to our front right", "to our right", "to our rear right",
            "on our six", "to our rear left", "to our left", "to our front left"
        };

        internal static string RelativeDirection(float heading, float bearing)
        {
            int sector = Mathf.FloorToInt((Mathf.Repeat(bearing - heading, 360f) + 22.5f) / 45f) % 8;
            return Directions[sector];
        }

        internal static bool Barycentric(Vector2 point, Vector2 a, Vector2 b, Vector2 c, out Vector2 weights)
        {
            Vector2 ab = b - a, ac = c - a, ap = point - a;
            float determinant = ab.x * ac.y - ab.y * ac.x;
            weights = Vector2.zero;
            if (Mathf.Abs(determinant) < 0.000001f) { return false; }
            float u = (ap.x * ac.y - ap.y * ac.x) / determinant;
            float v = (ab.x * ap.y - ab.y * ap.x) / determinant;
            if (u < -0.0001f || v < -0.0001f || u + v > 1.0001f) { return false; }
            weights = new Vector2(u, v);
            return true;
        }

        internal static float MagnifiedRange(float baseRange, float normalFov, float aimedFov)
        {
            float gain = Mathf.Tan(normalFov * Mathf.Deg2Rad * 0.5f) /
                         Mathf.Max(0.01f, Mathf.Tan(aimedFov * Mathf.Deg2Rad * 0.5f));
            return Mathf.Min(2000f, baseRange * Mathf.Clamp(gain, 1f, 8f));
        }
    }
}
