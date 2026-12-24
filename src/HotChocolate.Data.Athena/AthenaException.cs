using System.Globalization;

namespace HotChocolate.Data.Athena;

/// <summary>
/// What the gateway throws when it refuses or cannot answer a request: the exception of every error with an <c>ATHENA_*</c> code, and of the
/// errors that have no code. It is a <see cref="GraphQLException"/>, so Hot Chocolate answers the client with the same errors as before and
/// <c>catch (GraphQLException)</c> still works, but code that calls <see cref="IAthenaQueryRunner"/> and the other services outside a resolver
/// can catch a type and read the code, the group and the id of the query without digging in <see cref="GraphQLException.Errors"/>.
/// </summary>
/// <remarks>
/// <see cref="Create(IError)"/> chooses the subtype by the group of the code of the first error: <see cref="AthenaFailureException"/>,
/// <see cref="AthenaLimitException"/>, <see cref="AthenaPolicyException"/> and <see cref="AthenaRequestException"/>; the codes of the groups
/// <see cref="AthenaErrorGroup.Server"/>, <see cref="AthenaErrorGroup.Data"/> and <see cref="AthenaErrorGroup.Audit"/> and the errors without a code
/// are <see cref="AthenaException"/> itself.
/// </remarks>
public class AthenaException : GraphQLException
{
    private IError? _fallback;

    public AthenaException(string message)
        : base(message)
    {
    }

    public AthenaException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public AthenaException(IError error)
        : base(error)
    {
    }

    public AthenaException(IEnumerable<IError> errors)
        : base(errors)
    {
    }

    /// <summary>The code <c>ATHENA_*</c> of the first error; <c>null</c> for an error without a code.</summary>
    public string? Code => Error.Code;

    /// <summary>The group of <see cref="Code"/> in the error reference; <see cref="AthenaErrorGroup.None"/> without a code or with one this library does not give.</summary>
    public AthenaErrorGroup Group => AthenaErrorCodes.GroupOf(Code);

    /// <summary>The first error: the message, the <c>extensions</c> and the <c>path</c> the client gets; the others are in <see cref="GraphQLException.Errors"/>.</summary>
    public IError Error => Errors.Count > 0 ? Errors[0] : _fallback ??= ErrorBuilder.New().SetMessage(Message).Build();

    /// <summary>
    /// What the client is not told: the text of Athena and the codes of its error. It is the exception of the first error
    /// (<see cref="IError.Exception"/>) when the gateway kept the details of the failure there; <c>null</c> otherwise.
    /// </summary>
    public AthenaQueryException? Details => Error.Exception as AthenaQueryException;

    /// <summary>The id of the query in Athena, when the query was started: from <see cref="Details"/> or from <c>extensions.queryExecutionId</c>.</summary>
    public string? QueryExecutionId => Details?.QueryExecutionId ?? Extension("queryExecutionId") as string;

    /// <summary>
    /// Whether the same request may succeed later, as the column "Повторити" of the error reference says: throttling, a failure of the service,
    /// an open circuit, a busy queue, a timeout, an exhausted quota, a job that has not finished and a failed audit write do; so does a failed
    /// query that Athena marked as retryable. The gateway has already retried what it retries by itself (<see cref="AthenaOptions.MaxRetries"/>).
    /// </summary>
    public bool IsTransient => Code switch
    {
        AthenaErrorCodes.Throttled
            or AthenaErrorCodes.ServiceError
            or AthenaErrorCodes.CircuitOpen
            or AthenaErrorCodes.Busy
            or AthenaErrorCodes.QueryTimeout
            or AthenaErrorCodes.QuotaExceeded
            or AthenaErrorCodes.JobNotFinished
            or AthenaErrorCodes.AuditFailed => true,
        AthenaErrorCodes.QueryFailed => Details?.Retryable ?? Extension("retryable") is true,
        _ => false
    };

    /// <summary>When the circuit of the gateway lets a query try again (<c>extensions.retryAfterSeconds</c>); <c>null</c> when the error does not say.</summary>
    public TimeSpan? RetryAfter => Extension("retryAfterSeconds") switch
    {
        int seconds => TimeSpan.FromSeconds(seconds),
        long seconds => TimeSpan.FromSeconds(seconds),
        _ => null
    };

    /// <summary>When the quota is renewed (<c>extensions.resetsAt</c> of <see cref="AthenaErrorCodes.QuotaExceeded"/>); <c>null</c> when the error does not say.</summary>
    public DateTimeOffset? ResetsAt
        => Extension("resetsAt") is string text
            && DateTimeOffset.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var resetsAt)
                ? resetsAt
                : null;

    /// <summary>An exception for <paramref name="error"/> of the type its code's group asks for.</summary>
    public static AthenaException Create(IError error)
    {
        ArgumentNullException.ThrowIfNull(error);

        return Create(AthenaErrorCodes.GroupOf(error.Code), error);
    }

    /// <summary>An exception for <paramref name="errors"/> of the type the group of the code of the first error asks for.</summary>
    public static AthenaException Create(IEnumerable<IError> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);

        var list = errors as IReadOnlyList<IError> ?? errors.ToList();

        return Create(AthenaErrorCodes.GroupOf(list.FirstOrDefault()?.Code), list);
    }

    /// <summary>An exception without a code: the message is the only thing it says.</summary>
    public static AthenaException Create(string message) => new(message);

    /// <summary>An exception without a code, with the exception that caused it.</summary>
    public static AthenaException Create(string message, Exception innerException) => new(message, innerException);

    private static AthenaException Create(AthenaErrorGroup group, IError error) => group switch
    {
        AthenaErrorGroup.AthenaFailure => new AthenaFailureException(error),
        AthenaErrorGroup.Limit or AthenaErrorGroup.Gateway => new AthenaLimitException(error),
        AthenaErrorGroup.Policy => new AthenaPolicyException(error),
        AthenaErrorGroup.Request => new AthenaRequestException(error),
        _ => new AthenaException(error)
    };

    private static AthenaException Create(AthenaErrorGroup group, IReadOnlyList<IError> errors) => group switch
    {
        AthenaErrorGroup.AthenaFailure => new AthenaFailureException(errors),
        AthenaErrorGroup.Limit or AthenaErrorGroup.Gateway => new AthenaLimitException(errors),
        AthenaErrorGroup.Policy => new AthenaPolicyException(errors),
        AthenaErrorGroup.Request => new AthenaRequestException(errors),
        _ => new AthenaException(errors)
    };

    private object? Extension(string name)
        => Error.Extensions is { } extensions && extensions.TryGetValue(name, out var value) ? value : null;
}

/// <summary>Athena, or the way to it, failed: throttling, a failed or cancelled query, a rejected call, an open circuit (<see cref="AthenaErrorGroup.AthenaFailure"/>).</summary>
public sealed class AthenaFailureException : AthenaException
{
    public AthenaFailureException(string message)
        : base(message)
    {
    }

    public AthenaFailureException(IError error)
        : base(error)
    {
    }

    public AthenaFailureException(IEnumerable<IError> errors)
        : base(errors)
    {
    }
}

/// <summary>A limit was reached: a scan budget, a quota, a timeout, the size of a query or a result, or the queue of the gateway (<see cref="AthenaErrorGroup.Limit"/>, <see cref="AthenaErrorGroup.Gateway"/>).</summary>
public sealed class AthenaLimitException : AthenaException
{
    public AthenaLimitException(string message)
        : base(message)
    {
    }

    public AthenaLimitException(IError error)
        : base(error)
    {
    }

    public AthenaLimitException(IEnumerable<IError> errors)
        : base(errors)
    {
    }
}

/// <summary>A rule of the server did not let the request go to Athena: rights, limits of arguments, disabled operators, a missing partition filter (<see cref="AthenaErrorGroup.Policy"/>).</summary>
public sealed class AthenaPolicyException : AthenaException
{
    public AthenaPolicyException(string message)
        : base(message)
    {
    }

    public AthenaPolicyException(IError error)
        : base(error)
    {
    }

    public AthenaPolicyException(IEnumerable<IError> errors)
        : base(errors)
    {
    }
}

/// <summary>The request cannot be answered as it is: a cursor, a sort, a job or a descriptor that does not fit (<see cref="AthenaErrorGroup.Request"/>).</summary>
public sealed class AthenaRequestException : AthenaException
{
    public AthenaRequestException(string message)
        : base(message)
    {
    }

    public AthenaRequestException(IError error)
        : base(error)
    {
    }

    public AthenaRequestException(IEnumerable<IError> errors)
        : base(errors)
    {
    }
}
