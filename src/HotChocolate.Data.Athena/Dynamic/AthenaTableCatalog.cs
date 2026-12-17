using System.Collections.Concurrent;
using Amazon.Athena;
using Amazon.Athena.Model;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Reads the definitions of the tables from the data catalog (Glue) with the API of Athena: <c>GetTableMetadata</c>,
/// <c>ListTableMetadata</c>, <c>ListDatabases</c>. No query is run and nothing is scanned (HC-10).
/// </summary>
public interface IAthenaTableCatalog
{
    /// <summary>
    /// The definition of the table, kept for <see cref="AthenaOptions.CatalogCacheTime"/>. A table without a database is in
    /// <see cref="AthenaOptions.Database"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The table has no database, or the catalog does not give it, or none of its columns has a type the library reads.</exception>
    Task<AthenaTableDefinition> GetTableAsync(AthenaTable table, CancellationToken cancellationToken = default);

    /// <summary>
    /// The definitions of the tables of a database, read from the catalog every time. A table that has no column of a type the library
    /// reads is not in the list.
    /// </summary>
    /// <param name="database">The database; by default <see cref="AthenaOptions.Database"/>.</param>
    /// <param name="catalog">The data catalog; by default <see cref="AthenaOptions.Catalog"/>.</param>
    /// <param name="cancellationToken">Cancels the reading.</param>
    Task<IReadOnlyList<AthenaTableDefinition>> ListTablesAsync(string? database = null, string? catalog = null, CancellationToken cancellationToken = default);

    /// <summary>The names of the databases of the data catalog.</summary>
    Task<IReadOnlyList<string>> ListDatabasesAsync(string? catalog = null, CancellationToken cancellationToken = default);

    /// <summary>Forgets what was read, so that the next call reads the catalog again.</summary>
    void Invalidate();
}

internal sealed class AthenaTableCatalog(
    IAmazonAthena client,
    IOptions<AthenaOptions> options,
    TimeProvider? time = null) : IAthenaTableCatalog
{
    private const string DefaultCatalog = "AwsDataCatalog";

    // The page size the API allows.
    private const int PageSize = 50;

    private readonly AthenaOptions _options = options.Value;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<AthenaTable, (DateTimeOffset At, Lazy<Task<AthenaTableDefinition>> Definition)> _tables = new();

    public async Task<AthenaTableDefinition> GetTableAsync(AthenaTable table, CancellationToken cancellationToken = default)
    {
        var resolved = Resolve(table);
        var now = _time.GetUtcNow();

        if (_options.CatalogCacheTime > TimeSpan.Zero
            && _tables.TryGetValue(resolved, out var known)
            && now - known.At < _options.CatalogCacheTime
            && !known.Definition.Value.IsFaulted)
        {
            return await known.Definition.Value.WaitAsync(cancellationToken);
        }

        var entry = (At: now, Definition: new Lazy<Task<AthenaTableDefinition>>(() => ReadAsync(resolved, CancellationToken.None)));

        _tables[resolved] = entry;

        return await entry.Definition.Value.WaitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AthenaTableDefinition>> ListTablesAsync(string? database = null, string? catalog = null, CancellationToken cancellationToken = default)
    {
        database ??= _options.Database
            ?? throw new InvalidOperationException($"Name the database, or set {nameof(AthenaOptions)}.{nameof(AthenaOptions.Database)}.");
        catalog ??= _options.Catalog;

        var definitions = new List<AthenaTableDefinition>();
        string? token = null;

        do
        {
            var response = await Call(
                () => client.ListTableMetadataAsync(
                    new ListTableMetadataRequest
                    {
                        CatalogName = catalog ?? DefaultCatalog,
                        DatabaseName = database,
                        WorkGroup = _options.WorkGroup,
                        MaxResults = PageSize,
                        NextToken = token
                    },
                    cancellationToken),
                $"The tables of the database `{database}`");

            foreach (var metadata in response.TableMetadataList ?? [])
            {
                if (Define(new AthenaTable(metadata.Name, database, catalog), metadata) is { } definition)
                {
                    definitions.Add(definition);
                }
            }

            token = response.NextToken;
        }
        while (token is not null);

        return definitions;
    }

    public async Task<IReadOnlyList<string>> ListDatabasesAsync(string? catalog = null, CancellationToken cancellationToken = default)
    {
        var names = new List<string>();
        string? token = null;

        do
        {
            var response = await Call(
                () => client.ListDatabasesAsync(
                    new ListDatabasesRequest
                    {
                        CatalogName = catalog ?? _options.Catalog ?? DefaultCatalog,
                        WorkGroup = _options.WorkGroup,
                        MaxResults = PageSize,
                        NextToken = token
                    },
                    cancellationToken),
                "The databases of the catalog");

            names.AddRange((response.DatabaseList ?? []).Select(d => d.Name));
            token = response.NextToken;
        }
        while (token is not null);

        return names;
    }

    public void Invalidate() => _tables.Clear();

    private AthenaTable Resolve(AthenaTable table)
        => table.Database is not null || _options.Database is null
            ? table
            : new AthenaTable(table.Name, _options.Database, table.Catalog ?? _options.Catalog);

    private async Task<AthenaTableDefinition> ReadAsync(AthenaTable table, CancellationToken cancellationToken)
    {
        if (table.Database is null)
        {
            throw new InvalidOperationException(
                $"The table `{table.Name}` has no database: name it in the table or set {nameof(AthenaOptions)}.{nameof(AthenaOptions.Database)}.");
        }

        var response = await Call(
            () => client.GetTableMetadataAsync(
                new GetTableMetadataRequest
                {
                    CatalogName = table.Catalog ?? _options.Catalog ?? DefaultCatalog,
                    DatabaseName = table.Database,
                    TableName = table.Name,
                    WorkGroup = _options.WorkGroup
                },
                cancellationToken),
            $"The table `{table.Database}.{table.Name}`");

        return Define(table, response.TableMetadata)
            ?? throw new InvalidOperationException($"The table `{table.Database}.{table.Name}` has no column of a type the library reads.");
    }

    private static AthenaTableDefinition? Define(AthenaTable table, TableMetadata? metadata)
    {
        if (metadata is null)
        {
            return null;
        }

        try
        {
            return AthenaTableDefinition.FromMetadata(table, metadata);
        }
        catch (ArgumentException)
        {
            // No column the library reads.
            return null;
        }
    }

    private static async Task<T> Call<T>(Func<Task<T>> call, string what)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (ex is AmazonAthenaException)
        {
            throw new InvalidOperationException($"{what} could not be read from the catalog: {ex.Message}", ex);
        }
    }
}
