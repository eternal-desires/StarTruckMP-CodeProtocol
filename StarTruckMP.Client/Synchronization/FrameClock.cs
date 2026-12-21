using UnityEngine;

namespace StarTruckMP.Client.Synchronization;

/// <summary>
/// Real time in seconds, sampled once per frame so every object updated in a frame sees the same instant.
/// Used for all network timing instead of Time.unscaledTime, which in Star Trucker can drift far from the
/// wall clock (measured running at twice real time while the game was throttled in the background).
/// </summary>
public static class FrameClock
{
    private static int _frame = -1;
    private static double _now;

    public static double Now
    {
        get
        {
            var frame = Time.frameCount;
            if (frame != _frame)
            {
                _frame = frame;
                _now = Time.realtimeSinceStartupAsDouble;
            }
            return _now;
        }
    }
}
