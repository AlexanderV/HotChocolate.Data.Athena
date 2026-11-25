using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// SRC-09: o-1 and o-2 belong to acme, o-3 to globex, o-4 has no customer, o-5 has one that is not in the table.
[Collection(TrinoCollection.Name)]
public class RelationJoinTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task The_related_row_comes_with_the_parent_in_one_statement()
    {
        trino.Runner.Statements.Clear();

        var data = await trino.ExecuteAsync("{ orders(order: [{ id: ASC }]) { id customerJoined { id name tier } } }");

        Assert.Equal(
            "o-1:acme/Acme Corp/1 o-2:acme/Acme Corp/1 o-3:globex/Globex/2 o-4: o-5:",
            Render(data, "orders", "customerJoined", "id", "name", "tier"));
        Assert.Single(trino.Runner.Statements);
    }

    [Fact]
    public async Task The_same_relation_without_a_join_gives_the_same_answer_with_a_query_more()
    {
        trino.Runner.Statements.Clear();
        var joined = await trino.ExecuteAsync("{ orders(order: [{ id: ASC }]) { id customerJoined { name } } }");
        var joinedStatements = trino.Runner.Statements.Count;

        trino.Runner.Statements.Clear();
        var switched = await trino.ExecuteAsync(
            "{ orders(order: [{ id: ASC }]) { id customerJoined { name } } }",
            o => o.JoinRelations = false);

        Assert.Equal(1, joinedStatements);
        Assert.Equal(2, trino.Runner.Statements.Count);
        Assert.Equal(Render(joined, "orders", "customerJoined", "name"), Render(switched, "orders", "customerJoined", "name"));
    }

    [Fact]
    public async Task A_repeated_key_gives_one_related_row_and_no_repeated_parent()
    {
        var data = await trino.ExecuteAsync("{ orders(order: [{ id: ASC }]) { id dupJoined { id name } } }");

        Assert.Equal("o-1:acme/Acme Corp o-2:acme/Acme Corp o-3:globex/Globex o-4: o-5:", Render(data, "orders", "dupJoined", "id", "name"));
    }

    [Fact]
    public async Task With_a_unique_key_declared_a_repeated_key_repeats_the_parent()
    {
        // The server said the key is unique: the join takes its word for it, which is what the documentation warns of.
        var data = await trino.ExecuteAsync("{ orders(order: [{ id: ASC }]) { id dupJoinedUnique { id } } }");

        Assert.Equal(7, data.GetProperty("orders").GetArrayLength());
    }

    [Fact]
    public async Task A_unique_key_joins_as_well()
    {
        var data = await trino.ExecuteAsync("{ orders(order: [{ id: ASC }]) { id customerJoinedUnique { name } } }");

        Assert.Equal("o-1:Acme Corp o-2:Acme Corp o-3:Globex o-4: o-5:", Render(data, "orders", "customerJoinedUnique", "name"));
    }

    [Fact]
    public async Task The_filter_the_order_and_the_page_of_the_parent_work_with_a_join()
    {
        var data = await trino.ExecuteAsync(
            """
            {
              orderPages(where: { amount: { gt: 5 } }, order: [{ amount: DESC }], skip: 1, take: 2) {
                totalCount
                items { id customerJoined { name } }
              }
            }
            """);

        var page = data.GetProperty("orderPages");

        Assert.Equal(4, page.GetProperty("totalCount").GetInt32());
        Assert.Equal("o-2:Acme Corp o-1:Acme Corp", Render(page, "items", "customerJoined", "name"));
    }

    [Fact]
    public async Task The_columns_the_user_sees_are_the_ones_that_are_joined()
    {
        // A mask on the related table shows in the joined row, like in the row of its own query.
        var data = await trino.ExecuteAsync(
            "{ orders(order: [{ id: ASC }]) { id customerJoined { name } } }",
            configureServices: services => services.AddScoped<IAthenaColumnMasker>(_ => new MaskName()));

        var names = data.GetProperty("orders").EnumerateArray()
            .Select(o => o.GetProperty("customerJoined"))
            .Where(c => c.ValueKind == JsonValueKind.Object)
            .Select(c => c.GetProperty("name").GetString())
            .ToArray();

        Assert.Equal(3, names.Length);
        Assert.All(names, name => Assert.Equal(64, name!.Length));
    }

    [Fact]
    public async Task Distinct_rows_are_distinct_with_the_joined_columns_too()
    {
        // o-1 and o-2 are of one day and one customer: they are one row.
        var data = await trino.ExecuteAsync("{ ordersWithArguments(distinct: true) { day customerJoined { name } } }");

        Assert.Equal(4, data.GetProperty("ordersWithArguments").GetArrayLength());
    }

    private sealed class MaskName : IAthenaColumnMasker
    {
        public AthenaColumnMask? GetMask(Type entityType, System.Reflection.PropertyInfo info)
            => entityType == typeof(Customer) && info.Name == nameof(Customer.Name) ? AthenaColumnMask.Sha256() : null;
    }

    private static string Render(JsonElement data, string field, string relation, params string[] values)
        => string.Join(" ", data.GetProperty(field).EnumerateArray().Select(row =>
        {
            var related = row.GetProperty(relation);

            return $"{row.GetProperty("id").GetString()}:"
                + (related.ValueKind == JsonValueKind.Null
                    ? string.Empty
                    : string.Join("/", values.Select(v => related.GetProperty(v).ToString())));
        }));
}
