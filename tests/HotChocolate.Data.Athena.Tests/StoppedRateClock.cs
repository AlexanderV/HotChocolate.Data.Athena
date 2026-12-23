using System.Reflection;

namespace HotChocolate.Data.Athena.Tests;

internal static class StoppedRateClock
{
    /// <summary>
    /// The limits of the calls to the API (API-25) of the runner read a clock that never moves: the call after the burst always waits, however fast or
    /// slow the machine runs. With the real clock a test that expects a wait fails whenever its own steps take longer than the gap of the limit.
    /// </summary>
    public static AthenaQueryRunner WithStoppedRateClock(this AthenaQueryRunner runner, AthenaApiRateLimits limits)
    {
        var buckets = (AthenaApiRateLimiter?[])typeof(AthenaQueryRunner)
            .GetField("_limiters", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(runner)!;

        buckets[(int)AthenaApiCall.Start] = Stopped(limits.Start);
        buckets[(int)AthenaApiCall.Status] = Stopped(limits.Status);
        buckets[(int)AthenaApiCall.Results] = Stopped(limits.Results);
        buckets[(int)AthenaApiCall.Other] = Stopped(limits.Other);

        return runner;
    }

    private static AthenaApiRateLimiter? Stopped(AthenaApiRate? rate) => rate is null ? null : new AthenaApiRateLimiter(rate, () => 0);
}
