namespace HotChocolate.Data.Athena;

/// <summary>
/// A pause with part of it left to chance (PERF-04): <c>pause * (1 - jitter * u)</c> with <c>u</c> a random number in <c>[0, 1)</c>,
/// so the pause is between <c>pause * (1 - jitter)</c> and <c>pause</c> and never longer than the one that was asked for.
/// </summary>
internal static class AthenaJitter
{
    public static TimeSpan Apply(TimeSpan pause, double jitter, Func<double>? random = null)
    {
        if (jitter <= 0 || pause <= TimeSpan.Zero)
        {
            return pause;
        }

        var share = Math.Clamp(random?.Invoke() ?? Random.Shared.NextDouble(), 0, 1);

        return TimeSpan.FromTicks((long)(pause.Ticks * (1 - (Math.Min(jitter, 1) * share))));
    }
}
