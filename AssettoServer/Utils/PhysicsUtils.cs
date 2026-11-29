using System;

namespace AssettoServer.Utils;

public static class PhysicsUtils
{
    public const float Gravity = 9.80665f;
        
    public static float CalculateBrakingDistance(float speed, float deceleration = Gravity)
    {
        return MathF.Pow(speed, 2) / (2 * deceleration);
    }

    public static float CalculateBrakingDistance(float fromSpeed, float toSpeed, float deceleration)
    {
        float drop = fromSpeed * fromSpeed - toSpeed * toSpeed;
        if (drop <= 0 || deceleration <= 0)
            return 0;
        return drop / (2 * deceleration);
    }

    /// <summary>v² = lateralAcceleration * radius, with lateralAcceleration in m/s².</summary>
    public static float CalculateMaxCorneringSpeedSquared(float radius, float lateralAcceleration)
    {
        if (radius <= 0 || lateralAcceleration <= 0)
            return 0;
        return lateralAcceleration * radius;
    }
    
    public static float CalculateMaxCorneringSpeed(float radius, float lateralAcceleration)
    {
        return MathF.Sqrt(CalculateMaxCorneringSpeedSquared(radius, lateralAcceleration));
    }
}
