using HotChocolate.Data.Athena.Sql;

namespace HotChocolate.Data.Athena;

/// <summary>How Athena encrypts the results of the queries in S3.</summary>
public enum AthenaResultEncryption
{
    /// <summary>No setting of the query: the workgroup or the bucket decides.</summary>
    None = 0,

    /// <summary><c>SSE_S3</c>: server-side encryption with keys of S3.</summary>
    SseS3,

    /// <summary><c>SSE_KMS</c>: server-side encryption with a KMS key.</summary>
    SseKms,

    /// <summary><c>CSE_KMS</c>: client-side encryption with a KMS key.</summary>
    CseKms
}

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
    /// A location of results for each tenant or user, e.g. <c>s3://my-athena-results/{principal}/</c>: the principal of the
    /// request (<see cref="IAthenaPrincipalProvider"/>) is written in place of <c>{principal}</c>, as one safe segment
    /// of the key, so the results of different principals lie under different prefixes and a policy of the bucket can tell
    /// them apart. A request without a principal uses <see cref="OutputLocation"/>. Athena does not reuse results for the
    /// queries that go here (<see cref="ResultReuseMaxAge"/>): it would hand back a result of another prefix.
    /// A workgroup that enforces its configuration overrides this.
    /// </summary>
    public string? PrincipalOutputLocation { get; set; }

    /// <summary>
    /// How Athena encrypts the query results in S3. <see cref="AthenaResultEncryption.None"/> leaves it to the
    /// workgroup or the bucket. A workgroup that enforces its configuration overrides this.
    /// </summary>
    public AthenaResultEncryption ResultEncryption { get; set; }

    /// <summary>
    /// The KMS key (id, ARN or alias) for <see cref="AthenaResultEncryption.SseKms"/> and
    /// <see cref="AthenaResultEncryption.CseKms"/>; not allowed with the other values.
    /// </summary>
    public string? ResultKmsKey { get; set; }

    /// <summary>
    /// The id of the AWS account that has to own the bucket of <see cref="OutputLocation"/>: Athena fails the query
    /// when the bucket belongs to another account, so results cannot land in a bucket somebody else took over.
    /// </summary>
    public string? ResultExpectedBucketOwner { get; set; }

    /// <summary>
    /// Gives the owner of the bucket full control over the result objects (<c>BUCKET_OWNER_FULL_CONTROL</c>),
    /// for a bucket in another account than the one that runs the queries.
    /// </summary>
    public bool ResultBucketOwnerFullControl { get; set; }

    /// <summary>
    /// Where the rows of a finished query are read from, see <see cref="AthenaResultReader"/>. Can differ per entity
    /// and per field (<see cref="AthenaSettings.ResultReader"/>). Pages of a stored result
    /// (<see cref="IAthenaStoredResultRunner"/>, <see cref="IAthenaJobs"/>) are always read with <c>GetQueryResults</c>.
    /// </summary>
    public AthenaResultReader ResultReader { get; set; }

    /// <summary>
    /// Checks the workgroup when the host starts: its state, engine version, scan limit and result location.
    /// Off by default, the gateway does not call Athena before the first query.
    /// </summary>
    public AthenaWorkGroupCheckOptions WorkGroupCheck { get; set; } = new();

    /// <summary>
    /// The settings of the readiness check <c>AddAthenaReadiness</c> (OBS-11): how far a probe goes (<c>SELECT 1</c> in every workgroup the
    /// gateway uses, or only the state of the workgroups), how long its answer is kept so that frequent probes do not spend the quota of
    /// calls, and how long a check may take. Nothing happens until the check is added to the health checks of the application.
    /// </summary>
    public AthenaHealthOptions Health { get; set; } = new();

    /// <summary>
    /// The settings of single entities, by the name of the class (<c>Order</c>) or its full name. They come
    /// after <see cref="AthenaSettingsAttribute"/> on the class and before the settings of the field.
    /// </summary>
    public IDictionary<string, AthenaSettings> Entities { get; } = new Dictionary<string, AthenaSettings>(StringComparer.Ordinal);

    /// <summary>
    /// The settings of single fields, by the GraphQL type and field name: <c>Query.orders</c>. They come
    /// after <see cref="AthenaSettingsAttribute"/> on the resolver and before <c>.WithSettings(...)</c>.
    /// </summary>
    public IDictionary<string, AthenaSettings> Fields { get; } = new Dictionary<string, AthenaSettings>(StringComparer.Ordinal);

    /// <summary>
    /// The settings and the budget of operations the server knows, by the hash of the operation document
    /// (<c>IOperation.Hash</c>; the response says it with <see cref="IncludeStatisticsInExtensions"/>). A known operation has a
    /// known ceiling of cost. The settings come after those of the field, so the operation has the last word, and
    /// <c>.WithSettings(...)</c> in code still comes after them. A client cannot make up the hash of another document.
    /// </summary>
    public IDictionary<string, AthenaOperationSettings> Operations { get; } = new Dictionary<string, AthenaOperationSettings>(StringComparer.Ordinal);

    /// <summary>A copy for one query, which the layers of <see cref="AthenaSettings"/> are written into.</summary>
    internal AthenaOptions Clone()
    {
        var clone = (AthenaOptions)MemberwiseClone();

        clone.FilterOperators = new Dictionary<string, bool>(FilterOperators, StringComparer.Ordinal);

        clone.FilterLimits = new AthenaFilterLimits
        {
            MaxPredicates = FilterLimits.MaxPredicates,
            MaxDepth = FilterLimits.MaxDepth,
            MaxListSize = FilterLimits.MaxListSize,
            MaxPatternLength = FilterLimits.MaxPatternLength,
            MaxRelationFilters = FilterLimits.MaxRelationFilters
        };
        clone.Arguments = Arguments.Clone();
        clone.SlowQueries = SlowQueries.Clone();
        clone.PartitionScanEstimates = new Dictionary<string, long>(PartitionScanEstimates, StringComparer.OrdinalIgnoreCase);

        return clone;
    }

    /// <summary>
    /// The longest statement that is sent, in bytes of UTF-8. Athena accepts 262 144 bytes. A longer statement
    /// with a server-side <c>WhereIn</c> is split into several queries, any other one is rejected.
    /// </summary>
    public int MaxQueryLength { get; set; } = 262_144;

    /// <summary>
    /// Compares the entities registered with <c>AddAthenaTableCheck</c> with their tables when the host starts:
    /// missing columns, types that do not fit, partition keys. Off by default.
    /// </summary>
    public AthenaTableCheckOptions TableCheck { get; set; } = new();

    /// <summary>
    /// Compares these settings with those of Hot Chocolate (the timeout of a request, the page size of a field)
    /// when the executor of the schema is created. Needs <c>AddAthenaSettingsCheck()</c> on the schema builder.
    /// </summary>
    public AthenaSettingsCheckOptions SettingsCheck { get; set; } = new();

    /// <summary>
    /// What the generated SQL may read and call: by default only the table of its query, and any function.
    /// </summary>
    public AthenaSqlSourceOptions SqlSources { get; set; } = new();

    /// <summary>
    /// The <c>LIMIT</c> that is applied when the GraphQL request does not ask for one.
    /// </summary>
    public int DefaultLimit { get; set; } = 100;

    /// <summary>
    /// The upper bound for <c>LIMIT</c>; <see cref="TakeOverLimit"/> says what happens to a bigger <c>take</c>.
    /// </summary>
    public int MaxLimit { get; set; } = 1000;

    /// <summary>
    /// What happens to a <c>take</c>, <c>first</c> or <c>last</c> above <see cref="MaxLimit"/>: lowered to it
    /// (the default) or refused. <c>@athena(strict: true)</c> asks for a refusal in one operation.
    /// </summary>
    public AthenaLimitHandling TakeOverLimit { get; set; } = AthenaLimitHandling.Clamp;

    /// <summary>
    /// The upper bound for <c>OFFSET</c>: the engine reads the rows it skips, so a deep offset costs like
    /// reading the table. <see cref="SkipOverLimit"/> says what happens to a bigger <c>skip</c>; <c>null</c>
    /// lifts the limit. <c>.WithMaxOffset(...)</c> replaces it for a field.
    /// </summary>
    public int? MaxOffset { get; set; } = 10_000;

    /// <summary>
    /// What happens to a <c>skip</c> above <see cref="MaxOffset"/>: refused (the default) or lowered to it.
    /// A lowered <c>skip</c> returns other rows than the client asked for, without telling it.
    /// <c>@athena(strict: true)</c> asks for a refusal in one operation.
    /// </summary>
    public AthenaLimitHandling SkipOverLimit { get; set; } = AthenaLimitHandling.Refuse;

    /// <summary>
    /// The filter operators <c>neq</c> and <c>nin</c> also match the rows where the column has no value, like
    /// <c>neqOrNull</c> and <c>ninOrNull</c> do. By default they follow SQL: <c>&lt;&gt;</c> and <c>NOT IN</c> are never
    /// true for <c>NULL</c>. <c>neq: null</c> and a list with <c>null</c> still exclude the rows without a value.
    /// The filter is translated when the query is created, so <c>.WithSettings(...)</c> does not change it.
    /// </summary>
    public bool NegationMatchesNull { get; set; }

    /// <summary>
    /// Lets the relations declared with <c>[AthenaRelation(Join = true)]</c> be read by a join with their parent.
    /// With <c>false</c> every relation is read by a query of its own, whatever its declaration says: a switch for
    /// an operator who sees that the join of a table is too much for the engine. <c>true</c> by default.
    /// </summary>
    public bool JoinRelations { get; set; } = true;

    /// <summary>
    /// Reads the fields that return one row by its key (the field by key of <c>AddAthenaEntity</c>, <c>AthenaByKeyAsync</c>)
    /// with one query per request and shape of the field: the keys the fields ask for within <see cref="RelationBatchWindow"/>
    /// go into <c>WHERE key IN (...)</c> instead of a query each (HC-08). A single key is read as before. With <c>false</c>
    /// every such field has a query of its own. <c>true</c> by default.
    /// </summary>
    public bool BatchByKey { get; set; } = true;

    /// <summary>
    /// Every query of one GraphQL request reads an Iceberg table as it was at one moment, so that parents and their related rows,
    /// a page and its count agree even when the table is written during the request (SRC-17). The moment is the first
    /// query of the request, or the one the client names with <c>@athena(asOf: …)</c> within the limits of
    /// <see cref="AthenaArgumentPolicy.MinAsOf"/> and <see cref="AthenaArgumentPolicy.MaxAsOfAge"/>. For Iceberg tables only: set it
    /// for the entities that are, or globally when all are. <c>false</c> by default.
    /// </summary>
    public bool ConsistentRead { get; set; }

    /// <summary>
    /// The pages of one cursor are read from one version of an Iceberg table (MIX-06): the first page reads the snapshot that is
    /// current and puts its id into the cursors, the next pages read that snapshot (<c>FOR VERSION AS OF</c>), so rows written
    /// between two requests neither repeat nor go missing at the borders of the pages. It costs one more small query on the first
    /// page, applies to the cursor pages of entities and of aggregations, and needs <see cref="CursorSigningKey"/>: an id that
    /// the client could write itself would be a way to read older data than the policy of the entity allows. For Iceberg tables
    /// only: set it for the entities that are, or globally when all are. A query with a moment of its own (<c>asOf</c>,
    /// <c>asOfVersion</c>) keeps it. <c>false</c> by default.
    /// </summary>
    public bool SnapshotCursors { get; set; }

    /// <summary>
    /// Keeps the result of a query of an Iceberg table for as long as the table has the snapshot the query read: the query asks
    /// <c>"table$history"</c> for the current snapshot, reads the table <c>FOR VERSION AS OF</c> it, and the id is in the text
    /// of the statement, so it is in the key of the cache (see <see cref="CacheDuration"/>); the result is kept without a term
    /// until the limits of the cache push it out (<see cref="AthenaStatement.Immutable"/>). <see cref="CacheDuration"/> then
    /// says how old the answer to "which snapshot is the current one" may be: zero (the default) asks the history for every
    /// query, <c>10 s</c> at most once in ten seconds, and a write is seen after that. Several tables in one statement (a join,
    /// a filter by related rows) are not read at snapshots, and a query with a moment of its own (<c>asOf</c>, <c>asOfVersion</c>)
    /// keeps it. For Iceberg tables only. <c>false</c> by default.
    /// </summary>
    public bool SnapshotCache { get; set; }

    /// <summary>
    /// What the client may do with the arguments of <c>[UseAthenaArguments]</c>: which of them it may send, the
    /// default of those it leaves out and how far back or how small a sample it may ask for. Everything is allowed
    /// by default. <c>[AthenaSettings]</c> and the settings of an entity or of a field replace single values.
    /// </summary>
    public AthenaArgumentPolicy Arguments { get; set; } = new();

    /// <summary>
    /// The order of the rows when the client does not send <c>order</c>: properties of the entity separated by
    /// commas, each with <c>ASC</c> (the default) or <c>DESC</c>, e.g. <c>"Created DESC, Id"</c>. Set it for an
    /// entity or a field (<see cref="Entities"/>, <see cref="Fields"/>, <see cref="AthenaSettingsAttribute"/>);
    /// a global value has to name properties every entity has. An empty text removes the order of the layer before.
    /// </summary>
    public string? DefaultOrder { get; set; }

    /// <summary>
    /// The order of the rows the client cannot change, in the form of <see cref="DefaultOrder"/>: it comes first,
    /// and the <c>order</c> of the client only sorts the rows it leaves in a tie.
    /// </summary>
    public string? ForcedOrder { get; set; }

    /// <summary>
    /// Lets the client sort text without regard to case: the values <c>ASC_IGNORE_CASE</c>, <c>DESC_NULLS_FIRST_IGNORE_CASE</c>…
    /// of the sort enum of <c>AddAthenaSorting()</c> become <c>ORDER BY lower("column")</c> (FLT-20). <c>false</c> refuses them with
    /// <c>ATHENA_SORT_IGNORE_CASE_DISABLED</c>; the entity, the field, the operation and the user may switch it off or on again. The order
    /// of the server (<see cref="DefaultOrder"/>, <see cref="ForcedOrder"/>, <c>OrderBy(…, ignoreCase: true)</c>) is not bound by it.
    /// A server that no client may use it on is better left without the values in the schema: <c>AddAthenaSorting(ignoreCase: false)</c>.
    /// <c>true</c> by default.
    /// </summary>
    public bool SortIgnoreCase { get; set; } = true;

    /// <summary>
    /// Switches the operators of the filter on and off by their names in the schema (<c>matches</c>, <c>icontains</c>, <c>some</c>,
    /// <c>or</c>…): <c>false</c> refuses a filter that uses the operator with <c>ATHENA_FILTER_OPERATOR_DISABLED</c>. What is not
    /// named is on. The layers (entity, field, operation, user) may switch an operator off or on again. An operator that no
    /// client may use is better left out of the schema: <c>AddAthenaFiltering(disabledOperators: …)</c>.
    /// </summary>
    public IDictionary<string, bool> FilterOperators { get; private set; } = new Dictionary<string, bool>(StringComparer.Ordinal);

    /// <summary>
    /// The size of the <c>where</c> argument a client may send: conditions, nesting, lists and patterns.
    /// <c>[AthenaFilterLimits]</c> replaces them for a field.
    /// </summary>
    public AthenaFilterLimits FilterLimits { get; set; } = new();

    /// <summary>
    /// Rejects queries against entities with <see cref="AthenaPartitionAttribute"/> columns
    /// that do not restrict any of them.
    /// </summary>
    public bool RequirePartitionFilter { get; set; } = true;

    /// <summary>
    /// A query has to restrict every partition column of its table, not only one of them.
    /// A single column is required with <c>[AthenaPartition(Required = true)]</c>.
    /// </summary>
    public bool RequireAllPartitionFilters { get; set; }

    /// <summary>
    /// A range counts as a filter by a partition column only when it has both ends: <c>gt</c> alone still reads
    /// everything above. A single column is bounded with <c>[AthenaPartition(BoundedRange = true)]</c>.
    /// </summary>
    public bool RequireBoundedPartitionRanges { get; set; }

    /// <summary>
    /// Keeps results in the memory of the gateway for this long. Off by default.
    /// </summary>
    public TimeSpan? CacheDuration { get; set; }

    /// <summary>
    /// How long after <see cref="CacheDuration"/> the gateway still serves an expired result from its memory while a fresh one is
    /// fetched in the background (stale-while-revalidate, PERF-12). The first caller that finds an expired result takes it at once
    /// and starts the refresh; the callers that come while it runs take the expired result too; once it is done the result is fresh
    /// again. A result older than <see cref="CacheDuration"/> plus this is not served: the query runs and the caller waits. Off by
    /// default (<c>null</c> or zero); has no effect without <see cref="CacheDuration"/>. A client that sends <c>maxAge</c> (or
    /// <c>@athena(maxAge:)</c>) never gets a result older than that, however long this is.
    /// </summary>
    public TimeSpan? StaleWhileRevalidate { get; set; }

    /// <summary>
    /// How long the gateway waits for the refresh of an expired result (<see cref="StaleWhileRevalidate"/>) before it asks for it
    /// again: a refresh that failed or never started is no reason to serve the expired result for ever. 30 seconds by default.
    /// </summary>
    public TimeSpan RevalidationRetryAfter { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Functions whose result changes from one run to the next: a statement that calls one is neither kept in the
    /// gateway cache nor answered with a result Athena reuses, whatever <see cref="CacheDuration"/> and
    /// <see cref="ResultReuseMaxAge"/> say. Statements that run at the same time still share one run. Add your own
    /// functions; remove one to let its statements be cached anyway. Names in lower case, without a catalog.
    /// </summary>
    public ISet<string> NondeterministicFunctions { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "now", "current_date", "current_time", "current_timestamp", "localtime", "localtimestamp",
        "rand", "random", "uuid", "shuffle"
    };

    /// <summary>
    /// The number of results the gateway cache holds; the one used longest ago is evicted first.
    /// </summary>
    public int CacheMaxEntries { get; set; } = 1000;

    /// <summary>
    /// The memory the values of the results in the gateway cache may take, counted like
    /// <see cref="MaxResultBytes"/>; the result used longest ago is evicted first, a bigger result is not stored.
    /// <c>null</c> lifts the limit.
    /// </summary>
    public long? CacheMaxBytes { get; set; } = 256 * 1024 * 1024;

    /// <summary>
    /// The bytes all Athena queries of one GraphQL request may scan. Once reached, further queries are refused,
    /// and a running query is stopped when it has scanned what was left. 10 GB by default; <c>null</c> lifts
    /// the limit. It is not a hard ceiling: that is <c>BytesScannedCutoffPerQuery</c> of the workgroup.
    /// </summary>
    public long? MaxScannedBytesPerRequest { get; set; } = 10L * 1024 * 1024 * 1024;

    /// <summary>
    /// The bytes a principal (<see cref="IAthenaPrincipalProvider"/>) may have Athena scan per calendar day (UTC);
    /// requests without a principal share one counter. Once used up, the queries of the principal are refused
    /// until the next day, and a running query is stopped when it has scanned what was left. No quota by default.
    /// The counters are kept by <see cref="IAthenaQuotaStore"/>.
    /// </summary>
    public long? DailyScanQuota { get; set; }

    /// <summary>
    /// The bytes a principal may have Athena scan per calendar month (UTC), see <see cref="DailyScanQuota"/>.
    /// </summary>
    public long? MonthlyScanQuota { get; set; }

    /// <summary>
    /// Runs queries when the counters of the scan quota cannot be read (the cache is down). By default such
    /// queries are refused: a quota that is not checked limits nothing.
    /// </summary>
    public bool AllowQueriesWithoutQuotaStore { get; set; }

    /// <summary>
    /// The bytes one Athena query may scan. The gateway watches the statistics of the running query and stops
    /// it when it has scanned more; what was scanned until then is paid for. By default only what is left of
    /// <see cref="MaxScannedBytesPerRequest"/> limits a query.
    /// </summary>
    public long? MaxScannedBytesPerQuery { get; set; }

    /// <summary>
    /// The memory the values of one result may take, counted as .NET strings: two bytes per character. <c>LIMIT</c>
    /// bounds the rows but not the size of a value, and a few rows with large JSON or text can take the memory
    /// of the process. A bigger result is refused with <see cref="AthenaErrorCodes.ResultTooLarge"/> while its
    /// pages are read; the query has run and is paid for. <c>null</c> lifts the limit.
    /// </summary>
    public long? MaxResultBytes { get; set; } = 100 * 1024 * 1024;

    /// <summary>
    /// The bytes a query is expected to scan, which Athena tells only once it is running. A query holds this much
    /// of what is left of <see cref="MaxScannedBytesPerRequest"/> before it starts, so that queries running side by
    /// side do not each count on the same remainder: a query that does not fit waits until a running one has
    /// finished, and is refused when none is running. An estimate by the partitions a query narrows
    /// (<see cref="PartitionScanEstimates"/>) comes first. No estimate by default.
    /// </summary>
    public long? ScanEstimate { get; set; }

    /// <summary>
    /// The bytes a query scans for one value of a partition column, by the name of the column; it replaces
    /// <see cref="AthenaPartitionAttribute.ScanEstimatePerValue"/>, zero removes the estimate of the column.
    /// See <see cref="ScanEstimate"/>.
    /// </summary>
    public IDictionary<string, long> PartitionScanEstimates { get; private set; } = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// How long the keys of a relation are collected before its query is started: the query waits until
    /// no new parent has asked for this long. An Athena query costs seconds and money, a split batch costs both twice.
    /// 50 ms by default: under CPU load sibling resolvers arrive further apart than a shorter window.
    /// </summary>
    public TimeSpan RelationBatchWindow { get; set; } = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// How long the definition of a table that <see cref="IAthenaTableCatalog"/> read from the catalog is kept (HC-10): rows without a class
    /// of their own are read by it. 5 minutes by default; zero reads the table from the catalog every time.
    /// </summary>
    public TimeSpan CatalogCacheTime { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Writes the statements to logs and traces with their values. By default the values are replaced
    /// with <c>?</c>, because filter values may be personal data.
    /// </summary>
    public bool IncludeValuesInDiagnostics { get; set; }

    /// <summary>
    /// Labels the log lines the gateway writes while it runs a statement (the runner's, the cache's) with a log scope
    /// (<c>ILogger.BeginScope</c>, OBS-09): the name and the kind of the GraphQL operation, the field and its path, and the workgroup
    /// (<see cref="AthenaLogScopeKeys"/>). On by default: a scope adds no line and changes no message, it shows only in the logs of
    /// providers that print or forward scopes (the console with <c>IncludeScopes</c>, Serilog, OpenTelemetry), and costs nothing while
    /// the logger is off. Values that come from the client are cut at <see cref="AthenaLogScopeKeys.MaxValueLength"/> characters.
    /// The client cannot change it.
    /// </summary>
    public bool LogScopes { get; set; } = true;

    /// <summary>
    /// Puts the principal of the request (<c>AddAthenaPrincipal</c>) into the log scope too (<see cref="AthenaLogScopeKeys.Principal"/>).
    /// Off by default: a tenant or a user may be personal data, and the logs of the application go to more places than the audit does.
    /// Without <see cref="LogScopes"/> it does nothing.
    /// </summary>
    public bool LogScopePrincipal { get; set; }

    /// <summary>
    /// Puts what Athena said about a failure into the message of the GraphQL error and of the health check.
    /// Off by default: such texts name S3 paths, databases, tables and IAM principals. The client gets a
    /// general message, the code and the id of the query; the full text goes to the log and to
    /// <see cref="AthenaQueryException"/>, the exception of the error. Meant for development.
    /// </summary>
    public bool IncludeErrorDetails { get; set; }

    /// <summary>
    /// What the audit entry of a statement holds. Entries are written only when an <see cref="IAthenaAuditSink"/>
    /// is registered (<c>AddAthenaAudit</c>). <see cref="AthenaAuditDetail.Redacted"/> by default: the statement
    /// without its values, because filter values may be personal data.
    /// </summary>
    public AthenaAuditDetail AuditDetail { get; set; } = AthenaAuditDetail.Redacted;

    /// <summary>
    /// What happens when a sink cannot record an entry: the failure is logged and the response stays
    /// (<see cref="AthenaAuditFailureMode.Ignore"/>, the default), or the client gets no data
    /// (<see cref="AthenaAuditFailureMode.Fail"/>). The statement has run in either case, and has been paid for.
    /// </summary>
    public AthenaAuditFailureMode AuditFailureMode { get; set; }

    /// <summary>
    /// How long the gateway waits for a sink; a sink that does not answer in time has failed to record.
    /// 5 seconds by default; <see cref="Timeout.InfiniteTimeSpan"/> or zero waits as long as the sink takes.
    /// </summary>
    public TimeSpan AuditTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Adds the statistics of the Athena queries to the <c>extensions</c> of the GraphQL response of every request. Where the server
    /// has a rule that decides for each request (<c>AddAthenaStatistics(request =&gt; ...)</c>, OBS-12), the rule replaces this flag.
    /// </summary>
    public bool IncludeStatisticsInExtensions { get; set; }

    /// <summary>
    /// What happens when a column returns <c>NULL</c> for a property that does not accept it.
    /// <c>[AthenaColumn(NullHandling = ...)]</c> overrides it for a column.
    /// </summary>
    public AthenaNullHandling NullHandling { get; set; }

    /// <summary>
    /// What happens when a value cannot be converted to the type of its property.
    /// <c>[AthenaColumn(InvalidValueHandling = ...)]</c> overrides it for a column.
    /// </summary>
    public AthenaInvalidValueHandling InvalidValueHandling { get; set; }

    /// <summary>
    /// What happens to <c>NaN</c> and <c>±Infinity</c>, which the GraphQL type <c>Float</c> cannot carry.
    /// <c>[AthenaColumn(NonFiniteNumberHandling = ...)]</c> overrides it for a column.
    /// </summary>
    public AthenaNonFiniteHandling NonFiniteNumberHandling { get; set; }

    /// <summary>
    /// A <c>timestamp</c> without a zone is read into a <see cref="DateTime"/> as the wall clock it is, <see cref="DateTimeKind.Unspecified"/>
    /// (TYPE-07), not as a moment of UTC. Set by <c>AddAthenaLocalDateTime()</c>, which also gives the schema the scalar
    /// <c>LocalDateTime</c>. A value with a zone (<c>timestamp with time zone</c>) is still turned into UTC.
    /// </summary>
    public bool LocalTimestamps { get; set; }

    /// <summary>
    /// Sends the values of a query as execution parameters instead of literals in the SQL text.
    /// </summary>
    public bool UseExecutionParameters { get; set; }

    /// <summary>
    /// With <see cref="UseExecutionParameters"/>, sends dates and times as parameters too:
    /// <c>DATE '2024-01-15'</c> becomes <c>CAST(? AS DATE)</c> with the value <c>'2024-01-15'</c>; the same for
    /// <c>TIMESTAMP</c> (with or without a time zone) and <c>TIME</c>. Off by default: Athena has not been
    /// asked whether it still prunes partitions by such a condition. Without <see cref="UseExecutionParameters"/> it does nothing.
    /// </summary>
    public bool ParameterizeTypedLiterals { get; set; }

    /// <summary>
    /// What a comment in front of the SQL tells Athena about who asked (<see cref="AthenaAttribution"/>), for the
    /// history of queries and CloudTrail. <see cref="AthenaAttribution.None"/> by default. The parts that differ for
    /// every user or request (<see cref="AthenaAttribution.User"/>, <see cref="AthenaAttribution.TraceId"/>) end the
    /// reuse of results by Athena. Can differ per entity and per field (<see cref="AthenaSettings.Attribution"/>).
    /// </summary>
    public AthenaAttribution Attribution { get; set; }

    /// <summary>The name of the application for <see cref="AthenaAttribution.Application"/>.</summary>
    public string? AttributionApplication { get; set; }

    /// <summary>
    /// The limits the gateway puts on its own calls to the Athena API, a token bucket for each kind of call (start,
    /// state, results, the rest), see <see cref="AthenaApiRateLimits"/>. Nothing is limited by default.
    /// </summary>
    public AthenaApiRateLimits ApiRateLimits { get; set; } = new();

    /// <summary>
    /// The named queries of Athena (saved queries) the gateway may run (API-27), by the name the server gives them in its code: what
    /// <c>AddAthenaNamedQuery</c> declares. Empty by default: the gateway reads no named query that is not declared here, and
    /// never lists what the account has. Each one says which named query it is (<see cref="AthenaNamedQueryOptions.Name"/> or
    /// <see cref="AthenaNamedQueryOptions.Id"/>), what its text may read and which text is approved.
    /// </summary>
    public IDictionary<string, AthenaNamedQueryOptions> NamedQueries { get; } = new Dictionary<string, AthenaNamedQueryOptions>(StringComparer.Ordinal);

    /// <summary>
    /// How long the text of a named query that was read stays in the memory of the gateway before Athena is asked again (API-27):
    /// whoever may edit the named query changes what the gateway runs within this time. Five minutes by default; zero asks
    /// for every query. A named query can say another time (<see cref="AthenaNamedQueryOptions.CacheTime"/>).
    /// </summary>
    public TimeSpan NamedQueryCacheTime { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The most rows <c>totalCount</c> counts: the count reads one row more than this and stops, and a result
    /// above it is reported as this number with <c>totalCountCapped: true</c>, "more than N". <c>null</c>, the default,
    /// counts every row, which on a big table scans all of it. Can differ per entity and per field
    /// (<see cref="AthenaSettings.MaxTotalCount"/>).
    /// </summary>
    public int? MaxTotalCount { get; set; }

    /// <summary>
    /// The price of a terabyte scanned, in <see cref="PriceCurrency"/>: with it the <c>extensions</c> of the response
    /// (<see cref="IncludeStatisticsInExtensions"/>) say what the request cost, in total and for every field.
    /// <c>null</c>, the default, shows no money: the price depends on the region and the agreement of the account, so
    /// the gateway has none of its own. The estimate counts the bytes scanned, rounded up to a megabyte, with
    /// <see cref="MinBilledBytesPerQuery"/>; it is not the bill.
    /// </summary>
    public decimal? PricePerTerabyte { get; set; }

    /// <summary>
    /// The thresholds from which a query is reported as slow or expensive (OBS-08): a log entry in the category
    /// <see cref="AthenaSlowQueryLog.Category"/>, the event <see cref="IAthenaDiagnosticEventListener.SlowQuery"/> and a count in
    /// <c>athena.queries.slow</c>. Nothing is reported by default. The settings of an entity or of a field
    /// (<see cref="AthenaSettings.SlowQueries"/>) replace single values; the client has no say in it.
    /// </summary>
    public AthenaSlowQueryOptions SlowQueries { get; set; } = new();

    /// <summary>The currency of <see cref="PricePerTerabyte"/>, for the response only.</summary>
    public string PriceCurrency { get; set; } = "USD";

    /// <summary>
    /// The least a query that ran in Athena is billed for, 10 MB: a query that scans less is billed for this many bytes.
    /// A result that Athena reused and one from the memory of the gateway cost nothing. 0 lifts it.
    /// </summary>
    public long MinBilledBytesPerQuery { get; set; } = 10 * 1_048_576;

    /// <summary>
    /// Reads the page of an offset-paged field (<c>items</c>) and its <c>totalCount</c> in one statement, with
    /// <c>count(*) OVER ()</c> among the selected values, instead of starting a second statement for the count.
    /// One start instead of two, but the window reads every row the filter leaves, with all the selected columns,
    /// where the count alone reads none: worth it for small results, expensive for big ones. Does not apply with
    /// <see cref="MaxTotalCount"/>, to <c>distinct</c> rows, to the pages of a connection, or to a query with a
    /// server-side <c>WhereIn</c>. Off by default; can differ per entity and per field
    /// (<see cref="AthenaSettings.TotalCountWithPage"/>).
    /// </summary>
    public bool TotalCountWithPage { get; set; }

    /// <summary>
    /// Whether a <c>totalCount</c> that the client asks for with <c>@defer</c> is counted after the page is returned (GQL-11),
    /// in a schema with <c>AddAthenaDefer()</c>. <c>false</c> counts with the page as without <c>@defer</c>: the response still
    /// comes in parts, but the first one waits for the count. On by default; can differ per entity and per field
    /// (<see cref="AthenaSettings.DeferTotalCount"/>).
    /// </summary>
    public bool DeferTotalCount { get; set; } = true;

    /// <summary>
    /// Whether the registered default filters (<c>AddAthenaDefaultFilter</c>) are added to the queries of a field (GQL-13).
    /// On by default; can differ per entity and per field (<see cref="AthenaSettings.DefaultFilters"/>). It does not concern
    /// <c>.WhereByDefault(...)</c> of a resolver.
    /// </summary>
    public bool DefaultFilters { get; set; } = true;

    /// <summary>
    /// The number of queries that run in Athena at the same time, further queries wait in the gateway.
    /// </summary>
    public int MaxConcurrentQueries { get; set; } = 10;

    /// <summary>
    /// The number of queries that may wait for a free slot, further queries are refused right away.
    /// 100 by default; <c>null</c> lets the queue grow without a limit.
    /// </summary>
    public int? MaxQueuedQueries { get; set; } = 100;

    /// <summary>
    /// The queries one principal (<see cref="IAthenaPrincipalProvider"/>) may run at the same time out of
    /// <see cref="MaxConcurrentQueries"/>; statements without a principal count as one principal. Not limited by
    /// default. Whatever the limit, the principals with waiting queries take the free places in turn.
    /// </summary>
    public int? MaxConcurrentQueriesPerPrincipal { get; set; }

    /// <summary>
    /// The number of queries a principal may run at the same time instead of
    /// <see cref="MaxConcurrentQueriesPerPrincipal"/>, by its name: a bigger share for a tenant on a bigger plan.
    /// </summary>
    public IDictionary<string, int> PrincipalConcurrency { get; } = new Dictionary<string, int>(StringComparer.Ordinal);

    /// <summary>
    /// The classes of queries in the queue of the gateway (PERF-14), by name: a workgroup, a place in the queue and a cap for each.
    /// Empty (the default): there are no classes and the queue is what <see cref="MaxConcurrentQueriesPerPrincipal"/> makes it.
    /// A name is a name of the schema too (letters, digits and <c>_</c>); the case does not matter.
    /// </summary>
    public IDictionary<string, AthenaPriorityClass> PriorityClasses { get; } = new Dictionary<string, AthenaPriorityClass>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The class of the queries that no layer gives another (<see cref="AthenaSettings.Priority"/>): a name from <see cref="PriorityClasses"/>;
    /// <c>null</c> for none, which stands where rank 0 does.
    /// </summary>
    public string? Priority { get; set; }

    /// <summary>
    /// The time a query may wait for a free slot before it is refused. 30 seconds by default;
    /// <c>null</c> lets it wait until its request is cancelled.
    /// </summary>
    public TimeSpan? QueueTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The number of Athena queries one GraphQL request may start: aliases, relations, counts and the parts
    /// of a split statement all count. 20 by default; <c>null</c> lifts the limit.
    /// </summary>
    public int? MaxQueriesPerRequest { get; set; } = 20;

    /// <summary>
    /// Signs the cursors of keyset pagination (HMAC-SHA256) and binds them to the sort order and the filter.
    /// All instances of the gateway need the same key.
    /// </summary>
    public byte[]? CursorSigningKey { get; set; }

    /// <summary>
    /// The keys that were <see cref="CursorSigningKey"/> before: they verify (and decrypt) the cursors and handles they
    /// issued, they never sign. To replace the key, put the new one in <see cref="CursorSigningKey"/> and the old one here;
    /// remove the old one when the cursors it issued are no longer wanted. Needs <see cref="CursorSigningKey"/>.
    /// </summary>
    public IList<byte[]> PreviousCursorSigningKeys { get; } = [];

    /// <summary>
    /// Hides the values of the sort columns in the cursors the gateway issues (AES-256-GCM with a key derived from
    /// <see cref="CursorSigningKey"/>); the signature is not needed then, the encryption authenticates the cursor as well.
    /// The cursors that were issued before are accepted whatever this says. Needs <see cref="CursorSigningKey"/>.
    /// </summary>
    public bool EncryptCursors { get; set; }

    /// <summary>The keys of the cursors, <c>null</c> without <see cref="CursorSigningKey"/>.</summary>
    internal AthenaCursorKeys? CursorKeys
        => CursorSigningKey is { } key ? new AthenaCursorKeys(key, PreviousCursorSigningKeys, EncryptCursors) : null;

    /// <summary>
    /// The most rows a query keeps in Athena for stored-result paging (<c>ToStoredResultConnectionAsync</c>):
    /// the <c>LIMIT</c> of the query that is run once. Pages end there.
    /// </summary>
    public int StoredResultMaxRows { get; set; } = 10_000;

    /// <summary>
    /// How long the pages of a stored result may be read after its query ran; later cursors are rejected.
    /// The rows are as old as the query, and so are the access rules they were read with.
    /// <c>null</c> lifts the limit.
    /// </summary>
    public TimeSpan? StoredResultLifetime { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How often a throttled API call or a query that failed with a retryable error is repeated.
    /// </summary>
    public int MaxRetries { get; set; } = 3;

    /// <summary>
    /// The delay before the first retry, it doubles with every further retry.
    /// </summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// How much of a pause before a retry and before a status poll is left to chance (PERF-04), from <c>0</c> to <c>1</c>: the
    /// pause is its length times a random number between <c>1 - Jitter</c> and <c>1</c>, never longer. Queries that fail together
    /// (a throttled burst, a hiccup of the service) then do not retry together. <c>0</c> keeps the pauses exactly as
    /// <see cref="RetryDelay"/> and <see cref="PollInterval"/> say; <c>1</c> is the full jitter of Amazon (anything from nothing to
    /// the whole pause). 0.25 by default.
    /// </summary>
    public double Jitter { get; set; } = 0.25;

    /// <summary>
    /// What the metrics of the gateway are told apart by besides their own tags (OBS-05): the workgroup, the table, the GraphQL field,
    /// the name of the operation and the tenant. <see cref="AthenaMetricDimensions.None"/>, the default, leaves the metrics as they are. Every
    /// dimension is a new tag on <c>athena.queries</c>, <c>athena.data_scanned</c>, <c>athena.query.duration</c>, <c>athena.query.failures</c>,
    /// <c>athena.queue.duration</c>, <c>athena.query.retries</c>, <c>athena.polls</c>, <c>athena.result.rows</c>, <c>athena.result.bytes</c> and the
    /// cache metrics, and multiplies the number of series by the number of its values: <see cref="MetricDimensionLimit"/> keeps it in
    /// check. Warning: the operation name is chosen by the client, so switch it on only where operations are persisted or the clients are
    /// trusted; the first names that arrive take the places, the rest become <c>(other)</c>.
    /// </summary>
    public AthenaMetricDimensions MetricDimensions { get; set; } = AthenaMetricDimensions.None;

    /// <summary>
    /// How many different values one dimension of <see cref="MetricDimensions"/> may have (OBS-05). The first values that come get their
    /// own tag value, the next ones are counted as <c>(other)</c> until the process restarts. 100 by default.
    /// </summary>
    public int MetricDimensionLimit { get; set; } = 100;

    /// <summary>
    /// The retries of the AWS SDK inside the Athena client (API-32), next to <see cref="MaxRetries"/>: the SDK retries a call before the
    /// gateway sees a failure, so a throttled call is the SDK's attempts times the gateway's. Nothing is set by default, the SDK does what it
    /// does on its own; <c>SdkRetries.MaxErrorRetry = 0</c> leaves every retry to the gateway or to the call policy (<see cref="IAthenaCallPolicy"/>).
    /// It is put into the client the gateway creates itself; a client of the application takes it with <see cref="AthenaSdkRetryOptions.ApplyTo"/>.
    /// </summary>
    public AthenaSdkRetryOptions SdkRetries { get; set; } = new();

    /// <summary>
    /// Stops sending queries to Athena after it failed several times in a row (PERF-05): new queries are then refused at once
    /// with <see cref="AthenaErrorCodes.CircuitOpen"/>, without waiting for a failure of their own, until a query that is let
    /// through after the break finds Athena answering again. <c>null</c>, the default, has no circuit breaker.
    /// </summary>
    public AthenaCircuitBreakerOptions? CircuitBreaker { get; set; }

    /// <summary>
    /// The settings of the cache that the instances of the gateway share (PERF-07). It works once an
    /// <see cref="IAthenaResultStore"/> is registered (<c>AddAthenaDistributedCache</c>) and, as the cache of the memory,
    /// only for statements that are cached at all (<see cref="CacheDuration"/>).
    /// </summary>
    public AthenaDistributedCacheOptions DistributedCache { get; set; } = new();

    /// <summary>
    /// The settings of the index that tells the instances of the gateway which query in Athena holds the result of a statement
    /// (PERF-08). It works once an <see cref="IAthenaExecutionIndex"/> is registered (<c>AddAthenaExecutionIndex</c>) and, as the
    /// cache of the memory, only for statements that are cached at all (<see cref="CacheDuration"/>).
    /// </summary>
    public AthenaExecutionIndexOptions ExecutionIndex { get; set; } = new();

    /// <summary>
    /// The settings of the marks that tell the shared layers of the cache (<see cref="DistributedCache"/>, <see cref="ExecutionIndex"/>)
    /// which results are out of date after <see cref="IAthenaCacheInvalidator"/> was called (PERF-11). They are used once one of
    /// those layers is registered.
    /// </summary>
    public AthenaCacheInvalidationOptions Invalidation { get; set; } = new();

    /// <summary>
    /// Lets Athena return the result of an identical query that is not older than this, without scanning data again.
    /// </summary>
    public TimeSpan? ResultReuseMaxAge { get; set; }

    /// <summary>
    /// Lets Athena reuse results for statements that run with the client of a principal
    /// (<see cref="IAthenaClientFactory"/>) too. Off by default: Athena looks for the earlier result in the
    /// workgroup, whoever ran the query. Turn it on when every principal has a workgroup of its own.
    /// </summary>
    public bool ResultReuseForPrincipals { get; set; }

    /// <summary>
    /// The number of clients of principals the gateway keeps (<see cref="IAthenaClientFactory"/>); the client that
    /// was idle longest is disposed first, a client that is in use stays.
    /// </summary>
    public int MaxPrincipalClients { get; set; } = 100;

    /// <summary>
    /// After this time a principal gets a new client, for credentials that do not renew themselves.
    /// By default a client is kept as long as there is room for it.
    /// </summary>
    public TimeSpan? PrincipalClientLifetime { get; set; }

    /// <summary>
    /// The delay before the first status poll. It grows by factor 1.5 up to <see cref="MaxPollInterval"/>.
    /// </summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(250);

    public TimeSpan MaxPollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Asks for the state of the waiting queries with one <c>BatchGetQueryExecution</c> call (up to 50 queries)
    /// instead of one <c>GetQueryExecution</c> call each, which spares the API quota under load. Off by default:
    /// the role of the gateway needs the <c>athena:BatchGetQueryExecution</c> permission, and a lone query
    /// waits <see cref="StatusPollBatchWindow"/> longer for its answer. Queries of one principal client share a call.
    /// </summary>
    public bool BatchStatusPolling { get; set; }

    /// <summary>
    /// How long the first poll waits for others before the call is made (<see cref="BatchStatusPolling"/>).
    /// </summary>
    public TimeSpan StatusPollBatchWindow { get; set; } = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// The time a query may run before it is stopped.
    /// </summary>
    public TimeSpan QueryTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The time a statement may take altogether: waiting for a free slot, throttled calls, restarts after
    /// retryable failures, running in Athena and reading the result. <see cref="QueryTimeout"/> limits a single
    /// run in Athena only. Not limited by default; <c>.WithTimeout(...)</c> narrows it for a field.
    /// </summary>
    public TimeSpan? TotalTimeout { get; set; }
}

/// <summary>
/// The settings of the circuit breaker of the gateway (<see cref="AthenaOptions.CircuitBreaker"/>, PERF-05).
/// </summary>
public sealed class AthenaCircuitBreakerOptions
{
    /// <summary>
    /// How many queries in a row have to fail because Athena is down (it is throttling beyond the retries, answers with an error
    /// of its service, or cannot be reached) before the circuit opens. A query that Athena answered, even with an error of the
    /// query itself, starts the count again.
    /// </summary>
    public int FailureThreshold { get; set; } = 5;

    /// <summary>
    /// How long new queries are refused once the circuit has opened; then one query is let through to try Athena again.
    /// </summary>
    public TimeSpan BreakDuration { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// The settings of the cache of results that the instances of the gateway share (<see cref="AthenaOptions.DistributedCache"/>, PERF-07).
/// </summary>
public sealed class AthenaDistributedCacheOptions
{
    /// <summary>
    /// The most memory the values of a result may take to be shared (counted as <see cref="AthenaOptions.MaxResultBytes"/>);
    /// a bigger one stays in the memory of the instance that ran the query. <c>null</c> lifts the limit.
    /// </summary>
    public long? MaxBytes { get; set; } = 4 * 1024 * 1024;

    /// <summary>
    /// How long a call to the store may take: a store that does not answer in time is a miss when reading, and a result that
    /// is not written when writing; the query is never held longer. <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> lifts the limit.
    /// </summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>The prefix of every key the gateway writes, so that it does not meet the keys of the application.</summary>
    public string KeyPrefix { get; set; } = "athena:result:";

    /// <summary>
    /// How long the store keeps a result that cannot change (<see cref="AthenaStatement.Immutable"/>): the memory of the
    /// instance keeps it without a term, a store should not.
    /// </summary>
    public TimeSpan ImmutableLifetime { get; set; } = TimeSpan.FromDays(1);
}

/// <summary>
/// The settings of the index of executions (<see cref="AthenaOptions.ExecutionIndex"/>, PERF-08).
/// </summary>
public sealed class AthenaExecutionIndexOptions
{
    /// <summary>
    /// How long a call to the index may take: an index that does not answer in time is a miss when reading, and a query that is
    /// not remembered when writing. <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> lifts the limit.
    /// </summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>The prefix of every key the gateway writes, so that it does not meet the keys of the application.</summary>
    public string KeyPrefix { get; set; } = "athena:execution:";

    /// <summary>
    /// How long the index remembers the query of a result that cannot change (<see cref="AthenaStatement.Immutable"/>).
    /// Athena keeps the files of a result as long as the lifecycle rules of the bucket allow: a result that is gone is read again.
    /// </summary>
    public TimeSpan ImmutableLifetime { get; set; } = TimeSpan.FromDays(1);
}

/// <summary>
/// The settings of the marks of the invalidation of the shared cache (<see cref="AthenaOptions.Invalidation"/>, PERF-11).
/// </summary>
public sealed class AthenaCacheInvalidationOptions
{
    /// <summary>
    /// How long a call that reads or writes a mark may take. A mark that cannot be read in time makes the result that is
    /// being read a miss (a result that may be out of date is not served); a mark that cannot be written fails the invalidation.
    /// <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> lifts the limit.
    /// </summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>The prefix of every key the gateway writes, so that it does not meet the keys of the application.</summary>
    public string KeyPrefix { get; set; } = "athena:invalidated:";

    /// <summary>
    /// How long the mark of a table is kept. A result older than the mark is out of date, and no result of a table stays in the
    /// shared cache longer than <see cref="AthenaOptions.CacheDuration"/>, so a mark has to live at least as long as the longest
    /// duration a result is kept for. The mark of <c>Clear</c> does not expire.
    /// </summary>
    public TimeSpan MarkLifetime { get; set; } = TimeSpan.FromDays(1);
}
