using System;
using System.Collections.Generic;
using System.Drawing;
using System.Numerics;
using AssettoServer.Server.Ai.Splines;
using AssettoServer.Server.Configuration;
using AssettoServer.Server.Weather;
using AssettoServer.Shared.Model;
using AssettoServer.Shared.Network.Packets.Outgoing;
using AssettoServer.Utils;
using JPBotelho;
using Serilog;

namespace AssettoServer.Server.Ai;

public class AiState
{
    public CarStatus Status { get; } = new();
    public bool Initialized { get; private set; }

    public int CurrentSplinePointId
    {
        get => _currentSplinePointId;
        private set
        {
            _spline.SlowestAiStates.Enter(value, this);
            _spline.SlowestAiStates.Leave(_currentSplinePointId, this);
            _currentSplinePointId = value;
        }
    }

    private int _currentSplinePointId;
    
    public long SpawnProtectionEnds { get; set; }
    public float SafetyDistanceSquared { get; set; } = 20 * 20;
    public float Acceleration { get; set; }
    public float CurrentSpeed { get; private set; }
    public float TargetSpeed { get; private set; }
    public float InitialMaxSpeed { get; private set; }
    public float SpeedVariation { get; private set; }
    public float MaxSpeed { get; private set; }
    public bool IsFastLane { get; private set; }
    public Color Color { get; private set; }
    public byte SpawnCounter { get; private set; }
    public float ClosestAiObstacleDistance { get; private set; }
    public EntryCar EntryCar { get; }

    private const float WalkingSpeed = 10 / 3.6f;
    private const float CornerBrakeJerk = 1.5f;
    private const float MaxCornerBrakeG = 0.4f;
    private const float ClosingDistanceScale = 2f;
    private const float ClosingDistancePaddingMeters = 20f;

    private Vector3 _startTangent;
    private Vector3 _endTangent;

    private float _currentVecLength;
    private float _currentVecProgress;
    private long _lastTick;
    private float _cornerLongitudinalAcceleration;
    private long _cornerBrakeSlewAt;
    private bool _stoppedForObstacle;
    private long _stoppedForObstacleSince;
    private long _ignoreObstaclesUntil;
    private long _stoppedForCollisionUntil;
    private long _obstacleHonkStart;
    private long _obstacleHonkEnd;
    private CarStatusFlags _indicator = 0;
    private int _nextJunctionId;
    private bool _junctionPassed;
    private float _endIndicatorDistance;
    private float _minObstacleDistance;
    private bool _laneChangeActive;
    private int _laneChangeSide;
    private int _laneChangeTargetPointId = -1;
    private int _laneChangeClaimPointId = -1;
    private float _laneChangeDistance;
    private float _laneChangeLength;
    private long _laneChangeCooldownUntil;
    private long _laneChangeConsideredAt;
    private bool _retainsPassingSpeed;
    private readonly List<LaneChangePlanning.LaneWindowPoint> _laneChangeWindow = [];

    private readonly ACServerConfiguration _configuration;
    private readonly SessionManager _sessionManager;
    private readonly EntryCarManager _entryCarManager;
    private readonly WeatherManager _weatherManager;
    private readonly AiSpline _spline;
    private readonly JunctionEvaluator _junctionEvaluator;

    private static readonly List<Color> CarColors =
    [
        Color.FromArgb(13, 17, 22),
        Color.FromArgb(19, 24, 31),
        Color.FromArgb(28, 29, 33),
        Color.FromArgb(12, 13, 24),
        Color.FromArgb(11, 20, 33),
        Color.FromArgb(151, 154, 151),
        Color.FromArgb(153, 157, 160),
        Color.FromArgb(194, 196, 198),
        Color.FromArgb(234, 234, 234),
        Color.FromArgb(255, 255, 255),
        Color.FromArgb(182, 17, 27),
        Color.FromArgb(218, 25, 24),
        Color.FromArgb(73, 17, 29),
        Color.FromArgb(35, 49, 85),
        Color.FromArgb(28, 53, 81),
        Color.FromArgb(37, 58, 167),
        Color.FromArgb(21, 92, 45),
        Color.FromArgb(18, 46, 43)
    ];

    public AiState(EntryCar entryCar, SessionManager sessionManager, WeatherManager weatherManager, ACServerConfiguration configuration, EntryCarManager entryCarManager, AiSpline spline)
    {
        EntryCar = entryCar;
        _sessionManager = sessionManager;
        _weatherManager = weatherManager;
        _configuration = configuration;
        _entryCarManager = entryCarManager;
        _spline = spline;
        _junctionEvaluator = new JunctionEvaluator(spline);

        _lastTick = _sessionManager.ServerTimeMilliseconds;
    }

    public void Despawn()
    {
        _retainsPassingSpeed = false;
        ClearLaneChange();
        Initialized = false;
        _spline.SlowestAiStates.Leave(CurrentSplinePointId, this);
    }

    private void SetSpeed(bool update = false)
    {
        float fastLaneOffset;
        float variation = _configuration.Extra.AiParams.MaxSpeedMs * _configuration.Extra.AiParams.MaxSpeedVariationPercent;

        if (!update)
        {
            IsFastLane = _spline.Points[CurrentSplinePointId].LeftId >= 0;
            SpeedVariation = -(variation / 2) + (float)Random.Shared.NextDouble() * variation;
        }

        fastLaneOffset = IsFastLane ? _configuration.Extra.AiParams.RightLaneOffsetMs : 0;

        InitialMaxSpeed = _configuration.Extra.AiParams.MaxSpeedMs + fastLaneOffset + SpeedVariation;
        MaxSpeed = InitialMaxSpeed;

        if (!update)
        {
            CurrentSpeed = InitialMaxSpeed;
            TargetSpeed = InitialMaxSpeed;
        }
    }

    public void UpdateSpeed()
    {
        bool currentlyFastLane = _spline.Points[CurrentSplinePointId].LeftId >= 0;

        if (IsFastLane == currentlyFastLane)
            return;

        IsFastLane = currentlyFastLane;
        if (_retainsPassingSpeed)
            return;

        SetSpeed(update: true);
    }

    private void SetRandomColor()
    {
        Color = CarColors[Random.Shared.Next(CarColors.Count)];
    }

    public void Teleport(int pointId)
    {
        _retainsPassingSpeed = false;
        ClearLaneChange();
        _laneChangeCooldownUntil = 0;
        _junctionEvaluator.Clear();
        CurrentSplinePointId = pointId;
        if (!_junctionEvaluator.TryNext(CurrentSplinePointId, out var nextPointId))
            throw new InvalidOperationException($"Cannot get next spline point for {CurrentSplinePointId}");
        _currentVecLength = (_spline.Points[nextPointId].Position - _spline.Points[CurrentSplinePointId].Position).Length();
        _currentVecProgress = 0;
            
        CalculateTangents();
        
        SetSpeed();
        SetRandomColor();

        var minDist = _configuration.Extra.AiParams.MinAiSafetyDistanceSquared;
        var maxDist = _configuration.Extra.AiParams.MaxAiSafetyDistanceSquared;
        if (_configuration.Extra.AiParams.LaneCountSpecificOverrides.TryGetValue(_spline.GetLanes(CurrentSplinePointId).Length, out var overrides))
        {
            minDist = overrides.MinAiSafetyDistanceSquared;
            maxDist = overrides.MaxAiSafetyDistanceSquared;
        }
        
        if (EntryCar.MinAiSafetyDistanceMetersSquared.HasValue)
            minDist = EntryCar.MinAiSafetyDistanceMetersSquared.Value;
        if (EntryCar.MaxAiSafetyDistanceMetersSquared.HasValue)
            maxDist = EntryCar.MaxAiSafetyDistanceMetersSquared.Value;

        SpawnProtectionEnds = _sessionManager.ServerTimeMilliseconds + Random.Shared.Next(EntryCar.AiMinSpawnProtectionTimeMilliseconds, EntryCar.AiMaxSpawnProtectionTimeMilliseconds);
        SafetyDistanceSquared = Random.Shared.Next((int)Math.Round(minDist * (1.0f / _configuration.Extra.AiParams.TrafficDensity)),
            (int)Math.Round(maxDist * (1.0f / _configuration.Extra.AiParams.TrafficDensity)));
        _stoppedForCollisionUntil = 0;
        _ignoreObstaclesUntil = 0;
        _obstacleHonkEnd = 0;
        _obstacleHonkStart = 0;
        _indicator = 0;
        _nextJunctionId = -1;
        _junctionPassed = false;
        _endIndicatorDistance = 0;
        _lastTick = _sessionManager.ServerTimeMilliseconds;
        _minObstacleDistance = Random.Shared.Next(8, 13);
        SpawnCounter++;
        Initialized = true;
        Update();
    }

    private void CalculateTangents()
    {
        if (!TryGetTangents(CurrentSplinePointId, out _startTangent, out _endTangent))
            throw new InvalidOperationException("Cannot get next spline point");
    }

    private bool TryGetTangents(int pointId, out Vector3 startTangent, out Vector3 endTangent)
    {
        startTangent = default;
        endTangent = default;

        if (!_junctionEvaluator.TryNext(pointId, out var nextPointId))
            return false;

        var points = _spline.Points;

        if (_junctionEvaluator.TryPrevious(pointId, out var previousPointId))
            startTangent = (points[nextPointId].Position - points[previousPointId].Position) * 0.5f;
        else
            startTangent = (points[nextPointId].Position - points[pointId].Position) * 0.5f;

        if (_junctionEvaluator.TryNext(pointId, out var nextNextPointId, 2))
            endTangent = (points[nextNextPointId].Position - points[pointId].Position) * 0.5f;
        else
            endTangent = (points[nextPointId].Position - points[pointId].Position) * 0.5f;

        return true;
    }

    private bool Move(float progress)
    {
        var points = _spline.Points;
        var junctions = _spline.Junctions;
        
        bool recalculateTangents = false;
        while (progress > _currentVecLength)
        {
            progress -= _currentVecLength;
                
            if (!_junctionEvaluator.TryNext(CurrentSplinePointId, out var nextPointId)
                || !_junctionEvaluator.TryNext(nextPointId, out var nextNextPointId))
            {
                return false;
            }

            CurrentSplinePointId = nextPointId;
            _currentVecLength = (points[nextNextPointId].Position - points[CurrentSplinePointId].Position).Length();
            recalculateTangents = true;

            if (_junctionPassed)
            {
                _endIndicatorDistance -= _currentVecLength;

                if (_endIndicatorDistance < 0)
                {
                    _indicator = 0;
                    _junctionPassed = false;
                    _endIndicatorDistance = 0;
                }
            }
                
            if (_nextJunctionId >= 0 && points[CurrentSplinePointId].JunctionEndId == _nextJunctionId)
            {
                _junctionPassed = true;
                _endIndicatorDistance = junctions[_nextJunctionId].IndicateDistancePost;
                _nextJunctionId = -1;
            }
        }

        if (recalculateTangents)
        {
            CalculateTangents();
        }

        _currentVecProgress = progress;

        return true;
    }

    public bool CanSpawn(int spawnPointId, AiState? previousAi, AiState? nextAi)
    {
        var ops = _spline.Operations;
        ref readonly var spawnPoint = ref ops.Points[spawnPointId];

        if (!IsAllowedLaneCount(spawnPointId))
            return false;
        if (!IsAllowedLane(in spawnPoint))
            return false;
        if (!IsKeepingSafetyDistances(in spawnPoint, previousAi, nextAi))
            return false;

        return EntryCar.CanSpawnAiState(spawnPoint.Position, this);
    }

    private bool IsKeepingSafetyDistances(in SplinePoint spawnPoint, AiState? previousAi, AiState? nextAi)
    {
        if (previousAi != null)
        {
            var distance = MathF.Max(0, Vector3.Distance(spawnPoint.Position, previousAi.Status.Position)
                           - previousAi.EntryCar.VehicleLengthPreMeters
                           - EntryCar.VehicleLengthPostMeters);

            var distanceSquared = distance * distance;
            if (distanceSquared < previousAi.SafetyDistanceSquared || distanceSquared < SafetyDistanceSquared)
                return false;
        }
        
        if (nextAi != null)
        {
            var distance = MathF.Max(0, Vector3.Distance(spawnPoint.Position, nextAi.Status.Position)
                                        - nextAi.EntryCar.VehicleLengthPostMeters
                                        - EntryCar.VehicleLengthPreMeters);

            var distanceSquared = distance * distance;
            if (distanceSquared < nextAi.SafetyDistanceSquared || distanceSquared < SafetyDistanceSquared)
                return false;
        }

        return true;
    }

    private bool IsAllowedLaneCount(int spawnPointId)
    {
        var laneCount = _spline.GetLanes(spawnPointId).Length;
        if (EntryCar.MinLaneCount.HasValue && laneCount < EntryCar.MinLaneCount.Value)
            return false;
        if (EntryCar.MaxLaneCount.HasValue && laneCount > EntryCar.MaxLaneCount.Value)
            return false;
        
        return true;
    }

    private bool IsAllowedLane(in SplinePoint spawnPoint)
    {
        var isAllowedLane = true;
        if (EntryCar.AiAllowedLanes != null)
        {
            isAllowedLane = (EntryCar.AiAllowedLanes.Contains(LaneSpawnBehavior.Middle) && spawnPoint.LeftId >= 0 && spawnPoint.RightId >= 0)
                            || (EntryCar.AiAllowedLanes.Contains(LaneSpawnBehavior.Left) && spawnPoint.LeftId < 0)
                            || (EntryCar.AiAllowedLanes.Contains(LaneSpawnBehavior.Right) && spawnPoint.RightId < 0);
        }

        return isAllowedLane;
    }

    private (AiState? ClosestAiState, float ClosestAiStateDistance, float MaxSpeed, float CornerDeceleration) SplineLookahead(int startPointId = -1, bool updateIndicators = true)
    {
        var points = _spline.Points;
        var junctions = _spline.Junctions;
        
        float obstacleHorizon = ClosingDistance(CurrentSpeed);
        float lateralG = IsFastLane
            ? _configuration.Extra.AiParams.FastLaneCorneringGForce
            : _configuration.Extra.AiParams.CorneringGForce;
        float lateralAccel = lateralG * PhysicsUtils.Gravity;
        float brakeAccel = _configuration.Extra.AiParams.CorneringBrakeGForce * PhysicsUtils.Gravity;
        float maxBrakeAccel = MaxCornerBrakeG * PhysicsUtils.Gravity;
        float referenceSpeed = MathF.Max(CurrentSpeed, InitialMaxSpeed);
        // A faster car reaches the next bend sooner, so it has to look further. A slower car
        // only looks as far as its own braking distance, which keeps a chain of bends from
        // all being planned at the cruise-speed distance.
        float cornerHorizon = PhysicsUtils.CalculateBrakingDistance(CurrentSpeed, brakeAccel);
        float horizon = MathF.Max(obstacleHorizon, cornerHorizon);

        AiState? closestAiState = null;
        float closestAiStateDistance = float.MaxValue;
        bool junctionFound = false;
        float distanceTravelled = 0;
        if (startPointId < 0 || startPointId >= points.Length)
            startPointId = CurrentSplinePointId;
        var pointId = startPointId;
        ref readonly var point = ref points[pointId];
        float maxSpeed = float.MaxValue;
        float demandedDecel = 0;
        float currentSpeedSquared = CurrentSpeed * CurrentSpeed;

        void ConsiderCorner(float radius, float distance)
        {
            if (distance > cornerHorizon)
                return;

            float cornerSpeedSquared = PhysicsUtils.CalculateMaxCorneringSpeedSquared(radius, lateralAccel);
            if (cornerSpeedSquared <= 0 || cornerSpeedSquared >= referenceSpeed * referenceSpeed)
                return;

            // Speed from which the remaining distance is exactly one stop down to this corner
            // at the configured braking rate. A car below this has not reached its own braking
            // distance yet, so the corner does not slow it.
            float allowedSquared = cornerSpeedSquared + 2f * brakeAccel * distance;
            if (allowedSquared >= referenceSpeed * referenceSpeed)
                return;

            float allowed = MathF.Sqrt(allowedSquared);
            if (allowed < maxSpeed)
                maxSpeed = allowed;

            if (currentSpeedSquared > allowedSquared)
            {
                float approach = MathF.Max(distance, 1f);
                float needed = (currentSpeedSquared - cornerSpeedSquared) / (2f * approach);
                if (needed > demandedDecel)
                    demandedDecel = needed;
            }
        }

        ConsiderCorner(point.Radius, 0);

        if (startPointId != CurrentSplinePointId)
            ConsiderAiObstacle(pointId, ref closestAiState, ref closestAiStateDistance, requireAhead: true);

        while (distanceTravelled < horizon)
        {
            distanceTravelled += point.Length;
            pointId = _junctionEvaluator.Next(pointId);
            if (pointId < 0)
                break;

            point = ref points[pointId];

            if (updateIndicators && !junctionFound && point.JunctionStartId >= 0 && distanceTravelled < junctions[point.JunctionStartId].IndicateDistancePre)
            {
                ref readonly var jct = ref junctions[point.JunctionStartId];
                
                var indicator = _junctionEvaluator.WillTakeJunction(point.JunctionStartId) ? jct.IndicateWhenTaken : jct.IndicateWhenNotTaken;
                if (indicator != 0)
                {
                    _indicator = indicator;
                    _nextJunctionId = point.JunctionStartId;
                    junctionFound = true;
                }
            }

            if (distanceTravelled < obstacleHorizon)
                ConsiderAiObstacle(pointId, ref closestAiState, ref closestAiStateDistance, requireAhead: false);

            ConsiderCorner(point.Radius, distanceTravelled);
        }

        if (maxSpeed < float.MaxValue && CurrentSpeed > maxSpeed)
            demandedDecel = Math.Clamp(MathF.Max(demandedDecel, brakeAccel), 0f, maxBrakeAccel);
        else
            demandedDecel = 0;

        return (closestAiState, closestAiStateDistance, maxSpeed, demandedDecel);
    }

    private void ConsiderAiObstacle(int pointId, ref AiState? closest, ref float closestDistance, bool requireAhead)
    {
        if (closest != null)
            return;

        var candidate = ObstacleOnPoint(pointId);
        if (candidate == null)
            return;
        if (requireAhead && !IsAhead(candidate))
            return;

        closest = candidate;
        closestDistance = MathF.Max(0, Vector3.Distance(Status.Position, candidate.Status.Position)
                                      - EntryCar.VehicleLengthPreMeters
                                      - candidate.EntryCar.VehicleLengthPostMeters);
    }

    private AiState? ObstacleOnPoint(int pointId)
    {
        AiState? occupant = _spline.SlowestAiStates[pointId];
        if (occupant == this || occupant is not { Initialized: true })
            occupant = null;

        var claim = _spline.LaneChangeClaims[pointId];
        if (claim == this || claim is not { Initialized: true })
            claim = null;

        if (occupant == null)
            return claim;
        if (claim == null)
            return occupant;

        return claim.CurrentSpeed < occupant.CurrentSpeed ? claim : occupant;
    }

    private bool IsAhead(AiState other)
    {
        var forward = _spline.Operations.GetForwardVector(CurrentSplinePointId);
        if (forward.LengthSquared() < 1e-4f)
            return true;

        float ahead = Vector3.Dot(Vector3.Normalize(forward), other.Status.Position - Status.Position);
        return ahead >= 1f;
    }

    private bool ShouldIgnorePlayerObstacles()
    {
        if (_configuration.Extra.AiParams.IgnorePlayerObstacleSpheres != null)
        {
            foreach (var sphere in _configuration.Extra.AiParams.IgnorePlayerObstacleSpheres)
            {
                if (Vector3.DistanceSquared(Status.Position, sphere.Center) < sphere.RadiusMeters * sphere.RadiusMeters)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private (EntryCar? entryCar, float distance) FindClosestPlayerObstacle()
    {
        if (!ShouldIgnorePlayerObstacles())
        {
            EntryCar? closestCar = null;
            float minDistance = float.MaxValue;

            // Calculate cone boundaries based on configuration
            float coneDegrees = _configuration.Extra.AiParams.PlayerObstacleDetectionConeDegrees;
            float coneStart = 180.0f - coneDegrees;
            float coneEnd = 180.0f + coneDegrees;
            float maxSplineDistance = _configuration.Extra.AiParams.PlayerObstacleMaxSplineDistanceMeters;

            for (var i = 0; i < _entryCarManager.EntryCars.Length; i++)
            {
                var playerCar = _entryCarManager.EntryCars[i];
                if (playerCar.Client?.HasSentFirstUpdate == true)
                {
                    float distance = Vector3.DistanceSquared(playerCar.Status.Position, Status.Position);
                    float angleToCar = GetAngleToCar(playerCar.Status);

                    // First check if player is within the detection cone
                    if (distance < minDistance && angleToCar > coneStart && angleToCar < coneEnd)
                    {
                        // Check if player is within the maximum spline distance
                        var (_, splineDistanceSquared) = _spline.WorldToSpline(playerCar.Status.Position);
                        float splineDistance = MathF.Sqrt(splineDistanceSquared);

                        if (splineDistance <= maxSplineDistance)
                        {
                            minDistance = distance;
                            closestCar = playerCar;
                        }
                    }
                }
            }

            if (closestCar != null)
            {
                return (closestCar, MathF.Sqrt(minDistance));
            }
        }

        return (null, float.MaxValue);
    }

    private bool IsObstacle(EntryCar playerCar)
    {
        float aiRectWidth = 4; // Lane width
        float halfAiRectWidth = aiRectWidth / 2;
        float aiRectLength = 10; // length of rectangle infront of ai traffic
        float aiRectOffset = 1; // offset of the rectangle from ai position

        float obstacleRectWidth = 1; // width of obstacle car 
        float obstacleRectLength = 1; // length of obstacle car
        float halfObstacleRectWidth = obstacleRectWidth / 2;
        float halfObstanceRectLength = obstacleRectLength / 2;

        Vector3 forward = Vector3.Transform(-Vector3.UnitX, Matrix4x4.CreateRotationY(Status.Rotation.X));
        Matrix4x4 aiViewMatrix = Matrix4x4.CreateLookAt(Status.Position, Status.Position + forward, Vector3.UnitY);

        Matrix4x4 targetWorldViewMatrix = Matrix4x4.CreateRotationY(playerCar.Status.Rotation.X) * Matrix4x4.CreateTranslation(playerCar.Status.Position) * aiViewMatrix;

        Vector3 targetFrontLeft = Vector3.Transform(new Vector3(-halfObstanceRectLength, 0, halfObstacleRectWidth), targetWorldViewMatrix);
        Vector3 targetFrontRight = Vector3.Transform(new Vector3(-halfObstanceRectLength, 0, -halfObstacleRectWidth), targetWorldViewMatrix);
        Vector3 targetRearLeft = Vector3.Transform(new Vector3(halfObstanceRectLength, 0, halfObstacleRectWidth), targetWorldViewMatrix);
        Vector3 targetRearRight = Vector3.Transform(new Vector3(halfObstanceRectLength, 0, -halfObstacleRectWidth), targetWorldViewMatrix);

        static bool IsPointInside(Vector3 point, float width, float length, float offset)
            => MathF.Abs(point.X) >= width || (-point.Z >= offset && -point.Z <= offset + length);

        bool isObstacle = IsPointInside(targetFrontLeft, halfAiRectWidth, aiRectLength, aiRectOffset)
                          || IsPointInside(targetFrontRight, halfAiRectWidth, aiRectLength, aiRectOffset)
                          || IsPointInside(targetRearLeft, halfAiRectWidth, aiRectLength, aiRectOffset)
                          || IsPointInside(targetRearRight, halfAiRectWidth, aiRectLength, aiRectOffset);

        return isObstacle;
    }

    public void DetectObstacles()
    {
        if (!Initialized) return;
            
        if (_sessionManager.ServerTimeMilliseconds < _ignoreObstaclesUntil)
        {
            _cornerLongitudinalAcceleration = 0;
            SetTargetSpeed(MaxSpeed);
            return;
        }

        if (_sessionManager.ServerTimeMilliseconds < _stoppedForCollisionUntil)
        {
            _cornerLongitudinalAcceleration = 0;
            SetTargetSpeed(0);
            return;
        }
            
        float targetSpeed = InitialMaxSpeed;
        float maxSpeed = InitialMaxSpeed;
        bool hasObstacle = false;

        var splineLookahead = SplineLookahead();
        ConsiderLaneChange(splineLookahead.ClosestAiState, splineLookahead.ClosestAiStateDistance);

        var aiLookahead = splineLookahead;
        float corneringMaxSpeed = splineLookahead.MaxSpeed;
        float cornerDeceleration = splineLookahead.CornerDeceleration;
        if (_laneChangeActive && _laneChangeTargetPointId >= 0)
        {
            var targetLookahead = SplineLookahead(_laneChangeTargetPointId, updateIndicators: false);
            aiLookahead = targetLookahead;
            corneringMaxSpeed = MathF.Min(corneringMaxSpeed, targetLookahead.MaxSpeed);
            cornerDeceleration = MathF.Max(cornerDeceleration, targetLookahead.CornerDeceleration);
        }

        var playerObstacle = FindClosestPlayerObstacle();

        ClosestAiObstacleDistance = aiLookahead.ClosestAiState != null ? aiLookahead.ClosestAiStateDistance : -1;

        if (playerObstacle.distance < _minObstacleDistance || aiLookahead.ClosestAiStateDistance < _minObstacleDistance)
        {
            targetSpeed = 0;
            hasObstacle = true;
        }
        else if (playerObstacle.distance < aiLookahead.ClosestAiStateDistance && playerObstacle.entryCar != null)
        {
            float playerSpeed = playerObstacle.entryCar.Status.Velocity.Length();

            if (playerSpeed < 0.1f)
                playerSpeed = 0;

            if (IsClosingOn(playerSpeed, playerObstacle.distance))
            {
                targetSpeed = Math.Max(WalkingSpeed, playerSpeed);
                hasObstacle = true;
            }
        }
        else if (aiLookahead.ClosestAiState != null)
        {
            float leaderSpeed = FollowSpeed(aiLookahead.ClosestAiState);
            if (IsClosingOn(leaderSpeed, aiLookahead.ClosestAiStateDistance))
            {
                targetSpeed = Math.Max(WalkingSpeed, leaderSpeed);
                hasObstacle = true;
            }
        }

        targetSpeed = Math.Min(corneringMaxSpeed, targetSpeed);

        if (CurrentSpeed == 0 && !_stoppedForObstacle)
        {
            _stoppedForObstacle = true;
            _stoppedForObstacleSince = _sessionManager.ServerTimeMilliseconds;
            _obstacleHonkStart = _stoppedForObstacleSince + Random.Shared.Next(3000, 7000);
            _obstacleHonkEnd = _obstacleHonkStart + Random.Shared.Next(500, 1500);
            Log.Verbose("AI {SessionId} stopped for obstacle", EntryCar.SessionId);
        }
        else if (CurrentSpeed > 0 && _stoppedForObstacle)
        {
            _stoppedForObstacle = false;
            Log.Verbose("AI {SessionId} no longer stopped for obstacle", EntryCar.SessionId);
        }
        else if (_stoppedForObstacle && _sessionManager.ServerTimeMilliseconds - _stoppedForObstacleSince > _configuration.Extra.AiParams.IgnoreObstaclesAfterMilliseconds)
        {
            _ignoreObstaclesUntil = _sessionManager.ServerTimeMilliseconds + 10_000;
            Log.Verbose("AI {SessionId} ignoring obstacles until {IgnoreObstaclesUntil}", EntryCar.SessionId, _ignoreObstaclesUntil);
        }

        MaxSpeed = maxSpeed;
        if (hasObstacle)
        {
            _cornerLongitudinalAcceleration = 0;
            SetTargetSpeed(targetSpeed, EntryCar.AiDeceleration, EntryCar.AiAcceleration);
            return;
        }

        ApplyCornerAcceleration(targetSpeed, cornerDeceleration);
    }

    public void StopForCollision()
    {
        if (!ShouldIgnorePlayerObstacles())
        {
            _stoppedForCollisionUntil = _sessionManager.ServerTimeMilliseconds + Random.Shared.Next(EntryCar.AiMinCollisionStopTimeMilliseconds, EntryCar.AiMaxCollisionStopTimeMilliseconds);
        }
    }

    public float GetAngleToCar(CarStatus car)
    {
        float challengedAngle = (float) (Math.Atan2(Status.Position.X - car.Position.X, Status.Position.Z - car.Position.Z) * 180 / Math.PI);
        if (challengedAngle < 0)
            challengedAngle += 360;
        float challengedRot = Status.GetRotationAngle();

        challengedAngle += challengedRot;
        challengedAngle %= 360;

        return challengedAngle;
    }

    private void SetTargetSpeed(float speed, float deceleration, float acceleration)
    {
        TargetSpeed = speed;
        if (speed < CurrentSpeed)
        {
            Acceleration = -deceleration;
        }
        else if (speed > CurrentSpeed)
        {
            Acceleration = acceleration;
        }
        else
        {
            Acceleration = 0;
        }
    }

    private void SetTargetSpeed(float speed)
    {
        SetTargetSpeed(speed, EntryCar.AiDeceleration, EntryCar.AiAcceleration);
    }

    private void ApplyCornerAcceleration(float targetSpeed, float cornerDeceleration)
    {
        long now = _sessionManager.ServerTimeMilliseconds;
        float dt = _cornerBrakeSlewAt == 0
            ? 0.1f
            : Math.Clamp((now - _cornerBrakeSlewAt) / 1000f, 0.05f, 0.25f);
        _cornerBrakeSlewAt = now;

        if (Acceleration == 0 && _cornerLongitudinalAcceleration < 0 && CurrentSpeed <= TargetSpeed)
            _cornerLongitudinalAcceleration = 0;

        float desired;
        if (targetSpeed < CurrentSpeed)
        {
            float braking = cornerDeceleration > 0
                ? cornerDeceleration
                : _configuration.Extra.AiParams.CorneringBrakeGForce * PhysicsUtils.Gravity;
            desired = -braking;
        }
        else if (targetSpeed > CurrentSpeed)
        {
            desired = EntryCar.AiAcceleration;
        }
        else
        {
            desired = 0;
        }

        _cornerLongitudinalAcceleration = SlewCornerAcceleration(_cornerLongitudinalAcceleration, desired, dt);
        TargetSpeed = targetSpeed;
        Acceleration = _cornerLongitudinalAcceleration;
    }

    private static float SlewCornerAcceleration(float current, float desired, float dt)
    {
        // Braking eases in. Once the car should accelerate or hold, the previous bend's
        // braking is dropped immediately so a gap between corners is not spent still slowing.
        if (desired >= 0f)
            return desired;

        return current + Math.Clamp(desired - current, -CornerBrakeJerk * dt, CornerBrakeJerk * dt);
    }

    /// <summary>
    /// Distance at which a vehicle ahead, approached at <paramref name="relativeSpeed"/>, is close enough to react to.
    /// </summary>
    private float ClosingDistance(float relativeSpeed)
        => PhysicsUtils.CalculateBrakingDistance(relativeSpeed, EntryCar.AiDeceleration) * ClosingDistanceScale + ClosingDistancePaddingMeters;

    /// <summary>
    /// True when a slower vehicle, or a stopped one, is inside <see cref="ClosingDistance"/>.
    /// A speed of zero counts as stopped, including when this car is also stopped.
    /// </summary>
    private bool IsClosingOn(float otherSpeed, float distance)
    {
        if (otherSpeed > 0f && otherSpeed >= CurrentSpeed)
            return false;

        return distance < ClosingDistance(CurrentSpeed - otherSpeed);
    }

    /// <summary>
    /// Speed another AI car is holding for the purpose of following or passing.
    /// A stopped car is zero even when its target speed is still set.
    /// </summary>
    private static float FollowSpeed(AiState car)
    {
        if (car.CurrentSpeed == 0)
            return 0;

        return Math.Min(car.CurrentSpeed, car.TargetSpeed);
    }

    private void ConsiderLaneChange(AiState? closestAiState, float closestAiStateDistance)
    {
        if (!CanAttemptLaneChange(closestAiState, closestAiStateDistance))
            return;

        bool motivated = IsMotivatedToChangeLanes(closestAiState, closestAiStateDistance);
        if (!motivated)
        {
            long now = _sessionManager.ServerTimeMilliseconds;
            float seconds = _laneChangeConsideredAt == 0
                ? 0.1f
                : Math.Clamp((now - _laneChangeConsideredAt) / 1000f, 0.05f, 1f);
            _laneChangeConsideredAt = now;

            float chance = _configuration.Extra.AiParams.LaneChangeRandomChancePerSecond * seconds;
            if (chance <= 0 || Random.Shared.NextDouble() >= chance)
                return;
        }

        var ai = _configuration.Extra.AiParams;
        var maneuver = LaneChangePlanning.PlanManeuver(
            CurrentSpeed,
            ai.LaneChangeBaseDurationSeconds,
            ai.LaneChangeReferenceSpeedMs,
            ai.LaneChangeDurationSpeedExponent,
            ai.LaneChangeAggressionSpread,
            new LaneChangePlanning.ManeuverLimits(
                ai.LaneChangeMaxAggression,
                ai.LaneChangeMinSpeedRatio,
                ai.LaneChangeMaxSpeedRatio,
                ai.LaneChangeMinDurationScale,
                ai.LaneChangeMaxDurationScale,
                ai.LaneChangeMinDurationSeconds,
                ai.LaneChangeMaxDurationSeconds,
                ai.LaneChangeMinLengthMeters));
        int side = ChooseLaneChangeSide(maneuver.LengthMeters);
        if (side == 0)
            return;

        var points = _spline.Points;
        int neighbor = LaneChangePlanning.SameDirectionNeighbor(points, CurrentSplinePointId, side);
        if (neighbor < 0)
            return;

        _laneChangeSide = side;
        _laneChangeDistance = 0;
        _laneChangeLength = maneuver.LengthMeters;
        _laneChangeTargetPointId = neighbor;
        SetLaneChangeClaim(neighbor);
        if (motivated)
            _retainsPassingSpeed = true;

        _laneChangeActive = true;
        Log.Verbose("AI {SessionId} lane change {Direction} ({Reason}), {Duration:0.0}s over {Length:0}m, aggression {Aggression:0.00}",
            EntryCar.SessionId, side < 0 ? "left" : "right", motivated ? "passing" : "random", maneuver.DurationSeconds, maneuver.LengthMeters, maneuver.Aggression);
    }

    private bool CanAttemptLaneChange(AiState? closestAiState, float closestAiStateDistance)
    {
        var ai = _configuration.Extra.AiParams;
        if (!ai.EnableLaneChanges || _laneChangeActive)
            return false;
        if (CurrentSpeed < ai.LaneChangeMinSpeedMs)
            return false;

        long now = _sessionManager.ServerTimeMilliseconds;
        if (now < _laneChangeCooldownUntil || now < SpawnProtectionEnds)
            return false;
        if (_nextJunctionId >= 0)
            return false;
        if (closestAiState != null && closestAiStateDistance < _minObstacleDistance)
            return false;
        if (IsLaneChangeForbiddenHere())
            return false;
        if (!IsInsideAnyNetworkBubble())
            return false;

        return true;
    }

    private bool IsInsideAnyNetworkBubble()
    {
        float bubbleDistanceSquared = EntryCar.NetworkDistanceSquared;
        var cars = _entryCarManager.EntryCars;
        for (int i = 0; i < cars.Length; i++)
        {
            var player = cars[i];
            if (player.Client?.HasSentFirstUpdate != true)
                continue;

            if (Vector3.DistanceSquared(Status.Position, NetworkBubbleOrigin(player)) <= bubbleDistanceSquared)
                return true;
        }

        return false;
    }

    private static Vector3 NetworkBubbleOrigin(EntryCar player)
    {
        var spectated = player.TargetCar;
        if (spectated == null)
            return player.Status.Position;

        if (spectated.AiControlled && spectated.LastSeenAiState[player.SessionId] != null)
            return spectated.LastSeenAiState[player.SessionId]!.Status.Position;

        return spectated.Status.Position;
    }

    private bool IsLaneChangeForbiddenHere()
    {
        var spheres = _configuration.Extra.AiParams.LaneChangeForbiddenSpheres;
        if (spheres == null)
            return false;

        foreach (var sphere in spheres)
        {
            if (Vector3.DistanceSquared(Status.Position, sphere.Center) < sphere.RadiusMeters * sphere.RadiusMeters)
                return true;
        }

        return false;
    }

    private bool IsMotivatedToChangeLanes(AiState? leader, float leaderDistance)
    {
        if (leader == null)
            return false;

        return IsClosingOn(FollowSpeed(leader), leaderDistance);
    }

    private int ChooseLaneChangeSide(float lengthMeters)
    {
        bool left = LaneChangeSideIsClear(-1, lengthMeters);
        bool right = LaneChangeSideIsClear(1, lengthMeters);
        if (left && right)
            return Random.Shared.Next(2) == 0 ? -1 : 1;
        if (left)
            return -1;
        if (right)
            return 1;

        return 0;
    }

    private bool LaneChangeSideIsClear(int side, float lengthMeters)
    {
        var ai = _configuration.Extra.AiParams;
        if (!LaneChangePlanning.TryBuildWindow(_spline.Points, CurrentSplinePointId, side, lengthMeters, ai.LaneChangeGapAheadMeters, ai.LaneChangeGapBehindMeters, _laneChangeWindow))
            return false;

        float maxPlayerDistanceSquared = ai.PlayerObstacleMaxSplineDistanceMeters * ai.PlayerObstacleMaxSplineDistanceMeters;
        bool ignorePlayers = ShouldIgnorePlayerObstacles();
        for (int i = 0; i < _laneChangeWindow.Count; i++)
        {
            var spot = _laneChangeWindow[i];
            if (LanePointBlocks(spot, lengthMeters, ai.LaneChangeGapAheadMeters, _spline.SlowestAiStates[spot.PointId])
                || LanePointBlocks(spot, lengthMeters, ai.LaneChangeGapAheadMeters, _spline.LaneChangeClaims[spot.PointId]))
                return false;
        }

        if (ignorePlayers)
            return true;

        var cars = _entryCarManager.EntryCars;
        for (int i = 0; i < cars.Length; i++)
        {
            var player = cars[i];
            if (player.Client?.HasSentFirstUpdate != true)
                continue;

            var (pointId, distanceSquared) = _spline.WorldToSpline(player.Status.Position);
            if (distanceSquared > maxPlayerDistanceSquared)
                continue;
            if (PlayerInWindowBlocks(pointId, player.Status.Velocity.Length(), lengthMeters, ai.LaneChangeGapAheadMeters))
                return false;
        }

        return true;
    }

    private bool LanePointBlocks(LaneChangePlanning.LaneWindowPoint spot, float maneuverMeters, float gapAheadMeters, AiState? traffic)
    {
        if (traffic == null || traffic == this || !traffic.Initialized)
            return false;
        if (spot.DistanceMeters < 0f)
            return true;

        float required = LaneChangePlanning.RequiredAheadClearance(maneuverMeters, gapAheadMeters, CurrentSpeed, traffic.CurrentSpeed);
        return spot.DistanceMeters < required;
    }

    private bool PlayerInWindowBlocks(int pointId, float playerSpeedMs, float maneuverMeters, float gapAheadMeters)
    {
        bool found = false;
        float aheadDistance = float.MaxValue;
        for (int i = 0; i < _laneChangeWindow.Count; i++)
        {
            var spot = _laneChangeWindow[i];
            if (spot.PointId != pointId)
                continue;
            if (spot.DistanceMeters < 0f)
                return true;

            found = true;
            if (spot.DistanceMeters < aheadDistance)
                aheadDistance = spot.DistanceMeters;
        }

        if (!found)
            return false;

        float required = LaneChangePlanning.RequiredAheadClearance(maneuverMeters, gapAheadMeters, CurrentSpeed, playerSpeedMs);
        return aheadDistance < required;
    }

    private bool TrySampleLane(int pointId, float fraction, out CatmullRom.CatmullRomPoint sample, out float camber, out float segmentLength)
    {
        sample = default;
        camber = 0;
        segmentLength = 0;
        if (pointId < 0 || !TryGetTangents(pointId, out var startTangent, out var endTangent))
            return false;
        if (!_junctionEvaluator.TryNext(pointId, out var nextPointId))
            return false;

        var points = _spline.Points;
        segmentLength = Vector3.Distance(points[nextPointId].Position, points[pointId].Position);
        if (segmentLength < 0.01f)
            return false;

        float t = Math.Clamp(fraction, 0f, 1f);
        sample = CatmullRom.Evaluate(points[pointId].Position, points[nextPointId].Position, startTangent, endTangent, t);
        camber = _spline.Operations.GetCamber(pointId, t);
        return true;
    }

    private void SetLaneChangeClaim(int pointId)
    {
        if (pointId == _laneChangeClaimPointId)
            return;

        if (_laneChangeClaimPointId >= 0)
            _spline.LaneChangeClaims.Release(_laneChangeClaimPointId, this);
        if (pointId >= 0)
            _spline.LaneChangeClaims.Claim(pointId, this);

        _laneChangeClaimPointId = pointId;
    }

    private void ClearLaneChange()
    {
        if (_laneChangeClaimPointId >= 0)
        {
            _spline.LaneChangeClaims.Release(_laneChangeClaimPointId, this);
            _laneChangeClaimPointId = -1;
        }

        _laneChangeActive = false;
        _laneChangeSide = 0;
        _laneChangeTargetPointId = -1;
        _laneChangeDistance = 0;
        _laneChangeLength = 0;
    }

    private bool CommitLaneChange()
    {
        int side = _laneChangeSide;
        int fallbackPoint = _laneChangeTargetPointId;
        var points = _spline.Points;
        int targetPoint = LaneChangePlanning.SameDirectionNeighbor(points, CurrentSplinePointId, side);
        float fraction = _currentVecLength > 0.01f ? Math.Clamp(_currentVecProgress / _currentVecLength, 0f, 1f) : 0f;
        if (targetPoint < 0)
        {
            targetPoint = fallbackPoint;
            fraction = 1f;
        }

        if (targetPoint < 0 || !_junctionEvaluator.TryNext(targetPoint, out var nextPointId))
        {
            ClearLaneChange();
            return false;
        }

        float segmentLength = Vector3.Distance(points[nextPointId].Position, points[targetPoint].Position);
        if (segmentLength < 0.01f)
        {
            ClearLaneChange();
            return false;
        }

        _laneChangeCooldownUntil = _sessionManager.ServerTimeMilliseconds + _configuration.Extra.AiParams.LaneChangeCooldownMilliseconds;
        CurrentSplinePointId = targetPoint;
        _currentVecProgress = fraction * segmentLength;
        _currentVecLength = segmentLength;
        CalculateTangents();
        UpdateSpeed();
        ClearLaneChange();
        return true;
    }

    private bool AdvanceAlongSpline(float moveMeters)
    {
        if (!_laneChangeActive)
            return Step(moveMeters);

        float remaining = _laneChangeLength - _laneChangeDistance;
        float step = MathF.Min(moveMeters, MathF.Max(0f, remaining));
        if (!Step(step))
            return false;

        _laneChangeDistance += step;
        if (_laneChangeDistance < _laneChangeLength - 0.01f)
            return true;

        float overshoot = moveMeters - step;
        if (!CommitLaneChange())
        {
            Log.Verbose("AI {SessionId} lane change had no destination, despawning", EntryCar.SessionId);
            Despawn();
            return false;
        }

        Log.Verbose("AI {SessionId} finished lane change", EntryCar.SessionId);
        return overshoot <= 0.001f || Step(overshoot);
    }

    private bool Step(float meters)
    {
        if (Move(_currentVecProgress + meters) && _junctionEvaluator.TryNext(CurrentSplinePointId, out _))
            return true;

        Log.Verbose("Car {SessionId} reached spline end, despawning", EntryCar.SessionId);
        Despawn();
        return false;
    }

    public void Update()
    {
        if (!Initialized)
            return;

        var ops = _spline.Operations;

        long currentTime = _sessionManager.ServerTimeMilliseconds;
        long dt = currentTime - _lastTick;
        _lastTick = currentTime;

        if (Acceleration != 0)
        {
            CurrentSpeed += Acceleration * (dt / 1000.0f);
                
            if ((Acceleration < 0 && CurrentSpeed < TargetSpeed) || (Acceleration > 0 && CurrentSpeed > TargetSpeed))
            {
                CurrentSpeed = TargetSpeed;
                Acceleration = 0;
            }
        }

        float moveMeters = (dt / 1000.0f) * CurrentSpeed;
        if (!AdvanceAlongSpline(moveMeters))
            return;
        if (!_junctionEvaluator.TryNext(CurrentSplinePointId, out var nextPoint))
        {
            Despawn();
            return;
        }

        float sourceFraction = _currentVecLength > 0.01f ? _currentVecProgress / _currentVecLength : 0f;
        CatmullRom.CatmullRomPoint smoothPos = CatmullRom.Evaluate(ops.Points[CurrentSplinePointId].Position, 
            ops.Points[nextPoint].Position, 
            _startTangent, 
            _endTangent, 
            sourceFraction);
        float camber = ops.GetCamber(CurrentSplinePointId, sourceFraction);

        if (_laneChangeActive)
        {
            int neighbor = LaneChangePlanning.SameDirectionNeighbor(ops.Points, CurrentSplinePointId, _laneChangeSide);
            if (neighbor >= 0 && TrySampleLane(neighbor, sourceFraction, out var targetSample, out float targetCamber, out float targetSegmentLength))
            {
                SetLaneChangeClaim(neighbor);
                _laneChangeTargetPointId = neighbor;
                float progress = _laneChangeLength > 0f ? Math.Clamp(_laneChangeDistance / _laneChangeLength, 0f, 1f) : 1f;
                float weight = LaneChangePlanning.Weight(progress);
                var sourcePosition = smoothPos.Position;
                smoothPos.Position = Vector3.Lerp(sourcePosition, targetSample.Position, weight);
                smoothPos.Tangent = LaneChangePlanning.PathTangent(
                    sourcePosition,
                    targetSample.Position,
                    smoothPos.Tangent,
                    targetSample.Tangent,
                    progress,
                    _laneChangeLength,
                    _currentVecLength,
                    targetSegmentLength);
                camber += (targetCamber - camber) * weight;
            }
            else if (_laneChangeDistance >= _laneChangeLength * 0.5f && CommitLaneChange())
            {
                Log.Verbose("AI {SessionId} finished lane change early", EntryCar.SessionId);
                if (!_junctionEvaluator.TryNext(CurrentSplinePointId, out nextPoint))
                {
                    Despawn();
                    return;
                }

                sourceFraction = _currentVecLength > 0.01f ? _currentVecProgress / _currentVecLength : 0f;
                smoothPos = CatmullRom.Evaluate(ops.Points[CurrentSplinePointId].Position,
                    ops.Points[nextPoint].Position,
                    _startTangent,
                    _endTangent,
                    sourceFraction);
                camber = ops.GetCamber(CurrentSplinePointId, sourceFraction);
            }
            else
            {
                ClearLaneChange();
            }
        }
            
        Vector3 rotation = new Vector3
        {
            X = MathF.Atan2(smoothPos.Tangent.Z, smoothPos.Tangent.X) - MathF.PI / 2,
            Y = (MathF.Atan2(new Vector2(smoothPos.Tangent.Z, smoothPos.Tangent.X).Length(), smoothPos.Tangent.Y) - MathF.PI / 2) * -1f,
            Z = camber
        };

        float tyreAngularSpeed = GetTyreAngularSpeed(CurrentSpeed, EntryCar.TyreDiameterMeters);
        byte encodedTyreAngularSpeed =  (byte) (Math.Clamp(MathF.Round(MathF.Log10(tyreAngularSpeed + 1.0f) * 20.0f) * Math.Sign(tyreAngularSpeed), -100.0f, 154.0f) + 100.0f);

        Status.Timestamp = _sessionManager.ServerTimeMilliseconds;
        Status.Position = smoothPos.Position with { Y = smoothPos.Position.Y + EntryCar.AiSplineHeightOffsetMeters };
        Status.Rotation = rotation;
        Status.Velocity = smoothPos.Tangent * CurrentSpeed;
        Status.SteerAngle = 127;
        Status.WheelAngle = 127;
        Status.TyreAngularSpeed[0] = encodedTyreAngularSpeed;
        Status.TyreAngularSpeed[1] = encodedTyreAngularSpeed;
        Status.TyreAngularSpeed[2] = encodedTyreAngularSpeed;
        Status.TyreAngularSpeed[3] = encodedTyreAngularSpeed;
        Status.EngineRpm = (ushort)MathUtils.Lerp(EntryCar.AiIdleEngineRpm, EntryCar.AiMaxEngineRpm, CurrentSpeed / _configuration.Extra.AiParams.MaxSpeedMs);
        Status.StatusFlag = CarStatusFlags.LightsOn
                            | CarStatusFlags.HighBeamsOff
                            | (_sessionManager.ServerTimeMilliseconds < _stoppedForCollisionUntil || CurrentSpeed < 20 / 3.6f ? CarStatusFlags.HazardsOn : 0)
                            | (CurrentSpeed == 0 || Acceleration < 0 ? CarStatusFlags.BrakeLightsOn : 0)
                            | (_stoppedForObstacle && _sessionManager.ServerTimeMilliseconds > _obstacleHonkStart && _sessionManager.ServerTimeMilliseconds < _obstacleHonkEnd ? CarStatusFlags.Horn : 0)
                            | GetWiperSpeed(_weatherManager.CurrentWeather.RainIntensity)
                            | (_laneChangeActive
                                ? (_laneChangeSide < 0 ? CarStatusFlags.IndicateLeft : CarStatusFlags.IndicateRight)
                                : _indicator);
        Status.Gear = 2;
    }
        
    private static float GetTyreAngularSpeed(float speed, float wheelDiameter)
    {
        return speed / (MathF.PI * wheelDiameter) * 6;
    }

    private static CarStatusFlags GetWiperSpeed(float rainIntensity)
    {
        return rainIntensity switch
        {
            < 0.05f => 0,
            < 0.25f => CarStatusFlags.WiperLevel1,
            < 0.5f => CarStatusFlags.WiperLevel2,
            _ => CarStatusFlags.WiperLevel3
        };
    }
}
