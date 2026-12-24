using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// SEC-17
public class FactoryColumnAuthorizationTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.StartsWith("SELECT count(*)")
            ? new AthenaResultSet(["_col0"], [["1"]])
            : new AthenaResultSet(["id", "kind"], [["e-1", "click"]])
    };

    [Fact]
    public async Task Forbidden_columns_are_left_out_of_a_factory_query()
    {
        var events = await Factory<NoSecrets>().Query<Event>("events").ToListAsync();

        Assert.Equal("""SELECT "id", "kind" FROM "events" LIMIT 100""", _runner.Sql);
        Assert.Null(Assert.Single(events).Secret);
    }

    [Fact]
    public async Task Without_an_authorizer_all_columns_are_read()
    {
        using var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway()
            .BuildServiceProvider();

        await services.CreateScope().ServiceProvider.GetRequiredService<IAthenaQueryFactory>().Query<Event>("events").ToListAsync();

        Assert.Equal("""SELECT "id", "kind", "secret" FROM "events" LIMIT 100""", _runner.Sql);
    }

    // Row filters and the predicates of the server belong to the server: it may restrict by any column.
    [Fact]
    public async Task Server_predicates_may_use_a_forbidden_column()
    {
        await Factory<NoSecrets>(s => s.AddAthenaRowFilter<Event>((filter, _) => filter.Where(e => e.Secret, "s-1")))
            .Query<Event>("events")
            .WhereIn(e => e.Secret, ["s-1", "s-2"])
            .ToListAsync();

        Assert.Equal(
            """SELECT "id", "kind" FROM "events" WHERE "secret" = 's-1' AND "secret" IN ('s-1', 's-2') LIMIT 100""",
            _runner.Sql);
    }

    // A loader groups the rows by a key the user may not see.
    [Fact]
    public async Task The_server_can_read_a_column_for_itself()
    {
        await Factory<NoSecrets>().Query<Event>("events").Include(e => e.Secret).ToListAsync();

        Assert.Equal("""SELECT "id", "kind", "secret" FROM "events" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task Including_a_selected_column_changes_nothing()
    {
        await Factory<NoSecrets>().Query<Event>("events").Include(e => e.Kind).ToListAsync();

        Assert.Equal("""SELECT "id", "kind" FROM "events" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task Rows_are_counted_and_paged_without_the_forbidden_columns()
    {
        var factory = Factory<NoSecrets>();

        await factory.Query<Event>("events").CountAsync();
        Assert.Equal("""SELECT count(*) FROM "events" """.Trim(), _runner.Sql);

        await factory.Query<Event>("events").ToConnectionAsync(e => e.Id, first: 2, after: null);
        Assert.Equal("""SELECT "id", "kind" FROM "events" ORDER BY "id" ASC LIMIT 3""", _runner.Sql);
    }

    [Fact]
    public void An_entity_without_a_readable_column_is_refused()
    {
        var exception = Assert.ThrowsAny<GraphQLException>(() => Factory<Nothing>().Query<Event>("events"));

        Assert.Equal(AthenaErrorCodes.ColumnForbidden, exception.Errors[0].Code);
        Assert.Empty(_runner.Statements);
    }

    // The authorizer usually depends on the user: it is resolved from the scope of the request.
    [Fact]
    public async Task The_authorizer_of_the_request_is_asked()
    {
        using var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddScoped<IAthenaColumnAuthorizer, PerRequest>()
            .AddAthenaGateway()
            .BuildServiceProvider();

        using var scope = services.CreateScope();
        var authorizer = (PerRequest)scope.ServiceProvider.GetRequiredService<IAthenaColumnAuthorizer>();
        authorizer.Forbidden = nameof(Event.Kind);

        await scope.ServiceProvider.GetRequiredService<IAthenaQueryFactory>().Query<Event>("events").ToListAsync();

        Assert.Equal("""SELECT "id", "secret" FROM "events" LIMIT 100""", _runner.Sql);
        Assert.Equal([AthenaColumnUsage.Select], authorizer.Usages.Distinct());
    }

    private IAthenaQueryFactory Factory<TAuthorizer>(Action<IServiceCollection>? configure = null)
        where TAuthorizer : class, IAthenaColumnAuthorizer
    {
        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddSingleton<IAthenaColumnAuthorizer, TAuthorizer>()
            .AddAthenaGateway();

        configure?.Invoke(services);

        return services.BuildServiceProvider().CreateScope().ServiceProvider.GetRequiredService<IAthenaQueryFactory>();
    }

    public sealed class NoSecrets : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, PropertyInfo property, AthenaColumnUsage usage)
            => property.Name != nameof(Event.Secret);
    }

    public sealed class Nothing : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, PropertyInfo property, AthenaColumnUsage usage) => false;
    }

    public sealed class PerRequest : IAthenaColumnAuthorizer
    {
        public string? Forbidden { get; set; }

        public List<AthenaColumnUsage> Usages { get; } = [];

        public bool IsAllowed(Type entityType, PropertyInfo property, AthenaColumnUsage usage)
        {
            Usages.Add(usage);
            return property.Name != Forbidden;
        }
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;

        public string? Kind { get; set; }

        public string? Secret { get; set; }
    }
}
