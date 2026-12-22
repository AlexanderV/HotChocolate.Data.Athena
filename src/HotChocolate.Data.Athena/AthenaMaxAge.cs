namespace HotChocolate.Data.Athena;

/// <summary>
/// How the age a query accepts (<see cref="AthenaPrestoExecutable{T}.WithMaxAge"/>, the argument <c>maxAge</c>) narrows the cache of
/// the gateway and the reuse of results in Athena (PERF-09).
/// </summary>
internal static class AthenaMaxAge
{
    /// <summary>The age a cached result may have: <paramref name="configured"/> or <paramref name="maxAge"/>, whichever is shorter; no cache stays none.</summary>
    public static TimeSpan? Age(TimeSpan? configured, TimeSpan? maxAge)
        => maxAge is { } own && configured is { } set && own < set ? own : configured;

    /// <summary>The age of a result Athena may reuse; it counts whole minutes, so under one the reuse is off.</summary>
    public static TimeSpan? Reuse(TimeSpan? configured, TimeSpan? maxAge)
        => Age(configured, maxAge) is { } age && age < TimeSpan.FromMinutes(1) && configured is { } set && set > age ? TimeSpan.Zero : Age(configured, maxAge);
}
