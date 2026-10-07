namespace HotChocolate.Data.Athena;

/// <summary>
/// What the client is not told about a failure: the text of Athena, with its S3 paths, tables and principals.
/// It is the <see cref="IError.Exception"/> of the GraphQL error, so that an error filter or a diagnostic
/// listener of the server can read it; Hot Chocolate does not send it to the client.
/// </summary>
public sealed class AthenaQueryException : Exception
{
    public AthenaQueryException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }

    /// <summary>The query in Athena, when it was started.</summary>
    public string? QueryExecutionId { get; init; }

    /// <summary><c>AthenaError.ErrorCategory</c>: 1 — the service, 2 — the query or its data, 3 — anything else.</summary>
    public int? ErrorCategory { get; init; }

    /// <summary><c>AthenaError.ErrorType</c>, see the error reference of Athena.</summary>
    public int? ErrorType { get; init; }

    /// <summary><c>AthenaError.Retryable</c>.</summary>
    public bool? Retryable { get; init; }

    /// <summary>The error code of the API call that was rejected, e.g. <c>AccessDeniedException</c>.</summary>
    public string? AwsErrorCode { get; init; }
}
