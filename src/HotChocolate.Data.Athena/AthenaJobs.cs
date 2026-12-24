using System.Text.Json;
using HotChocolate.Data.Athena.Sql;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Starts a statement in Athena without waiting for it, and asks about it and stops it later by the id of the
/// query. The gateway does not follow such a query: no place of <see cref="AthenaOptions.MaxConcurrentQueries"/>
/// is held, the scan budget is not enforced while it runs and a shutdown of the host does not stop it.
/// </summary>
public interface IAthenaJobRunner
{
    /// <summary>
    /// Starts <paramref name="statement"/> and returns the id of the query as soon as Athena has accepted it.
    /// </summary>
    Task<string> BeginAsync(AthenaStatement statement, CancellationToken cancellationToken = default);

    /// <summary>Reads the state of the query <paramref name="queryExecutionId"/>.</summary>
    /// <param name="principal">The principal that asks, see <see cref="AthenaStatement.Principal"/>: its client is used.</param>
    Task<AthenaJobState> GetStateAsync(string queryExecutionId, string? principal = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Asks Athena to stop the query and returns its state afterwards, which may still be
    /// <see cref="AthenaJobStatus.Running"/>: Athena stops a query a moment later.
    /// </summary>
    Task<AthenaJobState> CancelAsync(string queryExecutionId, string? principal = null, CancellationToken cancellationToken = default);
}

/// <summary>The state of a query in Athena.</summary>
public enum AthenaJobStatus
{
    Queued,
    Running,
    Succeeded,
    Failed,
    Cancelled
}

/// <summary>
/// What Athena says about a query. The text of a failure names tables and S3 paths: <see cref="Message"/> is
/// general, unless <see cref="AthenaOptions.IncludeErrorDetails"/> is on.
/// </summary>
/// <param name="QueryExecutionId">The id of the query in Athena.</param>
/// <param name="Status">Where the query is.</param>
/// <param name="Statistics">
/// What Athena knows about the query so far; while it runs, <see cref="AthenaQueryStatistics.DataScannedInBytes"/> may still grow.
/// </param>
/// <param name="ErrorCode">An <see cref="AthenaErrorCodes"/> value for a failed or cancelled query.</param>
/// <param name="Message">The reason for a failed or cancelled query.</param>
public sealed record AthenaJobState(
    string QueryExecutionId,
    AthenaJobStatus Status,
    AthenaQueryStatistics? Statistics = null,
    string? ErrorCode = null,
    string? Message = null)
{
    /// <summary>The query has reached a state it does not leave.</summary>
    public bool IsFinished => Status is AthenaJobStatus.Succeeded or AthenaJobStatus.Failed or AthenaJobStatus.Cancelled;
}

/// <summary>
/// The queries started with <c>StartJobAsync</c>, by their handles: asks about them, stops them and reads their rows.
/// The handle is signed (<see cref="AthenaOptions.CursorSigningKey"/>) and issued for a principal, so a client
/// cannot name a query of Athena it was not given, nor use the handle of another principal.
/// </summary>
public interface IAthenaJobs
{
    /// <summary>Reads the state of the query behind <paramref name="handle"/>.</summary>
    /// <exception cref="GraphQLException"><see cref="AthenaErrorCodes.InvalidJob"/>: the handle was not issued to this principal.</exception>
    Task<AthenaJobState> GetStateAsync(string handle, CancellationToken cancellationToken = default);

    /// <summary>Stops the query behind <paramref name="handle"/>, see <see cref="IAthenaJobRunner.CancelAsync"/>.</summary>
    /// <exception cref="GraphQLException"><see cref="AthenaErrorCodes.InvalidJob"/>: the handle was not issued to this principal.</exception>
    Task<AthenaJobState> CancelAsync(string handle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads rows of the finished query. Map them to the entity with <see cref="Metadata.AthenaRowMapper.Map{T}"/>.
    /// </summary>
    /// <param name="handle">The handle <c>StartJobAsync</c> returned.</param>
    /// <param name="pageToken"><see cref="AthenaResultPage.NextToken"/> of the page before, or <c>null</c> for the first one.</param>
    /// <param name="maxRows">The number of rows to read, up to <see cref="AthenaResultPage.MaxRows"/>.</param>
    /// <exception cref="GraphQLException">
    /// <see cref="AthenaErrorCodes.InvalidJob"/> or, while the query has not succeeded, <see cref="AthenaErrorCodes.JobNotFinished"/>.
    /// </exception>
    Task<AthenaResultPage> ReadAsync(string handle, string? pageToken, int maxRows, CancellationToken cancellationToken = default);
}

internal sealed class AthenaJobs(IAthenaQueryRunner runner, IOptions<AthenaOptions> options, AthenaRequestScope? scope = null) : IAthenaJobs
{
    // The principal of the request: a handle cannot be passed on to another one.
    private string? Principal => scope?.Principal;

    public Task<AthenaJobState> GetStateAsync(string handle, CancellationToken cancellationToken = default)
        => Jobs.GetStateAsync(Decode(handle), Principal, cancellationToken);

    public Task<AthenaJobState> CancelAsync(string handle, CancellationToken cancellationToken = default)
        => Jobs.CancelAsync(Decode(handle), Principal, cancellationToken);

    public async Task<AthenaResultPage> ReadAsync(string handle, string? pageToken, int maxRows, CancellationToken cancellationToken = default)
    {
        var queryExecutionId = Decode(handle);

        // Athena would answer "invalid request" to a query that still runs, which says little.
        if (pageToken is null)
        {
            var state = await Jobs.GetStateAsync(queryExecutionId, Principal, cancellationToken);

            if (state.Status != AthenaJobStatus.Succeeded)
            {
                throw AthenaException.Create(ErrorBuilder.New()
                    .SetMessage($"The query has not succeeded, it is {state.Status}.")
                    .SetCode(AthenaErrorCodes.JobNotFinished)
                    .SetExtension("status", state.Status.ToString())
                    .Build());
            }
        }

        return await Stored.ReadAsync(queryExecutionId, pageToken, maxRows, Principal, cancellationToken);
    }

    private string Decode(string handle)
        => AthenaJobHandle.Decode(
            handle,
            options.Value.CursorKeys
                ?? throw new InvalidOperationException($"Long-running queries need {nameof(AthenaOptions)}.{nameof(AthenaOptions.CursorSigningKey)}."),
            Principal);

    private IAthenaJobRunner Jobs
        => runner as IAthenaJobRunner
            ?? throw new NotSupportedException($"{runner.GetType().Name} cannot run queries in the background: it does not implement {nameof(IAthenaJobRunner)}.");

    private IAthenaStoredResultRunner Stored
        => runner as IAthenaStoredResultRunner
            ?? throw new NotSupportedException($"{runner.GetType().Name} cannot read stored results: it does not implement {nameof(IAthenaStoredResultRunner)}.");
}

// The handle names a query of Athena: a client must not be able to make one up or to use the one of another principal.
internal static class AthenaJobHandle
{
    // The handle is signed and never encrypted: it says nothing but the id of a query, which the client was given anyway.
    public static string Encode(string queryExecutionId, AthenaCursorKeys keys, string? principal)
        => keys.Sign(JsonSerializer.SerializeToUtf8Bytes(new[] { queryExecutionId }), Purpose, principal ?? string.Empty);

    /// <exception cref="GraphQLException">The handle was not issued to <paramref name="principal"/> or its signature is wrong.</exception>
    public static string Decode(string handle, AthenaCursorKeys keys, string? principal)
    {
        try
        {
            // An unsigned handle has no dot: it would be taken for an encrypted token, which the key cannot open.
            using var document = JsonDocument.Parse(keys.Unprotect(handle, Purpose, principal ?? string.Empty));

            return document.RootElement[0].GetString()!;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException or IndexOutOfRangeException)
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage("The handle is not valid.")
                .SetCode(AthenaErrorCodes.InvalidJob)
                .Build());
        }
    }

    // The prefix keeps a cursor signed with the same key from being accepted here, and the other way round.
    private const string Purpose = "job\n";
}
