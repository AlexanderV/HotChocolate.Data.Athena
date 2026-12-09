using Amazon.Athena;
using Amazon.Athena.Model;

namespace HotChocolate.Data.Athena;

public sealed partial class AthenaQueryRunner : IAthenaPartitionRunner
{
    /// <inheritdoc />
    public async Task<AthenaPartitionTable> GetPartitionTableAsync(AthenaTable table, string? principal, CancellationToken cancellationToken = default)
    {
        if ((table.Database ?? _options.Database) is not { } database)
        {
            throw new GraphQLException(ErrorBuilder.New()
                .SetMessage($"The table `{table.Name}` has no database: name it in the table or set {nameof(AthenaOptions)}.{nameof(AthenaOptions.Database)}.")
                .SetCode(AthenaErrorCodes.InvalidValue)
                .Build());
        }

        using var lease = Rent(principal);

        try
        {
            var response = await InvokeAsync(
                AthenaApiCall.Other,
                () => lease.Client.GetTableMetadataAsync(
                    new GetTableMetadataRequest
                    {
                        CatalogName = table.Catalog ?? _options.Catalog ?? "AwsDataCatalog",
                        DatabaseName = database,
                        TableName = table.Name,
                        WorkGroup = _options.WorkGroup
                    },
                    cancellationToken),
                cancellationToken);

            return CreatePartitionTable(response.TableMetadata);
        }
        catch (AmazonAthenaException ex)
        {
            throw RequestFailed(ex);
        }
    }

    private static AthenaPartitionTable CreatePartitionTable(TableMetadata? metadata)
    {
        var parameters = metadata?.Parameters ?? [];
        var enabled = parameters.TryGetValue("projection.enabled", out var flag) && string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase);

        return new AthenaPartitionTable(
            [.. (metadata?.PartitionKeys ?? []).Select(key => new AthenaPartitionColumn(
                key.Name,
                key.Type,
                enabled ? CreateProjection(parameters, key.Name) : null))],
            parameters.TryGetValue("table_type", out var type) && string.Equals(type, "ICEBERG", StringComparison.OrdinalIgnoreCase),
            enabled,
            parameters.GetValueOrDefault("storage.location.template"))
        {
            Parameters = new Dictionary<string, string>(parameters, StringComparer.OrdinalIgnoreCase)
        };
    }

    private static AthenaPartitionProjection? CreateProjection(IDictionary<string, string> parameters, string column)
    {
        string? Get(string name) => parameters.TryGetValue($"projection.{column}.{name}", out var value) ? value : null;

        return Get("type") is not { } type
            ? null
            : new AthenaPartitionProjection(
                type,
                Get("range"),
                Get("values") is { } values ? [.. values.Split(',').Select(v => v.Trim())] : null,
                Get("format"),
                Get("interval"),
                Get("interval.unit"),
                int.TryParse(Get("digits"), out var digits) ? digits : null);
    }
}
