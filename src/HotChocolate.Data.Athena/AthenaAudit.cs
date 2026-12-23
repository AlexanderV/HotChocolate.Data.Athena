using System.Security.Claims;
using HotChocolate.Resolvers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HotChocolate.Data.Athena;

/// <summary>
/// How much of a statement the audit entry holds, see <see cref="AthenaOptions.AuditDetail"/>.
/// </summary>
public enum AthenaAuditDetail
{
    /// <summary>No entry is written.</summary>
    Off = 0,

    /// <summary>Who, what and how much, without the text of the statement.</summary>
    Basic = 1,

    /// <summary>The statement with its values replaced by <c>?</c>: filter values may be personal data.</summary>
    Redacted = 2,

    /// <summary>The statement as it was sent, with its execution parameters.</summary>
    Full = 3
}

/// <summary>
/// What happens to a query when an <see cref="IAthenaAuditSink"/> cannot record its entry.
/// </summary>
public enum AthenaAuditFailureMode
{
    /// <summary>The failure is logged and the response is not changed.</summary>
    Ignore = 0,

    /// <summary>The client gets <see cref="AthenaErrorCodes.AuditFailed"/> and no data.</summary>
    Fail = 1
}

/// <summary>How a statement ended.</summary>
public enum AthenaAuditOutcome
{
    /// <summary>The statement ran and its result was handed over.</summary>
    Succeeded = 0,

    /// <summary>The statement was started and ended with an error: Athena, the queue, a time limit.</summary>
    Failed = 1,

    /// <summary>
    /// The gateway did not start the statement: the budget of the request or the scan quota refused it, or a check
    /// refused the query before its statement was made — the rights to a column, the partition check, the final
    /// stage of the server, the limits of a filter or of an argument, a cursor. Such an entry has no statement.
    /// </summary>
    Refused = 2,

    /// <summary>The caller gave up on the statement.</summary>
    Cancelled = 3
}

/// <summary>What an audit entry is about.</summary>
public enum AthenaAuditKind
{
    /// <summary>A statement run in Athena (or answered from the cache of the gateway).</summary>
    Statement = 0,

    /// <summary>
    /// A call that read rows of a result Athena keeps (<c>ToStoredResultConnectionAsync</c>, <c>StreamAsync</c>): the rows a client
    /// gets page by page. The statement that made the result has an entry of its own, once.
    /// </summary>
    ResultPage = 1
}

/// <summary>
/// Receives the audit entries of the Athena statements and of the queries refused before they had one, see
/// <c>AddAthenaAudit</c>. It is called in the flow of the response: a slow sink slows the query down, so a sink
/// that writes to a store queues the entry.
/// </summary>
public interface IAthenaAuditSink
{
    /// <summary>
    /// Records <paramref name="entry"/>. An exception, or no answer within <see cref="AthenaOptions.AuditTimeout"/>,
    /// counts as a failure to record, see <see cref="AthenaOptions.AuditFailureMode"/>.
    /// </summary>
    ValueTask WriteAsync(AthenaAuditEntry entry, CancellationToken cancellationToken);
}

/// <summary>
/// Who ran which Athena statement, what it cost and what it returned.
/// </summary>
public sealed record AthenaAuditEntry
{
    /// <summary>When the gateway took the statement on, UTC.</summary>
    public DateTimeOffset Timestamp { get; init; }

    /// <summary>How long the statement took in the gateway: the queue, retries and reading the result included.</summary>
    public TimeSpan Elapsed { get; init; }

    public AthenaAuditOutcome Outcome { get; init; }

    /// <summary>The code of the error (<see cref="AthenaErrorCodes"/>) when the statement did not succeed and the error has one.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>
    /// The message of the error, as the client got it: for a refusal it names the column, the partition or the
    /// limit; the details of an Athena error are in it only with <see cref="AthenaOptions.IncludeErrorDetails"/>.
    /// </summary>
    public string? Message { get; init; }

    /// <summary>The tenant or user of <c>AddAthenaPrincipal</c>, <c>null</c> for nobody in particular.</summary>
    public string? Principal { get; init; }

    /// <summary>The <see cref="ClaimsPrincipal"/> of the request, when the request has one (ASP.NET Core). <c>null</c> for a factory query.</summary>
    public ClaimsPrincipal? User { get; init; }

    /// <summary>The name of the operation, <c>null</c> for an anonymous one. Chosen by the client.</summary>
    public string? Operation { get; init; }

    /// <summary><c>query</c>, <c>mutation</c> or <c>subscription</c>.</summary>
    public string? OperationType { get; init; }

    /// <summary>The coordinates of the field: <c>Query.orders</c>. <c>null</c> for a factory query.</summary>
    public string? Field { get; init; }

    /// <summary>The response names from the root down to the field, without indexes: <c>orders.items</c>.</summary>
    public string? Path { get; init; }

    /// <summary>The trace the statement belongs to, to find the span of <see cref="AthenaDiagnostics"/>.</summary>
    public string? TraceId { get; init; }

    /// <summary>The table the statement reads as it stands in the SQL: <c>"events"</c>, <c>"analytics"."events"</c>.</summary>
    public string? Table { get; init; }

    public string? WorkGroup { get; init; }

    /// <summary>The class of the statement in the queue of the gateway (PERF-14), <c>null</c> for none.</summary>
    public string? Priority { get; init; }

    /// <summary>The id of the query in Athena. For a result of the cache of the gateway, the id of the run that made it.</summary>
    public string? QueryExecutionId { get; init; }

    /// <summary>
    /// The bytes the statement scanned; zero for a result of the cache of the gateway and for a result Athena reused.
    /// Requests that share one run (single-flight) each have an entry with the same id and the same bytes.
    /// </summary>
    public long DataScannedInBytes { get; init; }

    public bool FromCache { get; init; }

    /// <summary>
    /// The statement refreshes an expired result that was served in the window of <see cref="AthenaOptions.StaleWhileRevalidate"/>:
    /// it was not asked for by the client but by the cache, on behalf of the request that got the expired result (PERF-12).
    /// </summary>
    public bool Revalidation { get; init; }

    /// <summary>
    /// The request was run by the cache warmer (<see cref="IAthenaCacheWarmer"/>), not by a client (PERF-13). When the warmer refreshes
    /// results the statements are also <see cref="Revalidation"/>.
    /// </summary>
    public bool Warmup { get; init; }

    public bool ReusedPreviousResult { get; init; }

    /// <summary>The rows handed over; <c>null</c> when there is no result: a failure, or a stored result whose rows are read later.</summary>
    public int? Rows { get; init; }

    /// <summary>The columns of the result.</summary>
    public IReadOnlyList<string> Columns { get; init; } = [];

    /// <summary>
    /// What Athena says about the query, all of it: times, engine version, DPUs, the S3 location of the result.
    /// <c>null</c> for a statement the cache answered or that failed before it ran.
    /// </summary>
    public AthenaQueryStatistics? Statistics { get; init; }

    /// <summary>Whether this is a statement or a read of the pages of a stored result.</summary>
    public AthenaAuditKind Kind { get; init; }

    private static readonly Lazy<string?> s_none = new(() => null);

    private Lazy<string?> _sql = s_none;

    /// <summary>
    /// The statement, as <see cref="AthenaAuditDetail"/> allows. A statement with its values replaced is made when
    /// this is first read: redacting a long statement means parsing it, so a sink that does not read it (or reads
    /// it after it has queued the entry) does not slow the query down.
    /// </summary>
    public string? Sql
    {
        get => _sql.Value;
        init => _sql = new Lazy<string?>(value);
    }

    /// <summary>The statement is made on demand, see <see cref="Sql"/>.</summary>
    internal Func<string?> SqlFactory
    {
        init => _sql = new Lazy<string?>(value);
    }

    /// <summary>The statement has been made already.</summary>
    internal bool IsSqlMade => _sql.IsValueCreated;

    /// <summary>The execution parameters of the statement, with <see cref="AthenaAuditDetail.Full"/>.</summary>
    public IReadOnlyList<string> Parameters { get; init; } = [];
}

/// <summary>
/// Where in the GraphQL request a query came from. Copied out of the resolver context when the query is
/// created: the context is reused for other requests once this one is over.
/// </summary>
internal sealed record AthenaAuditOrigin(
    string? Operation,
    string? OperationType,
    string Field,
    string Path,
    ClaimsPrincipal? User)
{
    /// <summary>The key HotChocolate.AspNetCore puts the user under in the global state.</summary>
    private const string UserKey = "ClaimsPrincipal";

    public static AthenaAuditOrigin From(IResolverContext context)
        => new(
            context.Operation.Name,
            context.Operation.Kind.ToString().ToLowerInvariant(),
            $"{context.Selection.DeclaringType.Name}.{context.Selection.Field.Name}",
            string.Join('.', context.Path.ToList().OfType<string>()),
            context.ContextData.TryGetValue(UserKey, out var user) ? user as ClaimsPrincipal : null);
}

internal sealed class DelegateAthenaAuditSink(Func<AthenaAuditEntry, CancellationToken, ValueTask> write) : IAthenaAuditSink
{
    public ValueTask WriteAsync(AthenaAuditEntry entry, CancellationToken cancellationToken) => write(entry, cancellationToken);
}

/// <summary>Writes the entries to <see cref="ILogger"/>, category <see cref="Category"/>.</summary>
internal sealed class LoggerAthenaAuditSink(ILoggerFactory? loggerFactory = null) : IAthenaAuditSink
{
    public const string Category = "HotChocolate.Data.Athena.Audit";

    // Without logging in the application there is no log to write to.
    private readonly ILogger _logger = loggerFactory?.CreateLogger(Category) ?? NullLogger.Instance;

    public ValueTask WriteAsync(AthenaAuditEntry entry, CancellationToken cancellationToken)
    {
        _logger.Log(
            entry.Outcome == AthenaAuditOutcome.Succeeded ? LogLevel.Information : LogLevel.Warning,
            "Athena audit: {Outcome} {Field} by {Principal} in {Operation}: query {QueryExecutionId}, {DataScannedInBytes} bytes scanned, {Rows} rows, error {ErrorCode} {ErrorMessage}",
            entry.Outcome,
            entry.Field,
            entry.Principal,
            entry.Operation,
            entry.QueryExecutionId,
            entry.DataScannedInBytes,
            entry.Rows,
            entry.ErrorCode,
            entry.Message);

        return ValueTask.CompletedTask;
    }
}
