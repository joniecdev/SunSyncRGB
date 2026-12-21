namespace SunSyncRGB.Shared.OpenRgb;

/// <summary>
/// Retry schedule for reaching the OpenRGB SDK server.
/// Inside the "fast window" (first minute after service start or after resume from sleep) the connection is retried
/// every <see cref="FastRetryInterval"/>; afterwards a gentler backoff is used, and once it is exhausted the job stops
/// and the next schedule tick starts a new attempt.
/// </summary>
public static class OpenRgbRetryPolicy
{
    public static readonly TimeSpan FastRetryWindow = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan FastRetryInterval = TimeSpan.FromSeconds(1.5);

    public static IReadOnlyList<TimeSpan> SlowBackoffDelays { get; } =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30)
    ];

    /// <summary>
    /// Returns the delay before the next attempt, or null when the job should give up (next schedule tick retries).
    /// </summary>
    /// <param name="nowUtc">Current UTC time.</param>
    /// <param name="fastWindowEndUtc">End of the fast retry window.</param>
    /// <param name="slowFailuresSoFar">Number of failures that already happened outside the fast window.</param>
    public static TimeSpan? GetNextDelay(DateTime nowUtc, DateTime fastWindowEndUtc, int slowFailuresSoFar)
    {
        if (nowUtc < fastWindowEndUtc)
        {
            return FastRetryInterval;
        }

        return slowFailuresSoFar >= 0 && slowFailuresSoFar < SlowBackoffDelays.Count
            ? SlowBackoffDelays[slowFailuresSoFar]
            : null;
    }

    public static bool IsInFastWindow(DateTime nowUtc, DateTime fastWindowEndUtc) => nowUtc < fastWindowEndUtc;
}
