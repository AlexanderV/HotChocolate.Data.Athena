using Microsoft.Extensions.Logging;

namespace HotChocolate.Data.Athena;

/// <summary>Which thresholds of <see cref="AthenaSlowQueryOptions"/> a query reached (OBS-08).</summary>
[Flags]
public enum AthenaQueryThreshold
{
    /// <summary>None: such a query is not reported.</summary>
    None = 0,

    /// <summary>The query took <see cref="AthenaSlowQueryOptions.SlowThreshold"/> or longer.</summary>
    Duration = 1,

    /// <summary>The query scanned <see cref="AthenaSlowQueryOptions.ExpensiveThresholdBytes"/> or more.</summary>
    ScannedBytes = 2,

    /// <summary>The estimated price of the query reached <see cref="AthenaSlowQueryOptions.ExpensiveThresholdPrice"/>.</summary>
    Price = 4
}

/// <summary>
/// The thresholds from which a query of the gateway is reported as slow or expensive (OBS-08): a log entry in the category
/// <see cref="AthenaSlowQueryLog.Category"/>, the event <see cref="IAthenaDiagnosticEventListener.SlowQuery"/> and a count in
/// <c>athena.queries.slow</c>. Nothing is reported by default. It is a part of <see cref="AthenaOptions"/> and of every layer of
/// <see cref="AthenaSettings"/>: a value that a layer does not set comes from the layer before it, and a layer lifts a threshold with
/// <see cref="Timeout.InfiniteTimeSpan"/>, <see cref="long.MaxValue"/> or <see cref="decimal.MaxValue"/>.
/// </summary>
/// <remarks>
/// A query is judged when it ends, by what is known then: how long it took in the gateway (the queue, the restarts and the reading of
/// the result included) and the bytes it scanned. A threshold is reached when the value is at least as big, so zero reports every query.
/// A query that ended with an error is judged too; its bytes are known only when the error says them (a query stopped over its budget,
/// a result that was too large), and bytes that are not known reach no threshold.
/// </remarks>
public sealed class AthenaSlowQueryOptions
{
    /// <summary>
    /// A query that took this long or longer is reported. The time is that of <see cref="AthenaQueryCompletedEvent.Duration"/>: from the
    /// statement entering the gateway to the end of the query. <c>null</c>, the default, sets no threshold;
    /// <see cref="Timeout.InfiniteTimeSpan"/> lifts the one of a layer before.
    /// </summary>
    public TimeSpan? SlowThreshold { get; set; }

    /// <summary>
    /// A query that scanned this many bytes or more is reported. A result that Athena reused scanned nothing. <c>null</c>, the default,
    /// sets no threshold; <see cref="long.MaxValue"/> lifts the one of a layer before.
    /// </summary>
    public long? ExpensiveThresholdBytes { get; set; }

    /// <summary>
    /// A query whose estimated price is this much or more is reported, in <see cref="AthenaOptions.PriceCurrency"/>. The price is what the
    /// extensions of the response say (<see cref="AthenaOptions.PricePerTerabyte"/>, COST-17): the bytes rounded up to a megabyte, with
    /// <see cref="AthenaOptions.MinBilledBytesPerQuery"/>; it needs <see cref="AthenaOptions.PricePerTerabyte"/>. <c>null</c>, the default,
    /// sets no threshold; <see cref="decimal.MaxValue"/> lifts the one of a layer before.
    /// </summary>
    public decimal? ExpensiveThresholdPrice { get; set; }

    /// <summary>
    /// The level of the log entry. <c>null</c> is <see cref="LogLevel.Warning"/>; <see cref="LogLevel.None"/> writes no entry and leaves the
    /// event and the count.
    /// </summary>
    public LogLevel? Level { get; set; }

    internal LogLevel EffectiveLevel => Level ?? LogLevel.Warning;

    // What the thresholds mean once the values that lift them are taken out.
    internal TimeSpan? Duration => SlowThreshold is { } threshold && threshold != Timeout.InfiniteTimeSpan ? threshold : null;

    internal long? Bytes => ExpensiveThresholdBytes is { } threshold && threshold != long.MaxValue ? threshold : null;

    internal decimal? Price => ExpensiveThresholdPrice is { } threshold && threshold != decimal.MaxValue ? threshold : null;

    internal bool IsActive => Duration is not null || Bytes is not null || Price is not null;

    /// <summary>Writes what <paramref name="layer"/> sets over these thresholds.</summary>
    internal void Merge(AthenaSlowQueryOptions layer)
    {
        SlowThreshold = layer.SlowThreshold ?? SlowThreshold;
        ExpensiveThresholdBytes = layer.ExpensiveThresholdBytes ?? ExpensiveThresholdBytes;
        ExpensiveThresholdPrice = layer.ExpensiveThresholdPrice ?? ExpensiveThresholdPrice;
        Level = layer.Level ?? Level;
    }

    internal AthenaSlowQueryOptions Clone() => (AthenaSlowQueryOptions)MemberwiseClone();
}

/// <summary>Where the log entry of a slow or expensive query goes, so that an application can route it, filter it or tell it from other entries.</summary>
public static class AthenaSlowQueryLog
{
    /// <summary>The category of the logger: <c>appsettings</c> may give it a level of its own, or a sink of its own.</summary>
    public const string Category = "HotChocolate.Data.Athena.SlowQueries";

    /// <summary>The id of the entry. It does not change between versions.</summary>
    public static readonly EventId EventId = new(8101, "AthenaSlowQuery");
}

/// <summary>
/// A query reached a threshold of <see cref="AthenaOptions.SlowQueries"/>: it took long, or scanned much, or costs much. It is told once
/// for a query, whichever thresholds it reached (<see cref="Exceeded"/>); a result of the cache of the gateway is not a query, and
/// a statement that joined a run that was going already is told by the run it joined.
/// </summary>
/// <param name="Exceeded">The thresholds the query reached.</param>
/// <param name="Outcome">How the query ended.</param>
/// <param name="ErrorCode">The code of the error (<see cref="AthenaErrorCodes"/>) of a query that did not succeed.</param>
/// <param name="QueryExecutionId">The id of the last attempt in Athena; the audit entry (<see cref="AthenaAuditEntry"/>) of the statement has the same one.</param>
/// <param name="Attempts">How many times Athena accepted the statement: 2 after one restart.</param>
/// <param name="Elapsed">The time from the statement entering the gateway to the end, the wait in the queue included.</param>
/// <param name="EngineExecutionTime">The time Athena says it ran the query; <c>null</c> for a query that did not succeed.</param>
/// <param name="DataScannedInBytes">The bytes scanned; 0 for a result Athena reused; <c>null</c> when nobody told them: a query that failed or was cancelled.</param>
/// <param name="ReusedPreviousResult">Athena answered with the result of an earlier query (<see cref="AthenaOptions.ResultReuseMaxAge"/>).</param>
/// <param name="Rows">The rows of the result; <c>null</c> when it was not read: a query that did not succeed, and one whose rows are read later.</param>
public sealed record AthenaSlowQueryEvent(
    AthenaQueryThreshold Exceeded,
    AthenaQueryOutcome Outcome,
    string? ErrorCode,
    string? QueryExecutionId,
    int Attempts,
    TimeSpan Elapsed,
    TimeSpan? EngineExecutionTime,
    long? DataScannedInBytes,
    bool ReusedPreviousResult,
    int? Rows)
{
    /// <summary>The estimated price of the query in <see cref="Currency"/>; <c>null</c> without <see cref="AthenaOptions.PricePerTerabyte"/> or without known bytes.</summary>
    public decimal? EstimatedPrice { get; init; }

    /// <summary>The currency of <see cref="EstimatedPrice"/>.</summary>
    public string? Currency { get; init; }

    /// <summary>
    /// The statement, as the <see cref="AthenaSettings.AuditDetail"/> of the query allows: with its values replaced for <see cref="AthenaAuditDetail.Redacted"/>
    /// and <see cref="AthenaAuditDetail.Full"/> (the values stay only with <see cref="AthenaOptions.IncludeValuesInDiagnostics"/>, and the
    /// values of execution parameters are never written), <c>null</c> for <see cref="AthenaAuditDetail.Basic"/> and <see cref="AthenaAuditDetail.Off"/>.
    /// </summary>
    public string? Sql { get; init; }

    /// <summary>The principal the statement ran for, <c>null</c> for the gateway itself.</summary>
    public string? Principal { get; init; }

    /// <summary>The workgroup, <c>null</c> when Athena chooses it.</summary>
    public string? WorkGroup { get; init; }

    /// <summary>The name of the operation, <c>null</c> for an anonymous one and for a statement that comes from no request.</summary>
    public string? Operation { get; init; }

    /// <summary><c>query</c>, <c>mutation</c> or <c>subscription</c>.</summary>
    public string? OperationType { get; init; }

    /// <summary>The coordinates of the field: <c>Query.orders</c>.</summary>
    public string? Field { get; init; }

    /// <summary>The response names from the root down to the field, without indexes.</summary>
    public string? Path { get; init; }

    /// <summary>The table as it stands in the SQL: <c>"events"</c>.</summary>
    public string? Table { get; init; }

    /// <summary>The trace of the request, to find the span of <see cref="AthenaDiagnostics"/>.</summary>
    public string? TraceId { get; init; }

    /// <summary>The effective <see cref="AthenaSlowQueryOptions.SlowThreshold"/> of the query, <c>null</c> when it had none.</summary>
    public TimeSpan? SlowThreshold { get; init; }

    /// <summary>The effective <see cref="AthenaSlowQueryOptions.ExpensiveThresholdBytes"/>, <c>null</c> when the query had none.</summary>
    public long? ExpensiveThresholdBytes { get; init; }

    /// <summary>The effective <see cref="AthenaSlowQueryOptions.ExpensiveThresholdPrice"/>, <c>null</c> when the query had none.</summary>
    public decimal? ExpensiveThresholdPrice { get; init; }
}

/// <summary>
/// What the end of a query needs to know besides the statement to judge it: the thresholds, the detail of the audit and the place of the
/// request the statement comes from. The runner has the global options only, so the executable that made the statement writes what
/// the layers of its query say here.
/// </summary>
internal sealed record AthenaQueryWatch(AthenaSlowQueryOptions Thresholds, AthenaAuditDetail Detail, AthenaAuditOrigin? Origin, string? Table);
