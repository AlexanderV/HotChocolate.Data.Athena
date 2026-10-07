namespace HotChocolate.Data.Athena;

/// <summary>
/// Settings of the Athena gateway.
/// </summary>
public sealed class AthenaOptions
{
    /// <summary>
    /// The default database (Glue schema) queries are executed in.
    /// </summary>
    public string? Database { get; set; }

    /// <summary>
    /// The data catalog, e.g. <c>AwsDataCatalog</c>. Athena uses its default when not set.
    /// </summary>
    public string? Catalog { get; set; }

    /// <summary>
    /// The workgroup queries are executed in.
    /// </summary>
    public string? WorkGroup { get; set; }

    /// <summary>
    /// The S3 location of the query results, e.g. <c>s3://my-athena-results/</c>.
    /// Can be omitted when the workgroup enforces its own result configuration.
    /// </summary>
    public string? OutputLocation { get; set; }

    /// <summary>
    /// The <c>LIMIT</c> that is applied when the GraphQL request does not ask for one.
    /// </summary>
    public int DefaultLimit { get; set; } = 100;

    /// <summary>
    /// The upper bound for <c>LIMIT</c>, bigger values are clamped.
    /// </summary>
    public int MaxLimit { get; set; } = 1000;

    /// <summary>
    /// Rejects queries against entities with <see cref="AthenaPartitionAttribute"/> columns
    /// that do not restrict any of them.
    /// </summary>
    public bool RequirePartitionFilter { get; set; } = true;

    /// <summary>
    /// Keeps results in the memory of the gateway for this long. Off by default.
    /// </summary>
    public TimeSpan? CacheDuration { get; set; }

    /// <summary>
    /// The number of results the gateway cache holds, the oldest are evicted.
    /// </summary>
    public int CacheMaxEntries { get; set; } = 1000;

    /// <summary>
    /// The bytes all Athena queries of one GraphQL request may scan. Once reached, further queries are refused.
    /// </summary>
    public long? MaxScannedBytesPerRequest { get; set; }

    /// <summary>
    /// Adds the statistics of the Athena queries to the <c>extensions</c> of the GraphQL response.
    /// </summary>
    public bool IncludeStatisticsInExtensions { get; set; }

    /// <summary>
    /// Sends the values of a query as execution parameters instead of literals in the SQL text.
    /// </summary>
    public bool UseExecutionParameters { get; set; }

    /// <summary>
    /// The number of queries that run in Athena at the same time, further queries wait in the gateway.
    /// </summary>
    public int MaxConcurrentQueries { get; set; } = 10;

    /// <summary>
    /// The number of queries that may wait for a free slot, further queries are refused right away.
    /// </summary>
    public int? MaxQueuedQueries { get; set; }

    /// <summary>
    /// The time a query may wait for a free slot before it is refused.
    /// </summary>
    public TimeSpan? QueueTimeout { get; set; }

    /// <summary>
    /// The number of Athena queries one GraphQL request may start.
    /// </summary>
    public int? MaxQueriesPerRequest { get; set; }

    /// <summary>
    /// Signs the cursors of keyset pagination (HMAC-SHA256) and binds them to the sort order and the filter.
    /// All instances of the gateway need the same key.
    /// </summary>
    public byte[]? CursorSigningKey { get; set; }

    /// <summary>
    /// How often a throttled API call or a query that failed with a retryable error is repeated.
    /// </summary>
    public int MaxRetries { get; set; } = 3;

    /// <summary>
    /// The delay before the first retry, it doubles with every further retry.
    /// </summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Lets Athena return the result of an identical query that is not older than this, without scanning data again.
    /// </summary>
    public TimeSpan? ResultReuseMaxAge { get; set; }

    /// <summary>
    /// The delay before the first status poll. It grows by factor 1.5 up to <see cref="MaxPollInterval"/>.
    /// </summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(250);

    public TimeSpan MaxPollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The time a query may run before it is stopped.
    /// </summary>
    public TimeSpan QueryTimeout { get; set; } = TimeSpan.FromMinutes(2);
}
