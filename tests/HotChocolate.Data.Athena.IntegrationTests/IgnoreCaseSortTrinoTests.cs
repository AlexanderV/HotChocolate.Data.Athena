using System.Text.Json;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// FLT-20: sorting text without regard to case, on Trino 435. The people have the names bob, Bob, Alice, alice, ALICE, carl, Émile, émile,
// Zed, zed, NULL and _x (ids 1 to 12); employers 1 to 3 are beta, Acme and ALPHA (the people of id 1 to 8 work for 1, 9 and 10 for 2,
// 11 and 12 for 3). The binary order of the engine puts every upper case letter before every lower case one.
[Collection(TrinoCollection.Name)]
public class IgnoreCaseSortTrinoTests(TrinoFixture trino) : IAsyncLifetime
{
    public class IcPerson
    {
        public int Id { get; set; }

        public string? Name { get; set; }

        public int? EmployerId { get; set; }

        [AthenaRelation("memory.default.ic_employers", nameof(EmployerId), nameof(IcEmployer.Id), Join = true)]
        public IcEmployer? Employer { get; set; }
    }

    public class IcEmployer
    {
        public int Id { get; set; }

        public string Title { get; set; } = "";

        [AthenaRelation("memory.default.ic_people", nameof(Id), nameof(IcPerson.EmployerId), AllowFullScan = true)]
        [UsePaging]
        [UseSorting]
        public Connection<IcPerson> Staff { get; set; } = null!;
    }

    public class IcTag
    {
        [AthenaKey]
        public string Code { get; set; } = "";

        public int Weight { get; set; }
    }

    public class IcPlace
    {
        public int Id { get; set; }

        public IcLocation? Loc { get; set; }
    }

    public class IcLocation
    {
        public string? City { get; set; }

        public int Zip { get; set; }
    }

    public class IcCode
    {
        public int Id { get; set; }

        public string? Code { get; set; }
    }

    public class IcNameTally
    {
        public string? Name { get; set; }

        public long Total { get; set; }
    }

    [ExtendObjectType(typeof(Query))]
    public class Fields
    {
        [UseSorting]
        public IExecutable<IcPerson> GetIcPeople(IResolverContext context) => context.AthenaQuery<IcPerson>("memory.default.ic_people");

        [UsePaging]
        [UseSorting]
        public Task<Connection<IcPerson>> GetIcPeoplePages(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<IcPerson>("memory.default.ic_people").ToConnectionAsync(context, cancellationToken);

        [UseSorting]
        public IExecutable<IcPerson> GetIcNames(IResolverContext context) => context.AthenaQuery<IcPerson>("memory.default.ic_people").Distinct();

        [UsePaging]
        [UseSorting]
        public Task<Connection<IcPerson>> GetIcNamePages(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<IcPerson>("memory.default.ic_people").Distinct().ToConnectionAsync(context, cancellationToken);

        [UsePaging]
        [UseSorting]
        public Task<Connection<IcTag>> GetIcTagPages(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<IcTag>("memory.default.ic_tags").ToConnectionAsync(context, cancellationToken);

        [UseSorting]
        public IExecutable<IcPlace> GetIcPlaces(IResolverContext context) => context.AthenaQuery<IcPlace>("memory.default.ic_places");

        [UsePaging]
        [UseSorting]
        public Task<Connection<IcPlace>> GetIcPlacePages(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<IcPlace>("memory.default.ic_places").ToConnectionAsync(context, cancellationToken);

        [UseFiltering]
        [UseSorting]
        public IExecutable<IcEmployer> GetIcEmployers(IResolverContext context) => context.AthenaQuery<IcEmployer>("memory.default.ic_employers");

        [UseSorting]
        public IExecutable<IcNameTally> GetIcNameTally(IResolverContext context)
            => context.AthenaAggregate<IcPerson, IcNameTally>(
                "memory.default.ic_people",
                b => b.Key(t => t.Name, p => p.Name).Count(t => t.Total));

        [UsePaging]
        [UseSorting]
        public Task<Connection<IcCode>> GetIcCodePages(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<IcCode>("memory.default.ic_codes").ToConnectionAsync(context, cancellationToken);

        [UseSorting]
        [AthenaSettings(DefaultOrder = "Name DESC NULLS FIRST IGNORE CASE, Id")]
        public IExecutable<IcPerson> GetIcDefaulted(IResolverContext context) => context.AthenaQuery<IcPerson>("memory.default.ic_people");
    }

    public async Task InitializeAsync()
    {
        foreach (var table in new[] { "ic_people", "ic_employers", "ic_tags", "ic_places", "ic_codes" })
        {
            await trino.Runner.ExecuteAsync($"DROP TABLE IF EXISTS memory.default.{table}");
        }

        await trino.Runner.ExecuteAsync("CREATE TABLE memory.default.ic_people (id integer, name varchar, employerid integer)");
        await trino.Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.ic_people VALUES
            (1, 'bob', 1), (2, 'Bob', 1), (3, 'Alice', 1), (4, 'alice', 1), (5, 'ALICE', 1), (6, 'carl', 1),
            (7, 'Émile', 1), (8, 'émile', 1), (9, 'Zed', 2), (10, 'zed', 2), (11, NULL, 3), (12, '_x', 3)
            """);
        await trino.Runner.ExecuteAsync("CREATE TABLE memory.default.ic_employers (id integer, title varchar)");
        await trino.Runner.ExecuteAsync("INSERT INTO memory.default.ic_employers VALUES (1, 'beta'), (2, 'Acme'), (3, 'ALPHA')");
        await trino.Runner.ExecuteAsync("CREATE TABLE memory.default.ic_tags (code varchar, weight integer)");
        await trino.Runner.ExecuteAsync("INSERT INTO memory.default.ic_tags VALUES ('a', 1), ('A', 2), ('b', 3), ('B', 4), ('c', 5), ('C', 6)");
        await trino.Runner.ExecuteAsync("CREATE TABLE memory.default.ic_places (id integer, loc ROW(city varchar, zip integer))");
        await trino.Runner.ExecuteAsync(
            """
            INSERT INTO memory.default.ic_places VALUES
            (1, ROW('kyiv', 1)), (2, ROW('Lviv', 2)), (3, ROW('Kyiv', 3)), (4, ROW('lviv', 4)), (5, NULL), (6, ROW('Odesa', 6))
            """);
        await trino.Runner.ExecuteAsync("CREATE TABLE memory.default.ic_codes (id integer, code char(4))");
        await trino.Runner.ExecuteAsync("INSERT INTO memory.default.ic_codes VALUES (1, 'ab'), (2, 'AB'), (3, 'Ac'), (4, 'b'), (5, 'B'), (6, NULL)");
    }

    public async Task DisposeAsync()
    {
        foreach (var table in new[] { "ic_people", "ic_employers", "ic_tags", "ic_places", "ic_codes" })
        {
            await trino.Runner.ExecuteAsync($"DROP TABLE IF EXISTS memory.default.{table}");
        }
    }

    private Task<JsonElement> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
        => trino.ExecuteAsync(query, configure, configureSchema: schema => schema.AddTypeExtension<Fields>());

    private static List<int> Ids(JsonElement data, string field, string node = "")
        => (node.Length == 0 ? data.GetProperty(field) : data.GetProperty(field).GetProperty(node))
            .EnumerateArray().Select(row => row.GetProperty("id").GetInt32()).ToList();

    private async Task<List<int>> AllAsync(string order)
        => Ids(await ExecuteAsync($"{{ icPeople(order: [{order}]) {{ id }} }}"), "icPeople");

    private async Task<List<int>> WalkAsync(string field, string order, bool backward, int size = 2, string where = "")
    {
        var ids = new List<int>();
        string? cursor = null;

        for (var page = 0; page < 20; page++)
        {
            var position = cursor is null ? "" : backward ? $", before: \"{cursor}\"" : $", after: \"{cursor}\"";
            var data = await ExecuteAsync(
                $"{{ {field}({(backward ? "last" : "first")}: {size}{position}, order: [{order}]{where}) "
                + "{ nodes { id } pageInfo { hasNextPage hasPreviousPage startCursor endCursor } } }");
            var connection = data.GetProperty(field);
            var rows = connection.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("id").GetInt32()).ToList();
            var info = connection.GetProperty("pageInfo");

            ids.InsertRange(backward ? 0 : ids.Count, rows);

            if (!info.GetProperty(backward ? "hasPreviousPage" : "hasNextPage").GetBoolean())
            {
                return ids;
            }

            cursor = info.GetProperty(backward ? "startCursor" : "endCursor").GetString();
        }

        throw new InvalidOperationException("The pages do not end.");
    }

    // ---- what the engine does with case

    [Fact]
    public async Task The_engine_orders_text_by_its_bytes_and_the_lower_case_groups_the_variants()
    {
        // The order of the engine: every upper case letter before every lower case one, `_` in between, accents last.
        Assert.Equal([5, 3, 2, 9, 12, 4, 1, 6, 10, 7, 8, 11], await AllAsync("{ name: ASC }, { id: ASC }"));

        // Ignoring the case brings the variants of one name together; the ones that tie are told apart by the id.
        Assert.Equal([12, 3, 4, 5, 1, 2, 6, 9, 10, 7, 8, 11], await AllAsync("{ name: ASC_IGNORE_CASE }, { id: ASC }"));
        Assert.Contains("""ORDER BY lower("name") ASC, "id" ASC""", trino.Runner.Statements[^1]);
    }

    [Theory]
    [InlineData("ASC_IGNORE_CASE", "12,3,4,5,1,2,6,9,10,7,8,11")]
    [InlineData("DESC_IGNORE_CASE", "7,8,9,10,6,1,2,3,4,5,12,11")]
    [InlineData("ASC_NULLS_FIRST_IGNORE_CASE", "11,12,3,4,5,1,2,6,9,10,7,8")]
    [InlineData("DESC_NULLS_FIRST_IGNORE_CASE", "11,7,8,9,10,6,1,2,3,4,5,12")]
    [InlineData("ASC_NULLS_LAST_IGNORE_CASE", "12,3,4,5,1,2,6,9,10,7,8,11")]
    [InlineData("DESC_NULLS_LAST_IGNORE_CASE", "7,8,9,10,6,1,2,3,4,5,12,11")]
    public async Task Every_value_orders_the_names_by_their_lower_case(string value, string expected)
        => Assert.Equal(expected, string.Join(",", await AllAsync($"{{ name: {value} }}, {{ id: ASC }}")));

    [Fact]
    public async Task The_value_the_client_reads_keeps_its_case()
    {
        var data = await ExecuteAsync("{ icPeople(order: [{ name: ASC_IGNORE_CASE }, { id: ASC }]) { name } }");

        Assert.Equal(
            ["_x", "Alice", "alice", "ALICE", "bob", "Bob", "carl", "Zed", "zed", "Émile", "émile", null],
            data.GetProperty("icPeople").EnumerateArray().Select(row => row.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task The_default_order_of_the_server_may_ignore_case()
    {
        var ids = Ids(await ExecuteAsync("{ icDefaulted { id } }"), "icDefaulted");

        Assert.Equal([11, 7, 8, 9, 10, 6, 1, 2, 3, 4, 5, 12], ids);
    }

    // ---- keyset pages across the boundary of a name that has several spellings

    [Theory]
    [InlineData("{ name: ASC_IGNORE_CASE }", "12,3,4,5,1,2,6,9,10,7,8,11")]
    [InlineData("{ name: DESC_IGNORE_CASE }", "7,8,9,10,6,1,2,3,4,5,12,11")]
    [InlineData("{ name: ASC_NULLS_FIRST_IGNORE_CASE }", "11,12,3,4,5,1,2,6,9,10,7,8")]
    [InlineData("{ name: DESC_NULLS_FIRST_IGNORE_CASE }", "11,7,8,9,10,6,1,2,3,4,5,12")]
    public async Task Pages_walk_the_rows_in_the_lower_case_order_both_ways_across_the_ties(string order, string expected)
    {
        // Two rows a page: every boundary falls inside a name, Alice | alice, alice | ALICE, bob | Bob and so on.
        Assert.Equal(expected, string.Join(",", await WalkAsync("icPeoplePages", order, backward: false)));
        Assert.Equal(expected, string.Join(",", await WalkAsync("icPeoplePages", order, backward: true)));
    }

    [Fact]
    public async Task Pages_of_three_rows_walk_the_same_order()
    {
        Assert.Equal(
            "12,3,4,5,1,2,6,9,10,7,8,11",
            string.Join(",", await WalkAsync("icPeoplePages", "{ name: ASC_IGNORE_CASE }", backward: false, size: 3)));
    }

    [Fact]
    public async Task A_key_that_is_text_ends_the_order_and_no_row_is_lost_or_read_twice()
    {
        var codes = new List<string>();
        string? cursor = null;

        for (var page = 0; page < 10; page++)
        {
            var position = cursor is null ? "" : $", after: \"{cursor}\"";
            var data = await ExecuteAsync($"{{ icTagPages(first: 3{position}, order: [{{ code: ASC_IGNORE_CASE }}]) {{ nodes {{ code }} pageInfo {{ hasNextPage endCursor }} }} }}");
            var connection = data.GetProperty("icTagPages");

            codes.AddRange(connection.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("code").GetString()!));

            if (!connection.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean())
            {
                break;
            }

            cursor = connection.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        }

        // The page of three ends between `B` and `b`; the code is the key, so the order of the tie is fixed by it.
        Assert.Equal(["A", "a", "B", "b", "C", "c"], codes);
    }

    // ---- DISTINCT

    [Fact]
    public async Task Distinct_names_are_sorted_ignoring_case()
    {
        var data = await ExecuteAsync("{ icNames(order: [{ name: ASC_IGNORE_CASE }, { name: ASC }]) { name } }");

        Assert.Equal(
            ["_x", "ALICE", "Alice", "alice", "Bob", "bob", "carl", "Zed", "zed", "Émile", "émile", null],
            data.GetProperty("icNames").EnumerateArray().Select(row => row.GetProperty("name").GetString()));
        Assert.Contains("""SELECT DISTINCT "name", lower("name") AS "athena_s1" FROM""", trino.Runner.Statements[^1]);
    }

    [Fact]
    public async Task Pages_of_distinct_names_walk_the_names_ignoring_case_both_ways()
    {
        var forward = await WalkNamesAsync(backward: false);
        var backward = await WalkNamesAsync(backward: true);

        Assert.Equal(["_x", "ALICE", "Alice", "alice", "Bob", "bob", "carl", "Zed", "zed", "Émile", "émile", null], forward);
        Assert.Equal(forward, backward);
    }

    private async Task<List<string?>> WalkNamesAsync(bool backward)
    {
        var names = new List<string?>();
        string? cursor = null;

        for (var page = 0; page < 20; page++)
        {
            var position = cursor is null ? "" : backward ? $", before: \"{cursor}\"" : $", after: \"{cursor}\"";
            var data = await ExecuteAsync(
                $"{{ icNamePages({(backward ? "last" : "first")}: 2{position}, order: [{{ name: ASC_IGNORE_CASE }}]) "
                + "{ nodes { name } pageInfo { hasNextPage hasPreviousPage startCursor endCursor } } }");
            var connection = data.GetProperty("icNamePages");
            var rows = connection.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("name").GetString()).ToList();
            var info = connection.GetProperty("pageInfo");

            names.InsertRange(backward ? 0 : names.Count, rows);

            if (!info.GetProperty(backward ? "hasPreviousPage" : "hasNextPage").GetBoolean())
            {
                return names;
            }

            cursor = info.GetProperty(backward ? "startCursor" : "endCursor").GetString();
        }

        throw new InvalidOperationException("The pages do not end.");
    }

    // ---- the field of a row, a related row and the rows of each parent

    [Fact]
    public async Task A_text_field_of_a_row_is_sorted_ignoring_case_and_its_pages_walk_both_ways()
    {
        var data = await ExecuteAsync("{ icPlaces(order: [{ loc: { city: ASC_NULLS_FIRST_IGNORE_CASE } }, { id: ASC }]) { id } }");

        // The row of place 5 is NULL: first. Then kyiv, Kyiv, Lviv, lviv, Odesa.
        Assert.Equal([5, 1, 3, 2, 4, 6], Ids(data, "icPlaces"));

        var order = "{ loc: { city: ASC_NULLS_FIRST_IGNORE_CASE } }";

        Assert.Equal("5,1,3,2,4,6", string.Join(",", await WalkAsync("icPlacePages", order, backward: false)));
        Assert.Equal("5,1,3,2,4,6", string.Join(",", await WalkAsync("icPlacePages", order, backward: true)));
    }

    [Fact]
    public async Task A_column_of_a_joined_row_is_sorted_ignoring_case()
    {
        // acme (employer 2) before alpha (3) before beta (1); by the bytes it would be ALPHA, Acme, beta.
        Assert.Equal(
            [9, 10, 11, 12, 1, 2, 3, 4, 5, 6, 7, 8],
            await AllAsync("{ employer: { title: ASC_IGNORE_CASE } }, { id: ASC }"));
        Assert.Equal(
            [11, 12, 9, 10, 1, 2, 3, 4, 5, 6, 7, 8],
            await AllAsync("{ employer: { title: ASC } }, { id: ASC }"));
    }

    [Fact]
    public async Task The_rows_of_each_parent_walk_in_the_lower_case_order_across_the_ties()
    {
        var order = "{ name: ASC_IGNORE_CASE }";
        var forward = new List<int>();
        string? after = null;

        for (var page = 0; page < 10; page++)
        {
            var position = after is null ? "" : $", after: \"{after}\"";
            var data = await ExecuteAsync(
                $"{{ icEmployers(where: {{ id: {{ eq: 1 }} }}) {{ staff(first: 2{position}, order: [{order}]) {{ nodes {{ id }} pageInfo {{ hasNextPage endCursor }} }} }} }}");
            var staff = data.GetProperty("icEmployers")[0].GetProperty("staff");

            forward.AddRange(staff.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("id").GetInt32()));

            if (!staff.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean())
            {
                break;
            }

            after = staff.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        }

        // alice x3 (3, 4, 5), bob x2 (1, 2), carl, émile x2: the pages of two cut every tie.
        Assert.Equal([3, 4, 5, 1, 2, 6, 7, 8], forward);
    }

    // ---- the groups of an aggregate

    [Fact]
    public async Task The_groups_of_an_aggregate_are_sorted_by_the_lower_case_of_a_text_key()
    {
        var data = await ExecuteAsync("{ icNameTally(order: [{ name: ASC_IGNORE_CASE }, { name: ASC }]) { name total } }");

        Assert.Equal(
            ["_x", "ALICE", "Alice", "alice", "Bob", "bob", "carl", "Zed", "zed", "Émile", "émile", null],
            data.GetProperty("icNameTally").EnumerateArray().Select(row => row.GetProperty("name").GetString()));
    }

    // ---- char(n)

    [Fact]
    public async Task A_fixed_length_column_is_sorted_ignoring_case_and_its_pages_walk_both_ways()
    {
        var all = await ExecuteAsync("{ icCodePages(first: 10, order: [{ code: ASC_IGNORE_CASE }, { id: ASC }]) { nodes { id code } } }");

        // ab, AB, Ac, b, B, NULL: the padding does not take part in the comparison, nor does the case.
        Assert.Equal([1, 2, 3, 4, 5, 6], Ids(all, "icCodePages", "nodes"));

        var order = "{ code: ASC_IGNORE_CASE }";

        Assert.Equal("1,2,3,4,5,6", string.Join(",", await WalkAsync("icCodePages", order, backward: false)));
        Assert.Equal("1,2,3,4,5,6", string.Join(",", await WalkAsync("icCodePages", order, backward: true)));
    }

    // ---- what the server refuses

    [Fact]
    public async Task The_policy_of_the_server_is_checked_before_a_statement_is_sent()
    {
        var before = trino.Runner.Statements.Count;
        var json = await trino.ExecuteRawAsync(
            "{ icPeople(order: [{ name: ASC_IGNORE_CASE }]) { id } }",
            o => o.SortIgnoreCase = false,
            configureSchema: schema => schema.AddTypeExtension<Fields>());

        Assert.Contains("ATHENA_SORT_IGNORE_CASE_DISABLED", json);
        Assert.Equal(before, trino.Runner.Statements.Count);
    }
}
