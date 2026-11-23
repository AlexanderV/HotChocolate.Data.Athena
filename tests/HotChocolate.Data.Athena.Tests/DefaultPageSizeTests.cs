using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;

namespace HotChocolate.Data.Athena.Tests;

// HC-01: the page size of a field with pages when the client sends none
public class DefaultPageSizeTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => new AthenaResultSet(["id"], [["e-1"], ["e-2"]])
    };

    [Fact]
    public async Task A_connection_without_first_has_the_DefaultPageSize_of_the_field()
    {
        await ExecuteAsync("{ twenty { nodes { id } } }");

        Assert.Equal("""SELECT "id" FROM "events" ORDER BY "id" ASC LIMIT 21""", _runner.Sql);
    }

    [Fact]
    public async Task A_connection_without_first_has_the_default_of_Hot_Chocolate_when_nobody_sets_one()
    {
        await ExecuteAsync("{ plain { nodes { id } } }");

        Assert.Equal("""SELECT "id" FROM "events" ORDER BY "id" ASC LIMIT 11""", _runner.Sql);
    }

    [Fact]
    public async Task First_of_the_client_wins()
    {
        await ExecuteAsync("{ twenty(first: 3) { nodes { id } } }");

        Assert.Equal("""SELECT "id" FROM "events" ORDER BY "id" ASC LIMIT 4""", _runner.Sql);
    }

    [Fact]
    public async Task Last_of_the_client_wins_and_the_default_is_not_added_to_it()
    {
        await ExecuteAsync("{ twenty(last: 3) { nodes { id } } }");

        Assert.Equal("""SELECT "id" FROM "events" ORDER BY "id" DESC LIMIT 4""", _runner.Sql);
    }

    [Fact]
    public async Task The_default_is_cut_at_MaxLimit()
    {
        await ExecuteAsync("{ twenty { nodes { id } } }", o => { o.MaxLimit = 5; o.DefaultLimit = 5; });

        Assert.Equal("""SELECT "id" FROM "events" ORDER BY "id" ASC LIMIT 6""", _runner.Sql);
    }

    [Fact]
    public async Task An_offset_page_without_take_has_the_DefaultPageSize_of_the_field()
    {
        await ExecuteAsync("{ twentyPage { items { id } } }");

        Assert.Equal("""SELECT "id" FROM "events" ORDER BY "id" ASC LIMIT 21""", _runner.Sql);
    }

    [Fact]
    public async Task Take_of_the_client_wins_on_an_offset_page()
    {
        await ExecuteAsync("{ twentyPage(take: 4) { items { id } } }");

        Assert.Equal("""SELECT "id" FROM "events" ORDER BY "id" ASC LIMIT 5""", _runner.Sql);
    }

    [Fact]
    public async Task A_list_has_no_pages_and_keeps_DefaultLimit()
    {
        await ExecuteAsync("{ list { id } }", o => o.DefaultLimit = 30);

        Assert.Equal("""SELECT "id" FROM "events" LIMIT 30""", _runner.Sql);
    }

    private async Task ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner, configure);

        Assert.DoesNotContain("\"errors\"", json);
    }

    public class Event
    {
        public string Id { get; set; } = string.Empty;
    }

    public class Query
    {
        [UsePaging(DefaultPageSize = 20)]
        public Task<Connection<Event>> GetTwenty(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToConnectionAsync(context, cancellationToken);

        [UsePaging]
        public Task<Connection<Event>> GetPlain(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToConnectionAsync(context, cancellationToken);

        [UseOffsetPaging(DefaultPageSize = 20)]
        public Task<CollectionSegment<Event>> GetTwentyPage(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Event>("events").ToCollectionSegmentAsync(context, cancellationToken);

        [UseAthenaArguments]
        public IExecutable<Event> GetList(IResolverContext context) => context.AthenaQuery<Event>("events");
    }
}
