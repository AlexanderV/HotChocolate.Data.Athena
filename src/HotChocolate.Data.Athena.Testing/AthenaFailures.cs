namespace HotChocolate.Data.Athena.Testing;

/// <summary>
/// The failures the gateway gives to the application, made the way the real runner makes them: the same code from
/// <see cref="AthenaErrorCodes"/>, the same general message, the same extensions, and the <see cref="AthenaQueryException"/> with
/// the text of Athena as the exception of the error. Give them to <see cref="FakeAthenaRule.Throws(Exception, int?, TimeSpan?)"/>.
/// </summary>
/// <remarks>
/// The messages are the general ones the client gets with <see cref="AthenaOptions.IncludeErrorDetails"/> off: the text of Athena is
/// in the exception of the error, for the server. The tests of this package compare every failure with the one the real runner gives
/// for the same trouble.
/// </remarks>
public static class AthenaFailures
{
    /// <summary>The id of the query the failures name when the caller does not say.</summary>
    public const string DefaultQueryExecutionId = "fake-query";

    /// <summary>Athena throttles the calls of the gateway and the retries did not help: <see cref="AthenaErrorCodes.Throttled"/>.</summary>
    public static AthenaException Throttled()
        => AthenaException.Create(ErrorBuilder.New()
            .SetMessage("Athena is throttling requests, try again later.")
            .SetCode(AthenaErrorCodes.Throttled)
            .Build());

    /// <summary>
    /// Athena ran the query and ended it with an error: <see cref="AthenaErrorCodes.QueryFailed"/>, or
    /// <see cref="AthenaErrorCodes.ServiceError"/> when <paramref name="errorCategory"/> is 1 (the service, not the query).
    /// </summary>
    /// <param name="reason">The text of Athena (<c>StateChangeReason</c>): for the server, not for the client.</param>
    /// <param name="errorCategory"><c>AthenaError.ErrorCategory</c>: 1 — the service, 2 — the query or its data, 3 — anything else; <c>null</c> when Athena gave none.</param>
    /// <param name="errorType"><c>AthenaError.ErrorType</c>.</param>
    /// <param name="retryable"><c>AthenaError.Retryable</c>.</param>
    /// <param name="queryExecutionId">The id of the query.</param>
    public static AthenaException QueryFailed(
        string reason,
        int? errorCategory = null,
        int? errorType = null,
        bool? retryable = null,
        string queryExecutionId = DefaultQueryExecutionId)
    {
        ArgumentNullException.ThrowIfNull(reason);

        var (code, message) = errorCategory == 1
            ? (AthenaErrorCodes.ServiceError, "Athena could not run the query, try again later")
            : (AthenaErrorCodes.QueryFailed, "The Athena query failed");

        return Ended(code, message, reason, errorCategory, errorType, retryable, queryExecutionId);
    }

    /// <summary>The query was stopped in Athena: <see cref="AthenaErrorCodes.QueryCancelled"/>.</summary>
    /// <param name="reason">The text of Athena; the general message when <c>null</c>.</param>
    /// <param name="queryExecutionId">The id of the query.</param>
    public static AthenaException QueryCancelled(string? reason = null, string queryExecutionId = DefaultQueryExecutionId)
        => Ended(AthenaErrorCodes.QueryCancelled, "The Athena query was cancelled", reason, null, null, null, queryExecutionId);

    /// <summary>The query ran longer than <paramref name="timeout"/> (<see cref="AthenaOptions.QueryTimeout"/>) and was stopped: <see cref="AthenaErrorCodes.QueryTimeout"/>.</summary>
    public static AthenaException QueryTimeout(TimeSpan timeout, string queryExecutionId = DefaultQueryExecutionId)
        => AthenaException.Create(ErrorBuilder.New()
            .SetMessage($"The Athena query did not finish within {timeout}.")
            .SetCode(AthenaErrorCodes.QueryTimeout)
            .SetExtension("queryExecutionId", queryExecutionId)
            .Build());

    /// <summary>The statement did not complete within <paramref name="timeout"/> (<see cref="AthenaOptions.TotalTimeout"/>), waiting and retries included: <see cref="AthenaErrorCodes.QueryTimeout"/>.</summary>
    public static AthenaException TotalTimeout(TimeSpan timeout)
        => AthenaException.Create(ErrorBuilder.New()
            .SetMessage($"The Athena query did not complete within {timeout}, waiting and retries included.")
            .SetCode(AthenaErrorCodes.QueryTimeout)
            .Build());

    /// <summary>The API refused a call (no access, an unknown workgroup, a statement the engine does not accept): <see cref="AthenaErrorCodes.RequestFailed"/>.</summary>
    /// <param name="awsErrorCode">The error code of the API, like <c>AccessDeniedException</c>; <c>null</c> for none.</param>
    /// <param name="message">The text of the API: for the server, not for the client.</param>
    public static AthenaException RequestFailed(string? awsErrorCode, string message)
    {
        ArgumentNullException.ThrowIfNull(message);

        var builder = ErrorBuilder.New()
            .SetMessage("Athena rejected the request.")
            .SetCode(AthenaErrorCodes.RequestFailed)
            .SetException(new AthenaQueryException(message) { AwsErrorCode = awsErrorCode });

        if (!string.IsNullOrEmpty(awsErrorCode))
        {
            builder.SetExtension("awsErrorCode", awsErrorCode);
        }

        return AthenaException.Create(builder.Build());
    }

    /// <summary>The query was stopped because it had scanned more than its budget: <see cref="AthenaErrorCodes.ScanBudgetExceeded"/>.</summary>
    /// <param name="dataScannedInBytes">What the query had scanned; the gateway counts it against the budget of the request and the quota.</param>
    /// <param name="budgetBytes">The budget of the query.</param>
    /// <param name="queryExecutionId">The id of the query.</param>
    public static AthenaException ScanBudgetExceeded(long dataScannedInBytes, long budgetBytes, string queryExecutionId = DefaultQueryExecutionId)
        => AthenaException.Create(ErrorBuilder.New()
            .SetMessage($"The Athena query was stopped: it has scanned {dataScannedInBytes} bytes, its budget is {budgetBytes} bytes.")
            .SetCode(AthenaErrorCodes.ScanBudgetExceeded)
            .SetExtension("queryExecutionId", queryExecutionId)
            .SetExtension("dataScannedInBytes", dataScannedInBytes)
            .Build());

    /// <summary>The result does not fit into the memory the gateway reads results into: <see cref="AthenaErrorCodes.ResultTooLarge"/>.</summary>
    /// <param name="maxBytes">The limit (<see cref="AthenaOptions.MaxResultBytes"/>).</param>
    /// <param name="dataScannedInBytes">What the query had scanned; it is paid for and counted.</param>
    /// <param name="queryExecutionId">The id of the query.</param>
    public static AthenaException ResultTooLarge(long maxBytes, long dataScannedInBytes = 0, string queryExecutionId = DefaultQueryExecutionId)
        => AthenaException.Create(ErrorBuilder.New()
            .SetMessage(
                $"The result is larger than the {maxBytes} bytes the gateway reads into memory. "
                + "Select fewer fields or fewer rows.")
            .SetCode(AthenaErrorCodes.ResultTooLarge)
            .SetExtension("queryExecutionId", queryExecutionId)
            .SetExtension("dataScannedInBytes", dataScannedInBytes)
            .SetExtension("maxResultBytes", maxBytes)
            .Build());

    /// <summary>The statement is longer than Athena accepts (<see cref="AthenaOptions.MaxQueryLength"/>): <see cref="AthenaErrorCodes.QueryTooLarge"/>.</summary>
    /// <param name="length">The length of the statement in bytes.</param>
    /// <param name="maxLength">The longest statement the gateway sends.</param>
    public static AthenaException QueryTooLarge(int length, int maxLength)
        => AthenaException.Create(ErrorBuilder.New()
            .SetMessage($"The query is {length} bytes long, Athena accepts {maxLength}.")
            .SetCode(AthenaErrorCodes.QueryTooLarge)
            .Build());

    /// <summary>The queue of the gateway is full or no place became free in time: <see cref="AthenaErrorCodes.Busy"/>.</summary>
    /// <param name="reason">What was exceeded, as the gateway says it: the sentence that follows the general message.</param>
    public static AthenaException Busy(string reason = "The queue is full.")
    {
        ArgumentNullException.ThrowIfNull(reason);

        return AthenaException.Create(ErrorBuilder.New()
            .SetMessage($"The gateway is busy, try again later. {reason}")
            .SetCode(AthenaErrorCodes.Busy)
            .Build());
    }

    /// <summary>The circuit breaker of the gateway keeps queries away from Athena for a while: <see cref="AthenaErrorCodes.CircuitOpen"/>.</summary>
    /// <param name="retryAfter">When the circuit lets a query try again; the error says it in whole seconds (<c>retryAfterSeconds</c>). <c>null</c> for no hint.</param>
    public static AthenaException CircuitOpen(TimeSpan? retryAfter = null)
    {
        var builder = ErrorBuilder.New()
            .SetMessage("Athena is not answering, the gateway does not send queries to it for a while. Try again later.")
            .SetCode(AthenaErrorCodes.CircuitOpen);

        if (retryAfter is { } wait)
        {
            builder.SetExtension("retryAfterSeconds", (int)Math.Ceiling(wait.TotalSeconds));
        }

        return AthenaException.Create(builder.Build());
    }

    /// <summary>Any error of the gateway, by its code and message: for the codes this class has no factory for (<see cref="AthenaErrorCodes.QuotaExceeded"/>, ...).</summary>
    public static AthenaException Of(string code, string message)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        ArgumentNullException.ThrowIfNull(message);

        return AthenaException.Create(ErrorBuilder.New().SetMessage(message).SetCode(code).Build());
    }

    // What Athena says about a query that ended: the general message for the client, the text for the server.
    private static AthenaException Ended(
        string code,
        string message,
        string? reason,
        int? errorCategory,
        int? errorType,
        bool? retryable,
        string queryExecutionId)
    {
        var builder = ErrorBuilder.New()
            .SetMessage($"{message}.")
            .SetCode(code)
            .SetExtension("queryExecutionId", queryExecutionId)
            .SetException(new AthenaQueryException(reason ?? message)
            {
                QueryExecutionId = queryExecutionId,
                ErrorCategory = errorCategory,
                ErrorType = errorType,
                Retryable = retryable
            });

        if (errorCategory is { } category)
        {
            builder.SetExtension("errorCategory", category switch { 1 => "SYSTEM", 2 => "USER", _ => "OTHER" });
        }

        if (errorType is { } type)
        {
            builder.SetExtension("errorType", type);
        }

        if (retryable is { } canRetry)
        {
            builder.SetExtension("retryable", canRetry);
        }

        return AthenaException.Create(builder.Build());
    }
}
