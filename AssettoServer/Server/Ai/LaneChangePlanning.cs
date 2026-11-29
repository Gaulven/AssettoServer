using System;
using System.Collections.Generic;
using System.Numerics;
using AssettoServer.Server.Ai.Splines;

namespace AssettoServer.Server.Ai;

public static class LaneChangePlanning
{
    /// <summary>
    /// Minimum forward-vector alignment for two lanes to count as parallel.
    /// About 25 degrees.
    /// </summary>
    public const float MinParallelDot = 0.906307787f;

    /// <summary>
    /// Lateral blend for a lane change. This is a sine from π/2 to 3π/2,
    /// mapped so 0 sits on the source centerline and 1 sits on the destination.
    /// The slope is zero at both ends, so the car's heading matches each lane.
    /// </summary>
    public static float Weight(float progress)
    {
        if (progress <= 0)
            return 0;
        if (progress >= 1)
            return 1;

        return (1f - MathF.Cos(MathF.PI * progress)) * 0.5f;
    }

    /// <summary>
    /// Derivative of <see cref="Weight"/> with respect to progress. Zero at both ends.
    /// </summary>
    public static float WeightDerivative(float progress)
    {
        if (progress <= 0f || progress >= 1f)
            return 0f;

        return MathF.PI * 0.5f * MathF.Sin(MathF.PI * progress);
    }

    /// <summary>
    /// Reference speeds below this are treated as equal to the car's speed, so the ratio stays 1.
    /// </summary>
    private const float MinimumReferenceSpeedMs = 0.01f;

    /// <summary>
    /// One lane change. Aggression is a standard-normal score: positive is quicker.
    /// </summary>
    public readonly record struct LaneChangeManeuver(float DurationSeconds, float LengthMeters, float Aggression);

    /// <summary>
    /// Clamps applied while planning a lane change. These bound the normal curve, the speed ratio, and the resulting time and distance.
    /// </summary>
    public readonly record struct ManeuverLimits(
        float MaxAggression,
        float MinSpeedRatio,
        float MaxSpeedRatio,
        float MinDurationScale,
        float MaxDurationScale,
        float MinDurationSeconds,
        float MaxDurationSeconds,
        float MinLengthMeters)
    {
        public static ManeuverLimits Default { get; } = new(2.5f, 0.25f, 4f, 0.5f, 1.75f, 1.5f, 8f, 15f);
    }

    /// <summary>
    /// Duration is mostly a fixed time. Speed stretches it only by <paramref name="speedExponent"/>,
    /// and aggression, drawn from a normal curve, shortens or lengthens that time.
    /// Distance is speed multiplied by the resulting duration.
    /// </summary>
    public static LaneChangeManeuver PlanManeuver(
        float speedMs,
        float baseDurationSeconds,
        float referenceSpeedMs,
        float speedExponent,
        float aggressionSpread,
        ManeuverLimits limits,
        float? aggression = null)
    {
        float z = Math.Clamp(aggression ?? SampleStandardNormal(), -limits.MaxAggression, limits.MaxAggression);
        float speedRatio = referenceSpeedMs > MinimumReferenceSpeedMs ? speedMs / referenceSpeedMs : 1f;
        speedRatio = Math.Clamp(speedRatio, limits.MinSpeedRatio, limits.MaxSpeedRatio);
        float speedScale = MathF.Pow(speedRatio, speedExponent);
        float durationScale = Math.Clamp(1f - aggressionSpread * z, limits.MinDurationScale, limits.MaxDurationScale);
        float duration = Math.Clamp(baseDurationSeconds * speedScale * durationScale, limits.MinDurationSeconds, limits.MaxDurationSeconds);
        float length = MathF.Max(limits.MinLengthMeters, speedMs * duration);
        return new LaneChangeManeuver(duration, length, z);
    }

    public static float SampleStandardNormal()
    {
        double u1 = 1.0 - Random.Shared.NextDouble();
        double u2 = 1.0 - Random.Shared.NextDouble();
        return (float)(Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2));
    }

    /// <summary>
    /// Unit direction of the blended path. Lane tangents only point along the road, so the
    /// sideways term is the rate at which the sine shifts from one centerline to the other.
    /// </summary>
    public static Vector3 PathTangent(
        Vector3 sourcePosition,
        Vector3 targetPosition,
        Vector3 sourceTangent,
        Vector3 targetTangent,
        float progress,
        float lengthMeters,
        float sourceSegmentLength,
        float targetSegmentLength)
    {
        float weight = Weight(progress);
        float targetScale = sourceSegmentLength > 0.01f ? targetSegmentLength / sourceSegmentLength : 1f;
        var along = ((1f - weight) * sourceTangent) + (weight * targetTangent * targetScale);
        float lateral = lengthMeters > 0.01f ? WeightDerivative(progress) / lengthMeters : 0f;
        var path = along + ((targetPosition - sourcePosition) * lateral);

        if (path.LengthSquared() < 1e-8f)
            return sourceTangent.LengthSquared() > 1e-8f ? Vector3.Normalize(sourceTangent) : Vector3.UnitX;

        return Vector3.Normalize(path);
    }

    public static int SameDirectionNeighbor(ReadOnlySpan<SplinePoint> points, int pointId, int side)
    {
        if (side == 0 || (uint)pointId >= (uint)points.Length)
            return -1;

        int neighborId = side < 0 ? points[pointId].LeftId : points[pointId].RightId;
        if ((uint)neighborId >= (uint)points.Length)
            return -1;

        var forward = Forward(points, pointId);
        var neighborForward = Forward(points, neighborId);
        if (forward.LengthSquared() < 1e-4f || neighborForward.LengthSquared() < 1e-4f)
            return -1;

        float dot = Vector3.Dot(Vector3.Normalize(forward), Vector3.Normalize(neighborForward));
        return dot >= MinParallelDot ? neighborId : -1;
    }

    /// <summary>
    /// How far ahead the destination lane must be clear of one vehicle.
    /// Stopped traffic reserves the whole maneuver. Traffic at the AI car's speed reserves only the gap.
    /// The maneuver's share scales with how much slower that traffic is.
    /// </summary>
    public static float RequiredAheadClearance(float maneuverMeters, float gapAheadMeters, float ownSpeedMs, float trafficSpeedMs)
    {
        if (maneuverMeters < 0f)
            maneuverMeters = 0f;
        if (gapAheadMeters < 0f)
            gapAheadMeters = 0f;
        if (ownSpeedMs <= 0.01f)
            return gapAheadMeters + maneuverMeters;

        float closing = Math.Clamp((ownSpeedMs - MathF.Max(0f, trafficSpeedMs)) / ownSpeedMs, 0f, 1f);
        return gapAheadMeters + maneuverMeters * closing;
    }

    /// <summary>
    /// A destination-lane point. Negative <see cref="DistanceMeters"/> is behind the AI car and always blocks.
    /// Zero and positive are ahead, measured from the point beside the AI car.
    /// </summary>
    public readonly record struct LaneWindowPoint(int PointId, float DistanceMeters);

    /// <summary>
    /// Points on the destination lane that the maneuver will pass, plus the gap
    /// ahead of it and behind it. The same point may appear more than once.
    /// </summary>
    public static bool TryBuildWindow(
        ReadOnlySpan<SplinePoint> points,
        int startPointId,
        int side,
        float maneuverMeters,
        float gapAheadMeters,
        float gapBehindMeters,
        List<LaneWindowPoint> targetPoints)
    {
        targetPoints.Clear();
        if (maneuverMeters <= 0 || (uint)startPointId >= (uint)points.Length)
            return false;

        if (!AppendManeuverNeighbors(points, startPointId, side, maneuverMeters, targetPoints))
            return false;

        int neighbor = SameDirectionNeighbor(points, startPointId, side);
        if (neighbor < 0)
            return false;

        return AppendGapPoints(points, neighbor, maneuverMeters, gapAheadMeters, gapBehindMeters, targetPoints);
    }

    private static bool AppendManeuverNeighbors(
        ReadOnlySpan<SplinePoint> points,
        int startPointId,
        int side,
        float maneuverMeters,
        List<LaneWindowPoint> targetPoints)
    {
        float covered = 0;
        int source = startPointId;
        int steps = 0;
        while (source >= 0 && covered <= maneuverMeters)
        {
            if (++steps > 1000)
                return false;
            if (points[source].JunctionStartId >= 0)
                return false;

            int neighbor = SameDirectionNeighbor(points, source, side);
            if (neighbor < 0 || points[neighbor].JunctionStartId >= 0)
                return false;

            targetPoints.Add(new LaneWindowPoint(neighbor, covered));

            int next = points[source].NextId;
            float step = points[source].Length;
            if (next < 0 || step < 0.01f)
                return false;

            covered += step;
            source = next;
        }

        return covered >= maneuverMeters;
    }

    private static bool AppendGapPoints(
        ReadOnlySpan<SplinePoint> points,
        int neighbor,
        float maneuverMeters,
        float gapAheadMeters,
        float gapBehindMeters,
        List<LaneWindowPoint> targetPoints)
    {
        float behind = 0;
        int behindPoint = points[neighbor].PreviousId;
        int steps = 0;
        while (behindPoint >= 0 && behind <= gapBehindMeters)
        {
            if (++steps > 1000)
                return false;

            targetPoints.Add(new LaneWindowPoint(behindPoint, -1f));
            float step = points[behindPoint].Length;
            if (step < 0.01f)
                break;

            behind += step;
            behindPoint = points[behindPoint].PreviousId;
        }

        float ahead = 0;
        int point = neighbor;
        float aheadNeeded = maneuverMeters + gapAheadMeters;
        steps = 0;
        while (point >= 0 && ahead <= aheadNeeded)
        {
            if (++steps > 1000)
                return false;
            if (points[point].JunctionStartId >= 0)
                return false;

            targetPoints.Add(new LaneWindowPoint(point, ahead));

            int next = points[point].NextId;
            float step = points[point].Length;
            if (next < 0 || step < 0.01f)
                return ahead >= maneuverMeters;

            ahead += step;
            point = next;
        }

        return true;
    }

    private static Vector3 Forward(ReadOnlySpan<SplinePoint> points, int pointId)
    {
        int next = points[pointId].NextId;
        if ((uint)next >= (uint)points.Length)
            return Vector3.Zero;

        return points[next].Position - points[pointId].Position;
    }
}
