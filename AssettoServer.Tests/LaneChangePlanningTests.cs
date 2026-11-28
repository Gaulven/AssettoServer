using System.Numerics;
using AssettoServer.Server.Ai;
using AssettoServer.Server.Ai.Splines;
using NUnit.Framework;

namespace AssettoServer.Tests;

public class LaneChangePlanningTests
{
    [Test]
    public void BlendStartsAndEndsLevel()
    {
        Assert.That(LaneChangePlanning.Weight(0), Is.EqualTo(0).Within(1e-5));
        Assert.That(LaneChangePlanning.Weight(0.5f), Is.EqualTo(0.5f).Within(1e-5));
        Assert.That(LaneChangePlanning.Weight(1), Is.EqualTo(1).Within(1e-5));
        Assert.That(LaneChangePlanning.Weight(-1), Is.EqualTo(0));
        Assert.That(LaneChangePlanning.Weight(2), Is.EqualTo(1));

        Assert.That(LaneChangePlanning.Weight(0.001f), Is.LessThan(0.0001f));
        Assert.That(1f - LaneChangePlanning.Weight(0.999f), Is.LessThan(0.0001f));
    }

    [Test]
    public void HeadingFollowsTheLaneAtBothEndsAndYawsMidway()
    {
        Assert.That(LaneChangePlanning.WeightDerivative(0f), Is.EqualTo(0f));
        Assert.That(LaneChangePlanning.WeightDerivative(1f), Is.EqualTo(0f));
        Assert.That(LaneChangePlanning.WeightDerivative(0.5f), Is.EqualTo(MathF.PI / 2f).Within(1e-5));

        const float step = 0.001f;
        const float progress = 0.35f;
        float numerical = (LaneChangePlanning.Weight(progress + step) - LaneChangePlanning.Weight(progress - step)) / (2f * step);
        Assert.That(LaneChangePlanning.WeightDerivative(progress), Is.EqualTo(numerical).Within(1e-4));

        var source = Vector3.Zero;
        var target = new Vector3(0f, 0f, 4f);
        var along = Vector3.UnitX;
        const float length = 70f;

        var start = LaneChangePlanning.PathTangent(source, target, along, along, 0f, length, 10f, 10f);
        var middle = LaneChangePlanning.PathTangent(source, target, along, along, 0.5f, length, 10f, 10f);
        var end = LaneChangePlanning.PathTangent(source, target, along, along, 1f, length, 10f, 10f);

        Assert.That(start.Z, Is.EqualTo(0f).Within(1e-4));
        Assert.That(end.Z, Is.EqualTo(0f).Within(1e-4));
        Assert.That(Vector3.Dot(start, along), Is.GreaterThan(0.99f));
        Assert.That(Vector3.Dot(end, along), Is.GreaterThan(0.99f));

        float expectedYaw = MathF.Atan((4f * MathF.PI * 0.5f) / length);
        float yaw = MathF.Atan2(middle.Z, middle.X);
        Assert.That(yaw, Is.EqualTo(expectedYaw).Within(1e-4));
    }

    [Test]
    public void BlendMatchesSineFromHalfPiToThreeHalfPi()
    {
        for (int i = 0; i <= 10; i++)
        {
            float progress = i / 10f;
            float sine = MathF.Sin(MathF.PI / 2f + MathF.PI * progress);
            float mapped = (1f - sine) / 2f;
            Assert.That(LaneChangePlanning.Weight(progress), Is.EqualTo(mapped).Within(1e-5));
        }
    }

    [Test]
    public void ParallelLanesBuildAWindowAroundTheManeuver()
    {
        var points = TwoLaneRoad(count: 12, spacing: 10, laneOffset: 3.5f);
        var window = new List<int>();

        bool built = LaneChangePlanning.TryBuildWindow(points, startPointId: 4, side: 1, maneuverMeters: 30, gapAheadMeters: 10, gapBehindMeters: 10, window);

        Assert.That(built, Is.True);
        Assert.That(window, Does.Contain(14));
        Assert.That(window, Does.Contain(16));
        Assert.That(window, Does.Contain(19));
        Assert.That(window, Does.Contain(20));
        Assert.That(window, Does.Not.Contain(13));
        Assert.That(window, Does.Not.Contain(22));

        window.Clear();
        bool fromRightLane = LaneChangePlanning.TryBuildWindow(points, startPointId: 16, side: -1, maneuverMeters: 30, gapAheadMeters: 10, gapBehindMeters: 10, window);
        Assert.That(fromRightLane, Is.True);
        Assert.That(window, Does.Contain(4));
    }

    [Test]
    public void MissingLinkRejectsTheManeuver()
    {
        var points = TwoLaneRoad(count: 12, spacing: 10, laneOffset: 3.5f);
        points[6].RightId = -1;

        bool built = LaneChangePlanning.TryBuildWindow(points, 4, 1, 30, 10, 10, new List<int>());

        Assert.That(built, Is.False);
    }

    [Test]
    public void OncomingNeighborIsRejected()
    {
        var points = TwoLaneRoad(count: 12, spacing: 10, laneOffset: 3.5f);
        for (int i = 0; i < 12; i++)
        {
            points[12 + i].NextId = i > 0 ? 12 + i - 1 : -1;
            points[12 + i].PreviousId = i < 11 ? 12 + i + 1 : -1;
        }

        bool built = LaneChangePlanning.TryBuildWindow(points, 4, 1, 30, 10, 10, new List<int>());

        Assert.That(built, Is.False);
        Assert.That(LaneChangePlanning.SameDirectionNeighbor(points, 4, 1), Is.EqualTo(-1));
    }

    [Test]
    public void DivergingNeighborIsRejected()
    {
        var points = TwoLaneRoad(count: 12, spacing: 10, laneOffset: 3.5f);
        for (int i = 0; i < 12; i++)
            points[12 + i].Position = new Vector3(0, 0, i * 10);

        bool built = LaneChangePlanning.TryBuildWindow(points, 4, 1, 30, 10, 10, new List<int>());

        Assert.That(built, Is.False);
    }

    [Test]
    public void JunctionOnTheManeuverIsRejected()
    {
        var points = TwoLaneRoad(count: 12, spacing: 10, laneOffset: 3.5f);
        points[5].JunctionStartId = 0;

        bool built = LaneChangePlanning.TryBuildWindow(points, 4, 1, 30, 10, 10, new List<int>());

        Assert.That(built, Is.False);
    }

    [Test]
    public void SplineShorterThanTheManeuverIsRejected()
    {
        var points = TwoLaneRoad(count: 4, spacing: 10, laneOffset: 3.5f);

        bool built = LaneChangePlanning.TryBuildWindow(points, 0, 1, 100, 10, 10, new List<int>());

        Assert.That(built, Is.False);
    }

    private static SplinePoint[] TwoLaneRoad(int count, float spacing, float laneOffset)
    {
        var points = new SplinePoint[count * 2];
        for (int i = 0; i < count; i++)
        {
            points[i] = Point(i, new Vector3(i * spacing, 0, 0), i > 0 ? i - 1 : -1, i < count - 1 ? i + 1 : -1, -1, count + i, spacing);
            points[count + i] = Point(count + i, new Vector3(i * spacing, 0, laneOffset), i > 0 ? count + i - 1 : -1, i < count - 1 ? count + i + 1 : -1, i, -1, spacing);
        }

        return points;
    }

    private static SplinePoint Point(int id, Vector3 position, int previous, int next, int left, int right, float length)
    {
        return new SplinePoint
        {
            Id = id,
            Position = position,
            Length = length,
            PreviousId = previous,
            NextId = next,
            LeftId = left,
            RightId = right,
            JunctionStartId = -1,
            JunctionEndId = -1,
            LanesId = -1
        };
    }
}
