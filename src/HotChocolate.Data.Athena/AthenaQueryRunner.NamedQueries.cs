using Amazon.Athena;
using Amazon.Athena.Model;
using Microsoft.Extensions.Logging;

namespace HotChocolate.Data.Athena;

public sealed partial class AthenaQueryRunner : IAthenaNamedQueryRunner
{
    // ListNamedQueries and BatchGetNamedQuery take at most 50 at a time.
    private const int NamedQueriesPageSize = 50;

    /// <inheritdoc />
    public async Task<AthenaNamedQuery?> GetNamedQueryAsync(string namedQueryId, string? principal, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(namedQueryId);

        using var lease = Rent(principal);

        try
        {
            var response = await InvokeAsync(
                AthenaApiCall.Other,
                ct => lease.Client.GetNamedQueryAsync(new GetNamedQueryRequest { NamedQueryId = namedQueryId }, ct),
                cancellationToken);

            return response.NamedQuery is { } found ? CreateNamedQuery(found) : null;
        }
        catch (InvalidRequestException ex)
        {
            // Athena answers an id it does not know, or that is no id, with a refusal of the request.
            _logger.LogWarning("Athena has no named query {NamedQueryId}: {Reason}", namedQueryId, ex.Message);

            return null;
        }
        catch (AmazonAthenaException ex)
        {
            throw RequestFailed(ex);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AthenaNamedQuery>> FindNamedQueriesAsync(string name, string? workGroup, string? principal, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        using var lease = Rent(principal);
        var found = new List<AthenaNamedQuery>();

        try
        {
            string? token = null;

            do
            {
                var page = token;
                var list = await InvokeAsync(
                    AthenaApiCall.Other,
                    ct => lease.Client.ListNamedQueriesAsync(
                        new ListNamedQueriesRequest { WorkGroup = workGroup, MaxResults = NamedQueriesPageSize, NextToken = page },
                        ct),
                    cancellationToken);

                token = string.IsNullOrEmpty(list.NextToken) ? null : list.NextToken;

                var ids = list.NamedQueryIds ?? [];

                if (ids.Count == 0)
                {
                    continue;
                }

                var batch = await InvokeAsync(
                    AthenaApiCall.Other,
                    ct => lease.Client.BatchGetNamedQueryAsync(new BatchGetNamedQueryRequest { NamedQueryIds = ids }, ct),
                    cancellationToken);

                // The names of Athena are exact: `Monthly` is not `monthly`.
                found.AddRange((batch.NamedQueries ?? [])
                    .Where(query => string.Equals(query.Name, name, StringComparison.Ordinal))
                    .Select(CreateNamedQuery));

                if (batch.UnprocessedNamedQueryIds is { Count: > 0 } unprocessed)
                {
                    _logger.LogWarning(
                        "Athena did not describe {Count} of the named queries it listed while the gateway looked for {Name}",
                        unprocessed.Count,
                        name);
                }
            }
            while (token is not null);
        }
        catch (AmazonAthenaException ex)
        {
            throw RequestFailed(ex);
        }

        return found;
    }

    private static AthenaNamedQuery CreateNamedQuery(NamedQuery query)
        => new(query.NamedQueryId, query.Name, query.QueryString ?? string.Empty, query.Database, query.WorkGroup, query.Description);
}
