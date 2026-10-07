using System.Net.Http.Json;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using HotChocolate.Execution;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

/// <summary>
/// Starts Trino, the engine behind Athena v3, and fills the <c>memory</c> catalog with test data.
/// </summary>
public sealed class TrinoFixture : IAsyncLifetime
{
    private readonly IContainer _container = new ContainerBuilder("trinodb/trino:435")
        .WithPortBinding(8080, assignRandomHostPort: true)
        .Build();

    public TrinoQueryRunner Runner { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();

        Runner = new TrinoQueryRunner(new HttpClient
        {
            BaseAddress = new Uri($"http://{_container.Hostname}:{_container.GetMappedPublicPort(8080)}")
        });

        await WaitUntilReadyAsync();

        await Runner.ExecuteAsync(
            """
            CREATE TABLE memory.default.orders (
                id varchar,
                day varchar,
                customer varchar,
                amount decimal(10, 2),
                qty integer,
                created timestamp(3),
                tags array(varchar),
                address row(city varchar, zip integer),
                lines array(row(sku varchar, qty integer))
            )
            """);

        await CreateCustomersAsync();

        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.orders VALUES
            ('o-1', '2024-01-15', 'acme',   10.50, 1, TIMESTAMP '2024-01-15 10:30:00.000', ARRAY['new', 'vip'], ROW('Kyiv', 1001),  ARRAY[ROW('s-1', 2)]),
            ('o-2', '2024-01-15', 'acme',   20.00, 5, TIMESTAMP '2024-01-15 11:00:00.000', ARRAY['new'],        ROW('Lviv', 79000), ARRAY[ROW('s-2', 1), ROW('s-3', 7)]),
            ('o-3', '2024-01-16', 'globex',  7.25, 2, TIMESTAMP '2024-01-16 09:00:00.000', ARRAY[],             ROW('Kyiv', 1002),  ARRAY[]),
            ('o-4', '2024-01-16', NULL,     99.99, 9, TIMESTAMP '2024-01-16 23:59:59.000', ARRAY['50%_off'],    NULL,               ARRAY[ROW('s-1', 1)]),
            ('o-5', '2024-01-17', 'it''s',   1.00, 3, TIMESTAMP '2024-01-17 00:00:00.000', NULL,                ROW('Odesa', 65000), NULL)
            """);
    }

    private async Task CreateCustomersAsync()
    {
        await Runner.ExecuteAsync("CREATE TABLE memory.default.customers (id varchar, name varchar, tier integer)");
        await Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.customers VALUES
            ('acme', 'Acme Corp', 1), ('globex', 'Globex', 2), ('initech', 'Initech', 3)
            """);
    }

    public async Task DisposeAsync() => await _container.DisposeAsync();

    public async Task<JsonElement> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
    {
        var executor = await new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(Runner)
            .AddAthenaGateway(configure)
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddSorting()
            .BuildRequestExecutorAsync();

        var json = (await executor.ExecuteAsync(query)).ToJson();
        var document = JsonDocument.Parse(json);

        Assert.False(document.RootElement.TryGetProperty("errors", out _), json);
        return document.RootElement.GetProperty("data");
    }

    // The port answers before the engine accepts queries.
    private async Task WaitUntilReadyAsync()
    {
        var deadline = DateTime.UtcNow.AddMinutes(3);

        while (true)
        {
            try
            {
                await Runner.ExecuteAsync("SELECT 1");
                return;
            }
            catch (Exception) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(1000);
            }
        }
    }
}

/// <summary>
/// Runs statements through the REST API of Trino and returns the values as text, like Athena does.
/// </summary>
public sealed class TrinoQueryRunner(HttpClient client) : IAthenaQueryRunner
{
    public List<string> Statements { get; } = [];

    /// <summary>The number of statements that came with execution parameters.</summary>
    public int Parameterized;

    public async Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
    {
        lock (Statements)
        {
            Statements.Add(statement.Sql);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/statement")
        {
            Content = new StringContent(ToTrinoSql(statement))
        };
        request.Headers.Add("X-Trino-User", "test");

        using var response = await client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        var columns = new List<string>();
        var rows = new List<IReadOnlyList<string?>>();
        var page = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);

        while (true)
        {
            if (page.TryGetProperty("error", out var error))
            {
                throw new GraphQLException($"Trino: {error.GetProperty("message").GetString()}\n{statement.Sql}");
            }

            if (columns.Count == 0 && page.TryGetProperty("columns", out var pageColumns))
            {
                columns.AddRange(pageColumns.EnumerateArray().Select(c => c.GetProperty("name").GetString()!));
            }

            if (page.TryGetProperty("data", out var data))
            {
                rows.AddRange(data.EnumerateArray().Select(row => row.EnumerateArray().Select(ToText).ToArray()));
            }

            if (!page.TryGetProperty("nextUri", out var nextUri))
            {
                return new AthenaResultSet(columns, rows);
            }

            page = await client.GetFromJsonAsync<JsonElement>(nextUri.GetString(), cancellationToken);
        }
    }

    // Athena binds the parameters itself; EXECUTE IMMEDIATE is the same binding in Trino.
    private string ToTrinoSql(AthenaStatement statement)
    {
        if (statement.Parameters.Count == 0)
        {
            return statement.Sql;
        }

        Interlocked.Increment(ref Parameterized);

        var text = statement.Sql.Replace("'", "''");
        return $"EXECUTE IMMEDIATE '{text}' USING {string.Join(", ", statement.Parameters)}";
    }

    private static string? ToText(JsonElement value)
        => value.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => value.GetString(),
            _ => value.GetRawText()
        };
}

[CollectionDefinition(Name)]
public sealed class TrinoCollection : ICollectionFixture<TrinoFixture>
{
    public const string Name = "Trino";
}
