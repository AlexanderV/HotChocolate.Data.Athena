using Amazon.Athena;
using Amazon.Athena.Model;
using Amazon.Runtime;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Runs every call of the gateway to the Athena API (<see cref="AthenaApiCall"/>) the way the application says (PERF-15): with the
/// retries, the timeouts and the circuit breakers of a resilience pipeline of its own. With a policy registered the gateway does not
/// retry the throttled calls itself (<see cref="AthenaOptions.MaxRetries"/>, <see cref="AthenaOptions.RetryDelay"/>): the policy decides what is
/// retried and when. The package <c>HotChocolate.Data.Athena.Resilience</c> brings a policy that runs the calls through a Polly pipeline.
/// </summary>
/// <remarks>
/// The restart of a query that Athena ended with a retryable error is not a call and stays with
/// <see cref="AthenaOptions.MaxRetries"/>. The calls the gateway makes at the start (the checks of the workgroup and of the tables), the
/// catalog of the dynamic schema and the reading of the results from S3 do not go through the policy.
/// </remarks>
public interface IAthenaCallPolicy
{
    /// <summary>
    /// Runs <paramref name="action"/> and, if the policy says so, again. Every run waits for its place under the rate limit of
    /// the gateway (<see cref="AthenaOptions.ApiRateLimits"/>) and asks Athena once. An exception that leaves the policy is the failure of the call.
    /// </summary>
    /// <param name="call">The kind of the call.</param>
    /// <param name="action">One run of the call; it has to use the token it is given, which the policy may cancel.</param>
    /// <param name="cancellationToken">The token of the request.</param>
    Task<TResponse> ExecuteAsync<TResponse>(AthenaApiCall call, Func<CancellationToken, Task<TResponse>> action, CancellationToken cancellationToken);
}

/// <summary>Which failures of the Athena API are worth another attempt: the question a retry strategy has to answer (PERF-15).</summary>
public static class AthenaTransientErrors
{
    /// <summary>
    /// Whether <paramref name="exception"/> is a failure that may pass: Athena throttles the call, answers with a server error (5xx), a request
    /// timeout or <c>InternalServerException</c>, or the connection fails. A refused request (a syntax error, a missing table, no rights),
    /// a cancellation and the errors of the gateway are not.
    /// </summary>
    public static bool IsTransient(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return exception switch
        {
            AmazonServiceException service => IsThrottling(service)
                || service is InternalServerException
                || (int)service.StatusCode is >= 500 or 408 or 429,
            HttpRequestException or IOException or TimeoutException => true,
            _ => false
        };
    }

    internal static bool IsThrottling(AmazonServiceException exception)
        => exception is TooManyRequestsException
            || exception.ErrorCode is "ThrottlingException" or "TooManyRequestsException";
}
