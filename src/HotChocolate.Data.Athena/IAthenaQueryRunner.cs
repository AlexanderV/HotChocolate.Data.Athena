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
    /// The class of the statement in the queue of the gateway (<see cref="AthenaOptions.PriorityClasses"/>, PERF-14): the place of its
    /// rank and its cap. <c>null</c> for none. The workgroup of the class is not taken from here: the executables of the gateway write
    /// it into <see cref="WorkGroup"/>. A name that is not declared is an error.
    /// </summary>
    public string? Priority { get; init; }

    // The statement with the values in their places, for the plan of a statement with parameters (GQL-14).
    internal string? Explainable { get; init; }

    // The probe of the readiness check (OBS-11): it is not a query of a user, so the listeners of the diagnostic events do not hear of it.
    internal bool Probe { get; init; }

    /// <summary>
    /// The time the statement may take altogether instead of <see cref="AthenaOptions.TotalTimeout"/>;
    /// <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> lifts the limit.
    /// </summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>The time one run in Athena may take instead of <see cref="AthenaOptions.QueryTimeout"/>.</summary>
    public TimeSpan? QueryTimeout { get; init; }

    /// <summary>How often a run that failed with a retryable error is started again instead of <see cref="AthenaOptions.MaxRetries"/>.</summary>
    public int? MaxRetries { get; init; }

    /// <summary>
    /// How old a result Athena may reuse instead of <see cref="AthenaOptions.ResultReuseMaxAge"/>; zero turns the reuse off.
    /// </summary>
    public TimeSpan? ResultReuseMaxAge { get; init; }

    /// <summary>
    /// The bytes the query may scan instead of <see cref="AthenaOptions.MaxScannedBytesPerQuery"/>: the running
    /// query is stopped when its statistics show more.
    /// </summary>
    public long? MaxScannedBytes { get; init; }

    /// <summary>
    /// The bytes the query is expected to scan (<see cref="AthenaOptions.ScanEstimate"/>), <c>null</c> when nothing
    /// is known. The gateway holds them of the scan budget of the request while the query runs.
    /// </summary>
    public long? ScanEstimate { get; init; }

    /// <summary>
    /// The memory the values of the result may take instead of <see cref="AthenaOptions.MaxResultBytes"/>;
    /// <see cref="long.MaxValue"/> for no limit. A runner refuses a bigger result with
    /// <see cref="AthenaErrorCodes.ResultTooLarge"/>.
    /// </summary>
    public long? MaxResultBytes { get; init; }

    /// <summary>
    /// How long the gateway keeps the result in memory instead of <see cref="AthenaOptions.CacheDuration"/>;
    /// zero turns the cache off.
    /// </summary>
    public TimeSpan? CacheDuration { get; init; }

    /// <summary>
    /// The result of the statement cannot change: every table it reads is read at a snapshot that is named
    /// (<c>FOR VERSION AS OF</c>), and it calls no function whose result changes (<see cref="AthenaOptions.NondeterministicFunctions"/>).
    /// The gateway keeps such a result without a term, whatever <see cref="CacheDuration"/> says, until the limits of its memory
    /// push it out (<see cref="AthenaOptions.CacheMaxEntries"/>, <see cref="AthenaOptions.CacheMaxBytes"/>). Set only for a
    /// statement that may be kept: <see cref="AthenaOptions.SnapshotCache"/> is on or <see cref="CacheDuration"/> is not zero.
    /// </summary>
    public bool Immutable { get; init; }

    /// <summary>
    /// How long after <see cref="CacheDuration"/> an expired result is still served while a fresh one is fetched
    /// (<see cref="AthenaOptions.StaleWhileRevalidate"/>, PERF-12), already narrowed by what the client asked with <c>maxAge</c>.
    /// <c>null</c> and zero: an expired result is not served.
    /// </summary>
    public TimeSpan? StaleWhileRevalidate { get; init; }

    /// <summary>
    /// The statement is run to replace a result that was served expired: the cache of the gateway is not read for it, the result is
    /// stored when it is done (PERF-12).
    /// </summary>
    public bool Revalidating { get; init; }

    /// <summary>
    /// The tables the statement reads, without quotes and in lower case (<c>sales.orders</c>), for the invalidation of the cache
    /// by a table (PERF-11). Set for a statement that may be kept, like <see cref="Immutable"/>; <c>null</c> when they are not known,
    /// and then the statement is taken for one that reads every table.
    /// </summary>
    public IReadOnlyList<string>? Tables { get; init; }

    /// <summary>Where the rows are read from instead of <see cref="AthenaOptions.ResultReader"/>.</summary>
    public AthenaResultReader? ResultReader { get; init; }

    /// <summary>
    /// The comment (<c>/* athena-gateway ... */</c>) the runner writes in front of the SQL it sends, see
    /// <see cref="AthenaOptions.Attribution"/>; <c>null</c> for none. It is not part of <see cref="Sql"/>, so
    /// the cache and the merging of equal queries do not see it.
    /// </summary>
    public string? Attribution { get; init; }

    /// <summary>
    /// What makes a repeat of the request the same request (<see cref="IAthenaIdempotencyKeyProvider"/>). With it the
    /// <c>ClientRequestToken</c> of the start call is a hash of the key, the principal, the workgroup and the
    /// statement, so Athena hands the query that is already there back instead of starting another one.
    /// <c>null</c>: every start gets a token of its own.
    /// </summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>
    /// Where Athena stores the result instead of <see cref="AthenaOptions.OutputLocation"/>; the encryption and the
    /// owner of the bucket stay those of the options. Part of what makes a statement the same one for the cache of the
    /// gateway and for the idempotency token.
    /// </summary>
    public string? OutputLocation { get; init; }

    /// <summary>
    /// The tenant or user the statement runs for (<see cref="IAthenaPrincipalProvider"/>). Statements of
    /// different principals never share a run or a cached result, and each runs with the client of its principal.
    /// </summary>
    public string? Principal { get; init; }

    /// <summary>
    /// The main table of the statement, without quotes and in lower case (<c>sales.orders</c>), for the dimension
    /// <see cref="AthenaMetricDimensions.Table"/> of the metrics (OBS-05); <c>null</c> when the statement has none. It is not part of what
    /// makes statements the same for the cache, the merging of equal queries and the idempotency token.
    /// </summary>
    public string? Table { get; init; }

    /// <summary>The coordinates of the GraphQL field the statement was made for (<c>Query.orders</c>); a dimension of the metrics, like <see cref="Table"/>.</summary>
    public string? Field { get; init; }

    /// <summary>The name of the GraphQL operation the statement was made for; a dimension of the metrics, like <see cref="Table"/>.</summary>
    public string? Operation { get; init; }

    /// <summary>
    /// What the end of the query needs to judge it against the thresholds of the server (<see cref="AthenaOptions.SlowQueries"/>, OBS-08): the
    /// thresholds and the audit detail of the layers of its query, and where in the request it comes from. <c>null</c> for a statement that
    /// no executable of the gateway made: the global options judge it, and it has no field.
    /// </summary>
    internal AthenaQueryWatch? Watch { get; init; }

    public static implicit operator AthenaStatement(string sql) => new(sql, []);
}

/// <summary>
/// What Athena says about a column of a result.
/// </summary>
/// <param name="Name">The name of the column.</param>
/// <param name="Type">The Athena type: <c>varchar</c>, <c>bigint</c>, <c>decimal</c>, <c>timestamp</c>, <c>array</c>, ...</param>
/// <param name="Precision">The precision; for <c>decimal</c> the number of digits. Other types carry what Athena sends, often a maximum.</param>
/// <param name="Scale">The number of digits after the point of a <c>decimal</c>.</param>
/// <param name="Nullable">Whether the column may be <c>NULL</c>; <c>null</c> when Athena does not know.</param>
public sealed record AthenaColumnInfo(string Name, string? Type, int? Precision, int? Scale, bool? Nullable)
{
    /// <summary>The type for a message: <c>decimal(38,2)</c> for a decimal, the plain name for the rest.</summary>
    public string? Describe()
        => Type is null ? null
            : string.Equals(Type, "decimal", StringComparison.OrdinalIgnoreCase) && Precision is { } precision
                ? $"decimal({precision},{Scale ?? 0})"
                : Type;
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

    /// <summary>When the gateway stored the result it serves from its memory (<see cref="FromCache"/>).</summary>
    public DateTimeOffset? CachedAt { get; init; }

    /// <summary>
    /// The result is older than <see cref="AthenaStatement.CacheDuration"/> and was served in the window of
    /// <see cref="AthenaStatement.StaleWhileRevalidate"/> (PERF-12).
    /// </summary>
    public bool Stale { get; init; }

    /// <summary>
    /// The cache asks the caller to run the statement again with <see cref="AthenaStatement.Revalidating"/> set, outside of what the
    /// caller waits for: this stale result is the first one nobody is refreshing (PERF-12).
    /// </summary>
    public bool RefreshWanted { get; init; }

    /// <summary>
    /// The type Athena gave each column, in the order of <see cref="Columns"/>; <c>null</c> when the rows did not
    /// come from <c>GetQueryResults</c> (the CSV file of <see cref="AthenaResultReader.S3"/> has no types).
    /// </summary>
    public IReadOnlyList<AthenaColumnInfo>? ColumnInfo { get; init; }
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
    bool ReusedPreviousResult)
{
    /// <summary>The time Athena spent planning the query, partition lookup included; it is a part of <see cref="EngineExecutionTime"/>.</summary>
    public TimeSpan? QueryPlanningTime { get; init; }

    /// <summary>The time Athena spent finalizing and publishing the result after the engine finished.</summary>
    public TimeSpan? ServiceProcessingTime { get; init; }

    /// <summary>The time Athena spent preprocessing the query before it went to the engine.</summary>
    public TimeSpan? ServicePreProcessingTime { get; init; }

    /// <summary>The S3 location of the manifest of the files the query wrote or meant to write; a path, for the server only.</summary>
    public string? DataManifestLocation { get; init; }

    /// <summary>The number of DPUs Athena used to run the query.</summary>
    public int? DpuCount { get; init; }

    /// <summary>The engine version the query ran on (<c>EffectiveEngineVersion</c>).</summary>
    public string? EngineVersion { get; init; }

    /// <summary><c>DML</c>, <c>DDL</c> or <c>UTILITY</c>.</summary>
    public string? StatementType { get; init; }

    /// <summary>Where Athena stored the result in S3; a path, for the server only.</summary>
    public string? OutputLocation { get; init; }
}
