namespace HotChocolate.Data.Athena;

/// <summary>
/// What the server lets the client do with the arguments of <see cref="UseAthenaArgumentsAttribute"/>:
/// whether an argument may be used, what it is when the client leaves it out and how far it may go.
/// The policy is a part of <see cref="AthenaOptions"/> and of every layer of <see cref="AthenaSettings"/>; a value
/// that a layer does not set comes from the layer before it, and without any layer everything is allowed,
/// nothing has a default and nothing is bounded. The number of rows has its own settings: the default and the
/// bound of <c>take</c> are <see cref="AthenaOptions.DefaultLimit"/> and <see cref="AthenaOptions.MaxLimit"/>,
/// the bound of <c>skip</c> is <see cref="AthenaOptions.MaxOffset"/>.
/// </summary>
/// <remarks>
/// It governs the client only: a value that the server sets with <c>.Take()</c>, <c>.Sample()</c> and the like is
/// not checked against it. The arguments of a field are read when its query is created, so the policy is that of
/// the layers up to the field; <c>.WithSettings(...)</c> comes later and cannot change it.
/// </remarks>
public sealed class AthenaArgumentPolicy
{
    /// <summary>Lifts <see cref="MaxSample"/>.</summary>
    public const double WholeTable = 100;

    /// <summary>Whether the client may send <c>skip</c>. The argument exists on the field when the field has <see cref="AthenaArguments.Skip"/>.</summary>
    public bool? AllowSkip { get; set; }

    /// <summary>Whether the client may send <c>take</c>.</summary>
    public bool? AllowTake { get; set; }

    /// <summary>Whether the client may send <c>distinct</c>.</summary>
    public bool? AllowDistinct { get; set; }

    /// <summary>Whether the client may send <c>asOf</c>.</summary>
    public bool? AllowAsOf { get; set; }

    /// <summary>
    /// Whether the client may send <c>asOfVersion</c>. A snapshot has no known time, so the argument is
    /// refused anyway while <see cref="MinAsOf"/> or <see cref="MaxAsOfAge"/> limit how far back the client may go.
    /// </summary>
    public bool? AllowAsOfVersion { get; set; }

    /// <summary>Whether the client may send <c>sample</c>.</summary>
    public bool? AllowSample { get; set; }

    /// <summary>
    /// Whether the client may send <c>fullScan: true</c> (GQL-26). It concerns the client only: <c>.AllowFullScan()</c> of the
    /// server does not ask the policy.
    /// </summary>
    public bool? AllowFullScan { get; set; }

    /// <summary>
    /// Whether the client may send <c>maxAge</c> (PERF-09), the age in seconds of a result it accepts. It can only shorten what the
    /// server keeps (<see cref="AthenaOptions.CacheDuration"/>, <see cref="AthenaOptions.ResultReuseMaxAge"/>), never lengthen it.
    /// </summary>
    public bool? AllowMaxAge { get; set; }

    /// <summary>
    /// The shortest <c>maxAge</c> the client may send; a client that asks for fresher data than this is refused, because fresh data
    /// is not served from the cache and costs a scan. <see cref="TimeSpan.Zero"/> lifts the bound.
    /// </summary>
    public TimeSpan? MinMaxAge { get; set; }

    /// <summary>
    /// The age applied when the client does not send <c>maxAge</c>, on the fields that have the argument; the client replaces it.
    /// It is not checked against <see cref="MinMaxAge"/>, which binds the client. <see cref="Timeout.InfiniteTimeSpan"/> lifts it.
    /// </summary>
    public TimeSpan? DefaultMaxAge { get; set; }

    /// <summary>Removes duplicate rows when the client does not send <c>distinct</c>; <c>distinct: false</c> turns it off.</summary>
    public bool? DefaultDistinct { get; set; }

    /// <summary>
    /// The percentage of rows to read when the client does not send <c>sample</c>. Zero turns the default off.
    /// It is not checked against <see cref="MinSample"/> and <see cref="MaxSample"/>, which bind the client.
    /// </summary>
    public double? DefaultSample { get; set; }

    /// <summary>The earliest moment <c>asOf</c> may name. <see cref="DateTimeOffset.MinValue"/> lifts the bound.</summary>
    public DateTimeOffset? MinAsOf { get; set; }

    /// <summary>How far back from now <c>asOf</c> may reach. <see cref="Timeout.InfiniteTimeSpan"/> lifts the bound.</summary>
    public TimeSpan? MaxAsOfAge { get; set; }

    /// <summary>The smallest <c>sample</c>, in percent. Zero lifts the bound.</summary>
    public double? MinSample { get; set; }

    /// <summary>The biggest <c>sample</c>, in percent. <see cref="WholeTable"/> lifts the bound.</summary>
    public double? MaxSample { get; set; }

    internal bool IsSet
        => AllowSkip is not null || AllowTake is not null || AllowDistinct is not null || AllowAsOf is not null
            || AllowAsOfVersion is not null || AllowSample is not null || AllowFullScan is not null || DefaultDistinct is not null
            || DefaultSample is not null || MinAsOf is not null || MaxAsOfAge is not null || MinSample is not null
            || MaxSample is not null || AllowMaxAge is not null || MinMaxAge is not null || DefaultMaxAge is not null;

    /// <summary>The age bound of <c>asOf</c>, <c>null</c> when there is none.</summary>
    internal TimeSpan? AgeLimit => MaxAsOfAge is { } age && age != Timeout.InfiniteTimeSpan ? age : null;

    /// <summary>The earliest moment of <c>asOf</c>, <c>null</c> when there is none.</summary>
    internal DateTimeOffset? EarliestAsOf => MinAsOf is { } min && min != DateTimeOffset.MinValue ? min : null;

    internal double? LowestSample => MinSample is > 0 ? MinSample : null;

    internal double? HighestSample => MaxSample is { } max && max < WholeTable ? max : null;

    /// <summary>Writes what <paramref name="layer"/> sets over this policy.</summary>
    internal void Merge(AthenaArgumentPolicy layer)
    {
        AllowSkip = layer.AllowSkip ?? AllowSkip;
        AllowTake = layer.AllowTake ?? AllowTake;
        AllowDistinct = layer.AllowDistinct ?? AllowDistinct;
        AllowAsOf = layer.AllowAsOf ?? AllowAsOf;
        AllowAsOfVersion = layer.AllowAsOfVersion ?? AllowAsOfVersion;
        AllowSample = layer.AllowSample ?? AllowSample;
        AllowFullScan = layer.AllowFullScan ?? AllowFullScan;
        AllowMaxAge = layer.AllowMaxAge ?? AllowMaxAge;
        MinMaxAge = layer.MinMaxAge ?? MinMaxAge;
        DefaultMaxAge = layer.DefaultMaxAge ?? DefaultMaxAge;
        DefaultDistinct = layer.DefaultDistinct ?? DefaultDistinct;
        DefaultSample = layer.DefaultSample ?? DefaultSample;
        MinAsOf = layer.MinAsOf ?? MinAsOf;
        MaxAsOfAge = layer.MaxAsOfAge ?? MaxAsOfAge;
        MinSample = layer.MinSample ?? MinSample;
        MaxSample = layer.MaxSample ?? MaxSample;
    }

    internal AthenaArgumentPolicy Clone() => (AthenaArgumentPolicy)MemberwiseClone();

    /// <summary>A value that no client could satisfy is a mistake of the server, not of the client.</summary>
    /// <exception cref="InvalidOperationException">A value is out of its range or the bounds contradict each other.</exception>
    internal void Validate()
    {
        Percent(nameof(DefaultSample), DefaultSample);
        Percent(nameof(MinSample), MinSample);
        Percent(nameof(MaxSample), MaxSample);

        if (LowestSample is { } low && HighestSample is { } high && low > high)
        {
            throw Invalid($"{nameof(MinSample)} ({low}) is bigger than {nameof(MaxSample)} ({high}).");
        }

        if (MaxAsOfAge is { } age && age != Timeout.InfiniteTimeSpan && age <= TimeSpan.Zero)
        {
            throw Invalid($"{nameof(MaxAsOfAge)} has to be positive; Timeout.InfiniteTimeSpan lifts the bound.");
        }

        if (MinMaxAge is { } floor && floor < TimeSpan.Zero)
        {
            throw Invalid($"{nameof(MinMaxAge)} must not be negative.");
        }

        if (DefaultMaxAge is { } age0 && age0 != Timeout.InfiniteTimeSpan && age0 < TimeSpan.Zero)
        {
            throw Invalid($"{nameof(DefaultMaxAge)} must not be negative; Timeout.InfiniteTimeSpan lifts it.");
        }

        static void Percent(string name, double? value)
        {
            if (value is not null and not (>= 0 and <= WholeTable))
            {
                throw Invalid($"{name} is a percentage between 0 and 100, not {value}.");
            }
        }

        static InvalidOperationException Invalid(string message) => new($"The argument policy is wrong: {message}");
    }
}
