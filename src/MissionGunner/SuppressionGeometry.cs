using UnityEngine;

namespace MissionGunner
{
    internal static class SuppressionGeometry
    {
        // Find the closest points on the finite movement and shot segments. A point query
        // (from == to) measures local exposure. An outward step from an exposed position
        // can leave the lane when its closest approach is where the bot already stands.
        internal static float DistanceToLane(Vector3 from, Vector3 to, Vector3 shotFrom, Vector3 shotTo,
                                             out Vector3 at, out Vector3 shotPoint)
        {
            const float epsilon = 0.000001f;
            Vector3 move = to - from;
            Vector3 shot = shotTo - shotFrom;
            Vector3 offset = from - shotFrom;
            float moveLength = move.sqrMagnitude;
            float shotLength = shot.sqrMagnitude;
            float alongMove = 0f;
            float alongShot = 0f;
            float moveOffset = Vector3.Dot(move, offset);

            if (shotLength <= epsilon)
            {
                if (moveLength > epsilon) { alongMove = Mathf.Clamp01(-moveOffset / moveLength); }
            }
            else
            {
                float shotOffset = Vector3.Dot(shot, offset);
                if (moveLength > epsilon)
                {
                    float alignment = Vector3.Dot(move, shot);
                    float determinant = moveLength * shotLength - alignment * alignment;
                    if (determinant > epsilon * moveLength * shotLength)
                    {
                        alongMove = Mathf.Clamp01((alignment * shotOffset - moveOffset * shotLength) /
                                                  determinant);
                    }

                    alongShot = (alignment * alongMove + shotOffset) / shotLength;
                    if (alongShot < 0f)
                    {
                        alongMove = Mathf.Clamp01(-moveOffset / moveLength);
                    }
                    else if (alongShot > 1f)
                    {
                        alongMove = Mathf.Clamp01((alignment - moveOffset) / moveLength);
                    }
                }
                else
                {
                    alongShot = shotOffset / shotLength;
                }
                alongShot = Mathf.Clamp01(alongShot);
            }

            at = from + move * alongMove;
            shotPoint = shotFrom + shot * alongShot;
            float distance = (at - shotPoint).magnitude;
            if (moveLength > epsilon && alongMove <= 0.01f)
            {
                Vector3 nearestToEnd = shotFrom;
                if (shotLength > epsilon)
                {
                    nearestToEnd += shot * Mathf.Clamp01(Vector3.Dot(to - shotFrom, shot) / shotLength);
                }
                float clearDistance = distance + 0.35f;
                if ((to - nearestToEnd).sqrMagnitude > clearDistance * clearDistance)
                {
                    return float.PositiveInfinity;
                }
            }
            return distance;
        }
    }
}
