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

        Console.WriteLine("Suppression geometry tests passed.");
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) { throw new Exception(description); }
    }
}
