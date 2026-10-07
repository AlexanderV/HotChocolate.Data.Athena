namespace HotChocolate.Data.Athena;

/// <summary>
/// Executes a SQL statement in Athena and returns its rows.
/// </summary>
public interface IAthenaQueryRunner
{
    Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default);
}

/// <summary>
/// A SQL statement and the values of its <c>?</c> placeholders, as SQL literals.
/// </summary>
public sealed record AthenaStatement(string Sql, IReadOnlyList<string> Parameters)
{
    /// <summary>The workgroup to run in instead of <see cref="AthenaOptions.WorkGroup"/>.</summary>
    public string? WorkGroup { get; init; }

    /// <summary>
    /// The time the statement may take altogether; the shorter of it and
    /// <see cref="AthenaOptions.TotalTimeout"/> applies.
    /// </summary>
    public TimeSpan? Timeout { get; init; }

    public static implicit operator AthenaStatement(string sql) => new(sql, []);
}

/// <summary>
/// The rows of a query, without the header row. Values are in the textual form Athena returns.
/// </summary>
public sealed record AthenaResultSet(
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<string?>> Rows,
    AthenaQueryStatistics? Statistics = null)
{
    /// <summary>The result was served from the memory of the gateway, Athena was not called.</summary>
    public bool FromCache { get; init; }
}

/// <summary>
/// What a query cost: Athena bills by <see cref="DataScannedInBytes"/>.
/// </summary>
public sealed record AthenaQueryStatistics(
    string QueryExecutionId,
    long DataScannedInBytes,
    TimeSpan EngineExecutionTime,
    TimeSpan QueueTime,
    TimeSpan TotalExecutionTime,
    bool ReusedPreviousResult);
