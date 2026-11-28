using System.Threading;

namespace AssettoServer.Server.Ai.Splines;

/// <summary>
/// Destination spline point currently claimed by a car that is mid lane change.
/// Other cars' lookahead treats a claim like a car already sitting on that point.
/// </summary>
public class LaneChangeClaims
{
    private readonly AiState?[] _claims;
    private readonly ReaderWriterLockSlim _lock = new();

    public LaneChangeClaims(int numPoints)
    {
        _claims = new AiState?[numPoints];
    }

    public AiState? this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_claims.Length)
                return null;

            return _claims[index];
        }
    }

    public void Claim(int pointId, AiState state)
    {
        if ((uint)pointId >= (uint)_claims.Length)
            return;

        _lock.EnterWriteLock();
        try
        {
            _claims[pointId] = state;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public void Release(int pointId, AiState state)
    {
        if ((uint)pointId >= (uint)_claims.Length)
            return;

        _lock.EnterWriteLock();
        try
        {
            if (_claims[pointId] == state)
                _claims[pointId] = null;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }
}
