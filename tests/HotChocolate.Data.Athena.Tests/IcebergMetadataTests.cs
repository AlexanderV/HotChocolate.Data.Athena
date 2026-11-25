using HotChocolate.Execution;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// SRC-16
public class IcebergMetadataTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.Contains("snapshots")
            ? new AthenaResultSet(
                ["committed_at", "snapshot_id", "parent_id", "operation"],
                [["2024-01-15 10:30:00.000 UTC", "101", null, "append"], ["2024-01-16 09:00:00.000 UTC", "102", "101", "overwrite"]])
            : sql.Contains("files")
                ? new AthenaResultSet(
                    ["content", "file_path", "file_format", "record_count", "file_size_in_bytes"],
                    [["0", "s3://lake/a.parquet", "PARQUET", "3", "1024"]])
                : new AthenaResultSet([], [])
    };

    [Fact]
    public async Task The_snapshots_of_the_table_are_a_field()
    {
        var json = await ExecuteAsync(
            o => o.IcebergMetadata = AthenaIcebergMetadata.Snapshots,
            "{ eventsSnapshots { snapshotId parentId operation committedAt } }");

        Assert.Equal(
            """SELECT "snapshot_id", "parent_id", "operation", "committed_at" FROM "lake"."events$snapshots" LIMIT 100""",
            _runner.Sql);
        Assert.Contains("\"snapshotId\": 102", json);
        Assert.Contains("\"parentId\": 101", json);
        Assert.Contains("\"operation\": \"overwrite\"", json);
    }

    [Fact]
    public async Task The_client_filters_sorts_and_pages_it_like_any_list()
    {
        await ExecuteAsync(
            o => o.IcebergMetadata = AthenaIcebergMetadata.Snapshots,
            """{ eventsSnapshots(where: { operation: { eq: "append" } }, order: [{ committedAt: DESC }], skip: 0, take: 5) { snapshotId } }""");

        Assert.Contains("""WHERE "operation" = 'append' ORDER BY "committed_at" DESC""", _runner.Sql);
        Assert.Contains("LIMIT 5", _runner.Sql);
    }

    [Fact]
    public async Task The_files_are_read_from_their_table()
    {
        var json = await ExecuteAsync(
            o => o.IcebergMetadata = AthenaIcebergMetadata.Files,
            "{ eventsFiles { filePath recordCount fileSizeInBytes } }");

        Assert.Contains("""FROM "lake"."events$files" """.Trim(), _runner.Sql);
        Assert.Contains("\"filePath\": \"s3://lake/a.parquet\"", json);
    }

    [Fact]
    public async Task Only_the_tables_the_server_named_are_in_the_schema()
    {
        var executor = await CreateExecutorAsync(o => o.IcebergMetadata = AthenaIcebergMetadata.Snapshots | AthenaIcebergMetadata.History);
        var fields = executor.Schema.QueryType.Fields.Select(f => f.Name).ToArray();

        Assert.Contains("eventsSnapshots", fields);
        Assert.Contains("eventsHistory", fields);
        Assert.DoesNotContain("eventsFiles", fields);
        Assert.DoesNotContain("eventsManifests", fields);
        Assert.DoesNotContain("eventsRefs", fields);
    }

    [Fact]
    public async Task Without_a_request_there_is_no_metadata_in_the_schema()
    {
        var executor = await CreateExecutorAsync(_ => { });

        Assert.DoesNotContain(executor.Schema.QueryType.Fields, f => f.Name.StartsWith("eventsS", StringComparison.Ordinal) || f.Name == "eventsFiles");
    }

    [Fact]
    public async Task The_metadata_can_be_the_only_fields_of_the_entity()
    {
        var executor = await CreateExecutorAsync(o =>
        {
            o.Fields = AthenaEntityFields.None;
            o.IcebergMetadata = AthenaIcebergMetadata.All;
        });

        Assert.Equal(
            ["eventsFiles", "eventsHistory", "eventsManifests", "eventsRefs", "eventsSnapshots"],
            executor.Schema.QueryType.Fields.Select(f => f.Name).Where(n => n.StartsWith("events", StringComparison.Ordinal)).Order().ToArray());
    }

    [Fact]
    public async Task A_column_the_user_may_not_read_is_forbidden_in_the_metadata_too()
    {
        var json = await ExecuteAsync(
            o => o.IcebergMetadata = AthenaIcebergMetadata.Files,
            "{ eventsFiles { filePath recordCount } }",
            configureServices: services => services.AddSingleton<IAthenaColumnAuthorizer>(new DenyPaths()),
            expectErrors: true);

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_table_of_the_entity_has_to_be_an_iceberg_table()
    {
        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner).AddAthenaGateway();

        await TestGateway.BuildAsync(services
            .AddGraphQLServer()
            .AddQueryType(d => d.Name("Query").Field("noop").Resolve(_ => 1))
            .AddAthenaFiltering()
            .AddSorting()
            .AddAthenaEntity<Event>("events", "lake.events", o => o.IcebergMetadata = AthenaIcebergMetadata.Snapshots));

        var registration = services.BuildServiceProvider().GetServices<AthenaTableRegistration>().Single();

        Assert.True(registration.TimeTravel);
    }

    [Fact]
    public void The_table_of_a_metadata_kind_is_named_beside_the_table()
    {
        var table = new AthenaTable("events", "lake", "cat").Metadata("snapshots");

        Assert.Equal("\"cat\".\"lake\".\"events$snapshots\"", table.ToSql());
    }

    // ---- support

    private Task<IRequestExecutor> CreateExecutorAsync(Action<AthenaEntityOptions> configure, Action<IServiceCollection>? configureServices = null)
    {
        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);
        configureServices?.Invoke(services);

        return TestGateway.BuildAsync(services
            .AddAthenaGateway()
            .AddGraphQLServer()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddQueryType(d => d.Name("Query").Field("noop").Resolve(_ => 1))
            .AddAthenaFiltering()
            .AddSorting()
            .AddAthenaEntity<Event>("events", "lake.events", o =>
            {
                o.Fields = AthenaEntityFields.List;
                configure(o);
            }));
    }

    private async Task<string> ExecuteAsync(
        Action<AthenaEntityOptions> configure,
        string query,
        Action<IServiceCollection>? configureServices = null,
        bool expectErrors = false)
    {
        var json = (await (await CreateExecutorAsync(configure, configureServices)).ExecuteAsync(query)).ToJson();

        if (!expectErrors)
        {
            Assert.False(json.Contains("\"errors\""), json);
        }

        return json;
    }

    private sealed class DenyPaths : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, System.Reflection.PropertyInfo member, AthenaColumnUsage usage)
            => !(entityType == typeof(AthenaIcebergFile) && member.Name == nameof(AthenaIcebergFile.FilePath));
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;
    }
}
