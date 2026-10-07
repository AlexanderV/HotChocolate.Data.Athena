using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// SEC-10
[Collection(TrinoCollection.Name)]
public class ColumnMaskTrinoTests(TrinoFixture trino)
{
    [Fact]
    public async Task The_hash_is_the_sha256_of_the_text()
    {
        var data = await ExecuteAsync(
            "{ customers(order: [{ id: ASC }]) { id name } }",
            s => s.AddAthenaColumnMask<Customer, string?>(c => c.Name, AthenaColumnMask.Sha256()));

        Assert.Equal(Sha256("Acme Corp"), data.GetProperty("customers")[0].GetProperty("name").GetString());
        Assert.Equal(Sha256("Globex"), data.GetProperty("customers")[1].GetProperty("name").GetString());

        data = await ExecuteAsync(
            "{ customers(order: [{ id: ASC }]) { name } }",
            s => s.AddAthenaColumnMask<Customer, string?>(c => c.Name, AthenaColumnMask.Sha256("pepper:")));

        Assert.Equal(Sha256("pepper:Acme Corp"), data.GetProperty("customers")[0].GetProperty("name").GetString());
    }

    [Theory]
    [InlineData("last", "o-1:**me,o-2:**me,o-3:****ex,o-4:,o-5:**'s")]
    [InlineData("first", "o-1:a###,o-2:a###,o-3:g#####,o-4:,o-5:i###")]
    [InlineData("replace", "o-1:<acm>e,o-2:<acm>e,o-3:<glo>bex,o-4:,o-5:<it'>s")]
    public async Task Text_is_masked_in_part(string kind, string expected)
    {
        var mask = kind switch
        {
            "last" => AthenaColumnMask.KeepLast(2),
            "first" => AthenaColumnMask.KeepFirst(1, '#'),
            _ => AthenaColumnMask.Replace("^(.{3})", "<$1>")
        };

        var data = await ExecuteAsync(
            "{ orders(order: [{ id: ASC }]) { id customer } }",
            s => s.AddAthenaColumnMask<Order, string?>(o => o.Customer, mask));

        Assert.Equal(
            expected,
            string.Join(",", data.GetProperty("orders").EnumerateArray().Select(o => $"{o.GetProperty("id").GetString()}:{o.GetProperty("customer").GetString()}")));
    }

    [Fact]
    public async Task Null_can_be_selected_filtered_sorted_and_grouped()
    {
        Action<IServiceCollection> mask = s => s
            .AddAthenaColumnMask<Order, string?>(o => o.Customer, AthenaColumnMask.Null)
            .AddAthenaColumnMask<Order, List<string>?>(o => o.Tags, AthenaColumnMask.Null)
            .AddAthenaColumnMask<Order, Address?>(o => o.Address, AthenaColumnMask.Null);

        var data = await ExecuteAsync(
            """
            {
              all: orders(order: [{ customer: ASC }, { id: ASC }]) { id customer tags address { city } }
              found: orders(where: { customer: { eq: "acme" } }) { id }
              missing: orders(where: { customer: { eq: null } }) { id }
              ordersAggregate(groupBy: [CUSTOMER]) { keys { customer } count }
            }
            """,
            mask);

        var all = data.GetProperty("all");

        Assert.Equal("o-1,o-2,o-3,o-4,o-5", string.Join(",", all.EnumerateArray().Select(o => o.GetProperty("id").GetString())));
        Assert.All(all.EnumerateArray(), o => Assert.Equal(JsonValueKind.Null, o.GetProperty("customer").ValueKind));
        Assert.All(all.EnumerateArray(), o => Assert.Equal(JsonValueKind.Null, o.GetProperty("tags").ValueKind));
        Assert.All(all.EnumerateArray(), o => Assert.Equal(JsonValueKind.Null, o.GetProperty("address").ValueKind));
        Assert.Equal(0, data.GetProperty("found").GetArrayLength());
        Assert.Equal(5, data.GetProperty("missing").GetArrayLength());

        var group = Assert.Single(data.GetProperty("ordersAggregate").EnumerateArray());

        Assert.Equal(JsonValueKind.Null, group.GetProperty("keys").GetProperty("customer").ValueKind);
        Assert.Equal(5, group.GetProperty("count").GetInt64());
    }

    [Fact]
    public async Task The_client_works_with_the_masked_value()
    {
        Action<IServiceCollection> mask = s => s
            .AddAthenaColumnMask<Order, string?>(o => o.Customer, AthenaColumnMask.KeepLast(2))
            .AddAthenaColumnMask<Order, decimal>(o => o.Amount, AthenaColumnMask.Sql("round({0}, 0)"));

        var data = await ExecuteAsync(
            """
            {
              masked: orders(where: { customer: { eq: "**me" } }, order: [{ id: ASC }]) { id amount }
              real: orders(where: { customer: { eq: "acme" } }) { id }
              ordersAggregate(groupBy: [CUSTOMER], order: [{ key: CUSTOMER }]) { keys { customer } count sum { amount } }
            }
            """,
            mask);

        Assert.Equal("o-1,o-2", string.Join(",", data.GetProperty("masked").EnumerateArray().Select(o => o.GetProperty("id").GetString())));
        Assert.Equal(11m, data.GetProperty("masked")[0].GetProperty("amount").GetDecimal());
        Assert.Equal(0, data.GetProperty("real").GetArrayLength());

        var groups = data.GetProperty("ordersAggregate").EnumerateArray()
            .ToDictionary(g => g.GetProperty("keys").GetProperty("customer").GetString() ?? "", g => g);

        Assert.Equal(["", "**'s", "****ex", "**me"], groups.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(2, groups["**me"].GetProperty("count").GetInt64());
        Assert.Equal(31m, groups["**me"].GetProperty("sum").GetProperty("amount").GetDecimal());
    }

    [Fact]
    public async Task Pages_sorted_by_a_masked_column_visit_every_row_once()
    {
        Action<IServiceCollection> mask = s => s.AddAthenaColumnMask<Order, string?>(o => o.Customer, AthenaColumnMask.Sha256());

        var seen = new List<string>();
        string? cursor = null;

        for (var page = 0; page < 5; page++)
        {
            var after = cursor is null ? "" : $", after: \"{cursor}\"";
            var data = await ExecuteAsync(
                $"{{ orderConnection(first: 2{after}, order: [{{ customer: DESC }}]) {{ nodes {{ id }} pageInfo {{ hasNextPage endCursor }} }} }}",
                mask);
            var connection = data.GetProperty("orderConnection");

            seen.AddRange(connection.GetProperty("nodes").EnumerateArray().Select(o => o.GetProperty("id").GetString()!));

            if (!connection.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean())
            {
                break;
            }

            cursor = connection.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        }

        Assert.Equal(["o-1", "o-2", "o-3", "o-4", "o-5"], seen.Order(StringComparer.Ordinal));
        Assert.Equal(5, seen.Count);
    }

    private Task<JsonElement> ExecuteAsync(string query, Action<IServiceCollection> services)
        => trino.ExecuteAsync(query, configureServices: services);

    private static string Sha256(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}
