using System;
using MissionGunner;
using UnityEngine;

internal static class SuppressionGeometryTests
{
    private static void Main()
    {
        var shotFrom = new Vector3(-5f, 0f, 0f);
        var shotTo = new Vector3(5f, 0f, 0f);
        Vector3 at, shotPoint;

        float distance = SuppressionGeometry.DistanceToLane(new Vector3(0f, 0f, -4f),
            new Vector3(0f, 0f, 4f), shotFrom, shotTo, out at, out shotPoint);
        Check(distance == 0f && at == Vector3.zero && shotPoint == Vector3.zero,
              "a crossing is found between two endpoints outside the lane");

        distance = SuppressionGeometry.DistanceToLane(new Vector3(7f, 0f, -4f),
            new Vector3(7f, 0f, 4f), shotFrom, shotTo, out at, out shotPoint);
        Check(distance == 2f && shotPoint == shotTo, "a trace ends at its impact instead of projecting forward");

        distance = SuppressionGeometry.DistanceToLane(new Vector3(0f, 0f, 1f),
            new Vector3(0f, 0f, 4f), shotFrom, shotTo, out at, out shotPoint);
        Check(float.IsPositiveInfinity(distance), "an outward route can leave the edge of a lane");

        distance = SuppressionGeometry.DistanceToLane(new Vector3(0f, 0f, 1f),
            new Vector3(4f, 0f, 1f), shotFrom, shotTo, out at, out shotPoint);
        Check(distance == 1f, "parallel movement next to fire stays exposed");

        var eye = new Vector3(0f, 3f, 0f);
        distance = SuppressionGeometry.DistanceToLane(eye, eye, shotFrom, shotTo, out at, out shotPoint);
        Check(distance == 3f && at == eye, "stationary exposure uses three-dimensional distance");

        distance = SuppressionGeometry.DistanceToLane(shotTo, shotTo, shotFrom, shotTo, out at, out shotPoint);
        Check(distance == 0f && shotPoint == shotTo, "an impact near a stationary bot counts");

        CheckResponse();
        Console.WriteLine("Suppression geometry and response tests passed.");
    }

    private static void CheckResponse()
    {
        const float radius = 7.5f;
        float mid = SuppressionResponse.Proximity(radius / 2f, radius);
        Check(mid > 0.5f && mid < 0.7f, "a mid-range miss has a stronger response than linear falloff");
        Check(SuppressionResponse.Proximity(radius, radius) == 0f &&
              SuppressionResponse.Proximity(0f, 0f) == 0f &&
              SuppressionResponse.Proximity(radius - 0.01f, radius) < 0.01f,
              "disabled and edge-of-range misses cannot create a strong pulse");

        var fire = new SuppressionResponse();
        Check(fire.RegisterMiss(mid, 0f) && fire.Startle == mid && fire.Pressure > 0.4f,
              "a single miss triggers a visible pulse and starts building pressure immediately");
        float firstPressure = fire.Pressure;
        Check(!fire.RegisterMiss(mid * 0.4f, 0.01f) && fire.Startle == mid && fire.Pressure > firstPressure,
              "a weaker round adds pressure without changing the active pulse direction");
        float burstPressure = fire.Pressure;
        fire.Advance(0.09f, 0.08f);
        Check(fire.Startle < mid && fire.Pressure == burstPressure,
              "a weaker round does not erase the recovery delay from a stronger miss");

        for (int i = 0; i < 15; i++) { fire.RegisterMiss(mid, 0.1f + i * 0.03f); }
        Check(fire.Pressure > 0.99f && fire.Pressure <= 1f, "a sustained burst builds bounded pressure");
        fire.Advance(0.75f, 0.25f);
        Check(fire.Startle < 0.2f && fire.Pressure > 0.85f, "the pulse clears before the sustained effect");
        for (int i = 1; i <= 300; i++) { fire.Advance(0.75f + i / 60f, 1f / 60f); }
        Check(fire.Startle == 0f && fire.Pressure == 0f, "the response fully releases after fire stops");

        Check(SuppressionResponse.ShakenSpread(0f) == 1f &&
              SuppressionResponse.ShakenSpread(-1f) == 1f &&
              SuppressionResponse.ShakenSpread(2f) == SuppressionResponse.ShakenSpread(1f),
              "a bot that is not suppressed fires with its own spread");
        float flinch = SuppressionResponse.ShakenSpread(0.4f);
        float pinned = SuppressionResponse.ShakenSpread(1f);
        Check(flinch > 1f && flinch < 1.6f && pinned > 3f && pinned < 3.6f,
              "a flinch widens the cone a little and a burst on the position widens it a lot");
        Check(SuppressionResponse.ShakenSpread(0.7f) < (flinch + pinned) * 0.5f,
              "the cone widens with the square of the pressure, not linearly");
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) { throw new Exception(description); }
    }
}
