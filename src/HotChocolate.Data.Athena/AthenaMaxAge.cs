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

    /// <summary>The shorter of two ages that were asked for; <c>null</c> is no age.</summary>
    public static TimeSpan? Shortest(TimeSpan? first, TimeSpan? second)
        => first is { } a && second is { } b ? (a < b ? a : b) : first ?? second;

    /// <summary>
    /// How long after the cache term <paramref name="cache"/> an expired result may still be served (PERF-12): the term plus
    /// <paramref name="stale"/> is the total age, cut at <paramref name="bound"/>, the shortest age the client accepts; what is left
    /// after the term is the window. No window without a cache term, and none when the client accepts nothing older than the term.
    /// </summary>
    public static TimeSpan? Stale(TimeSpan? stale, TimeSpan? cache, TimeSpan? bound)
    {
        if (stale is not { } window || cache is not { } term || term <= TimeSpan.Zero)
        {
            return null;
        }

        var total = term + window;

        if (bound is { } limit && limit < total)
        {
            total = limit;
        }

        return total > term ? total - term : null;
    }

    /// <summary>The age of a result Athena may reuse; it counts whole minutes, so under one the reuse is off.</summary>
    public static TimeSpan? Reuse(TimeSpan? configured, TimeSpan? maxAge)
        => Age(configured, maxAge) is { } age && age < TimeSpan.FromMinutes(1) && configured is { } set && set > age ? TimeSpan.Zero : Age(configured, maxAge);
}
