// Standalone tests for the pure callout and optics math. Compiled with the production
// PerceptionMath.cs against the same minimal Unity doubles as the CalloutContext tests.
using System;

namespace UnityEngine
{
    public static class Mathf
    {
        public static float Max(float a, float b) { return Math.Max(a, b); }
        public static float Min(float a, float b) { return Math.Min(a, b); }
        public static float Clamp(float v, float a, float b) { return v < a ? a : (v > b ? b : v); }
        public static float Repeat(float t, float length)
        {
            if (length <= 0f) { return 0f; }
            float r = t - (float)Math.Floor(t / length) * length;
            return r < 0f ? r + length : r;
        }
        public static float Abs(float v) { return Math.Abs(v); }
        public static float Tan(float v) { return (float)Math.Tan(v); }
        public static int FloorToInt(float v) { return (int)Math.Floor(v); }
        public const float Deg2Rad = 0.0174532924f;
    }
    public struct Vector2
    {
        public float x, y;
        public Vector2(float x, float y) { this.x = x; this.y = y; }
        public static Vector2 zero { get { return new Vector2(0f, 0f); } }
        public static Vector2 operator +(Vector2 a, Vector2 b) { return new Vector2(a.x + b.x, a.y + b.y); }
        public static Vector2 operator -(Vector2 a, Vector2 b) { return new Vector2(a.x - b.x, a.y - b.y); }
    }
}
namespace UnityEngine
{
    public struct Vector3
    {
        public float x, y, z;
        public Vector3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
    }
}

internal static class PerceptionMathTests
{
    private static int passed;
    private static void Check(bool result, string name)
    {
        if (!result) { throw new Exception("FAIL: " + name); }
        passed++;
        Console.WriteLine("PASS: " + name);
    }

    private static void Direction(float heading, float bearing, string expected)
    {
        string actual = MissionGunner.PerceptionMath.RelativeDirection(heading, bearing);
        Check(actual == expected, "direction " + heading + " to " + bearing + " is '" + expected + "'" +
            (actual == expected ? "" : " (got '" + actual + "')"));
    }

    private static void Main()
    {
        // Sectors are 45 degrees wide, centred on each of the eight directions.
        Direction(0f, 0f, "to our front");
        Direction(0f, 22.4f, "to our front");
        Direction(0f, 22.6f, "to our front right");
        Direction(0f, 45f, "to our front right");
        Direction(0f, 67.4f, "to our front right");
        Direction(0f, 67.6f, "to our right");
        Direction(0f, 90f, "to our right");
        Direction(0f, 112.5f, "to our rear right");
        Direction(0f, 135f, "to our rear right");
        Direction(0f, 157.5f, "on our six");
        Direction(0f, 180f, "on our six");
        Direction(0f, 202.5f, "to our rear left");  // exact boundary falls to the next sector
        Direction(0f, 225f, "to our rear left");
        Direction(0f, 270f, "to our left");
        Direction(0f, 315f, "to our front left");
        Direction(0f, 359f, "to our front");
        Direction(180f, 0f, "on our six");
        Direction(180f, 180f, "to our front");
        Direction(90f, 270f, "on our six");
        Direction(45f, 350f, "to our front left");
        Direction(359f, 1f, "to our front");   // wraps across north
        Direction(1f, 359f, "to our front");   // wraps the other way

        // Magnification: a 60 deg base fov over a narrow aim fov scales the spot range up,
        // proportional to the tangent ratio, clamped to at most 8x and 2000 m.
        Check(MissionGunner.PerceptionMath.MagnifiedRange(350f, 60f, 60f) == 350f, "no magnification, no extension");
        float x4 = MissionGunner.PerceptionMath.MagnifiedRange(350f, 60f, 15.25f); // ~4x scope
        Check(x4 > 1400f && x4 < 1600f, "4x scope scales the range by the tangent ratio (got " + x4 + ")");
        Check(MissionGunner.PerceptionMath.MagnifiedRange(350f, 60f, 1f) == 2000f, "extreme magnification is capped");
        Check(MissionGunner.PerceptionMath.MagnifiedRange(100f, 60f, 90f) == 100f, "wider aim fov never shrinks the range");

        Console.WriteLine(passed + " tests passed.");
    }
}
