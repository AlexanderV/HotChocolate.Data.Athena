using System.Diagnostics;
using HotChocolate.Data.Athena.Antlr;
using Microsoft.Extensions.Logging;

namespace HotChocolate.Data.Athena;

// OBS-08: the end of a query is where its time and its bytes are known, and where a query that reached a threshold of the server is reported.
public sealed partial class AthenaQueryRunner
{
    private const string SlowQueryTemplate =
        "Athena query over a threshold ({Exceeded}): {Outcome} {Field} by {Principal} in {Operation}, query {QueryExecutionId} in workgroup {WorkGroup} on {Table}: "
        + "{ElapsedMs} ms (limit {SlowThresholdMs} ms), {DataScannedInBytes} bytes scanned (limit {ExpensiveThresholdBytes}), "
        + "estimated price {EstimatedPrice} {Currency} (limit {ExpensiveThresholdPrice}), {Rows} rows, {Attempts} attempts, error {ErrorCode}, trace {TraceId}, statement {Sql}";

    // Judges a query that Athena accepted. A report that cannot be made never touches the query: it ends as it would without one.
    private void WatchQuery(
        AthenaStatement statement,
        Run run,
        TimeSpan elapsed,
        AthenaQueryOutcome outcome,
        AthenaResultSet? result,
        bool rowsRead,
        string? errorCode,
        Exception? error)
    {
        var watch = statement.Watch;
        var thresholds = watch?.Thresholds ?? _options.SlowQueries;

        // A statement that never got to Athena (refused by the circuit, too long, no place in the queue) did not run.
        if (!thresholds.IsActive || run.Attempts == 0)
        {
            return;
        }

        try
        {
            var statistics = result?.Statistics;
            var scanned = ScannedBytes(statistics, error);
            var price = EstimatePrice(scanned, statistics);
            var exceeded = AthenaQueryThreshold.None;

            if (thresholds.Duration is { } duration && elapsed >= duration)
            {
                exceeded |= AthenaQueryThreshold.Duration;
            }

            if (thresholds.Bytes is { } bytes && scanned is { } scannedBytes && scannedBytes >= bytes)
            {
                exceeded |= AthenaQueryThreshold.ScannedBytes;
            }

            if (thresholds.Price is { } limit && price is { } estimated && estimated >= limit)
            {
                exceeded |= AthenaQueryThreshold.Price;
            }

            if (exceeded == AthenaQueryThreshold.None)
            {
                return;
            }

            var origin = watch?.Origin;
            var detail = watch?.Detail ?? _options.AuditDetail;

            var slow = new AthenaSlowQueryEvent(
                exceeded,
                outcome,
                errorCode,
                statistics?.QueryExecutionId ?? run.QueryExecutionId,
                run.Attempts,
                elapsed,
                statistics?.EngineExecutionTime,
                scanned,
                statistics?.ReusedPreviousResult ?? false,
                rowsRead ? result?.Rows.Count : null)
            {
                EstimatedPrice = price,
                Currency = price is null ? null : _options.PriceCurrency,
                Sql = SlowQueryStatement(statement, detail),
                Principal = statement.Principal,
                WorkGroup = statement.WorkGroup ?? _options.WorkGroup,
                Operation = origin?.Operation,
                OperationType = origin?.OperationType,
                Field = origin?.Field,
                Path = origin?.Path,
                Table = watch?.Table,
                TraceId = Activity.Current is { IdFormat: ActivityIdFormat.W3C } activity ? activity.TraceId.ToString() : null,
                SlowThreshold = thresholds.Duration,
                ExpensiveThresholdBytes = thresholds.Bytes,
                ExpensiveThresholdPrice = thresholds.Price
            };

            CountSlowQuery(exceeded, run.Tags);
            _events.Raise(() => slow, static (listener, e) => listener.SlowQuery(e));
            WriteSlowQuery(thresholds.EffectiveLevel, slow);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "The report of a slow query could not be made");
        }
    }

    // What the query scanned, when somebody told: Athena says it for a query that succeeded and the runner for one it stopped.
    private static long? ScannedBytes(AthenaQueryStatistics? statistics, Exception? error)
    {
        if (statistics is not null)
        {
            // A result Athena reused scanned nothing and costs nothing.
            return statistics.ReusedPreviousResult ? 0 : statistics.DataScannedInBytes;
        }

        return error is GraphQLException { Errors: [{ Extensions: { } extensions }, ..] }
            && extensions.TryGetValue("dataScannedInBytes", out var scanned) && scanned is long bytes
                ? bytes
                : null;
    }

    private decimal? EstimatePrice(long? scanned, AthenaQueryStatistics? statistics)
    {
        if (_options.PricePerTerabyte is not { } price || scanned is not { } bytes)
        {
            return null;
        }

        // Only a query that ran in Athena is billed, and the least it is billed for is the minimum.
        var billed = statistics is { ReusedPreviousResult: true } ? 0 : AthenaCost.BilledBytes(bytes, _options.MinBilledBytesPerQuery);

        return AthenaCost.Price(billed, price);
    }

    // The text of the statement follows the detail of its audit, and never goes beyond it: nothing for Off and Basic, the shape for Redacted,
    // and for Full what the diagnostics of the server show. The values of execution parameters are not in the text of a statement.
    // Redact answers for a statement it cannot read by itself; what else it throws ends in the catch of WatchQuery: no report is better than one with a statement nobody redacted.
    private string? SlowQueryStatement(AthenaStatement statement, AthenaAuditDetail detail)
        => detail switch
        {
            AthenaAuditDetail.Redacted => PrestoSqlAntlrProcessor.Redact(statement.Sql),
            AthenaAuditDetail.Full => Describe(statement),
            _ => null
        };

    // The dimensions of the metrics the server switched on (OBS-05) come with the reason, like for the other counters of a query.
    private static void CountSlowQuery(AthenaQueryThreshold exceeded, TagList tags)
    {
        if ((exceeded & AthenaQueryThreshold.Duration) != 0)
        {
            CountSlowQuery(tags, "duration");
        }

        if ((exceeded & AthenaQueryThreshold.ScannedBytes) != 0)
        {
            CountSlowQuery(tags, "scanned_bytes");
        }

        if ((exceeded & AthenaQueryThreshold.Price) != 0)
        {
            CountSlowQuery(tags, "price");
        }
    }

    private static void CountSlowQuery(TagList tags, string reason)
    {
        tags.Add("reason", reason);
        AthenaDiagnostics.SlowQueries.Add(1, tags);
    }

    private void WriteSlowQuery(LogLevel level, AthenaSlowQueryEvent slow)
    {
        if (level == LogLevel.None || !_slowQueryLog.IsEnabled(level))
        {
            return;
        }

        _slowQueryLog.Log(
            level,
            AthenaSlowQueryLog.EventId,
            SlowQueryTemplate,
            slow.Exceeded,
            slow.Outcome,
            slow.Field,
            slow.Principal,
            slow.Operation,
            slow.QueryExecutionId,
            slow.WorkGroup,
            slow.Table,
            (long)slow.Elapsed.TotalMilliseconds,
            slow.SlowThreshold is { } slowThreshold ? (long)slowThreshold.TotalMilliseconds : null,
            slow.DataScannedInBytes,
            slow.ExpensiveThresholdBytes,
            slow.EstimatedPrice,
            slow.Currency,
            slow.ExpensiveThresholdPrice,
            slow.Rows,
            slow.Attempts,
            slow.ErrorCode,
            slow.TraceId,
            slow.Sql);
    }
}
