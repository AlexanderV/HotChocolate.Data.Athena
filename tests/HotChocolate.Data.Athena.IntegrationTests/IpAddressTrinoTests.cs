using System.Net;
using System.Text.Json;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.IntegrationTests;

// TYPE-13: ipaddress as IPAddress on a real engine (Trino 435; Athena was not run).
// netpeers13 has six rows (the engine keeps an address in 16 bytes and prints those of ::ffff:0:0/96 as IPv4):
//   p-1: ip 10.0.0.1,      ips [10.0.0.2, NULL, 2001:db8::1], tags {gw: 10.0.0.254},  hop (10.1.1.1, 'a'), txt '10.0.0.1'
//   p-2: ip 9.0.0.1,       ips [],                            tags {x: NULL},         no hop,              txt '2001:DB8::1'
//   p-3: ip 2001:db8::1,   no ips,                            no tags,                no hop,              txt 'garbage'
//   p-4: no ip,            no ips,                            no tags,                no hop,              no txt
//   p-5: ip ::ffff:1.2.3.4 (printed 1.2.3.4), no ips,         no tags,                no hop,              txt '1.2.3.4'
//   p-6: ip ::1,           no ips,                            no tags,                no hop,              txt 'x'
// By address the order is ::1, 1.2.3.4, 9.0.0.1, 10.0.0.1, 2001:db8::1; by text it would be 1.2.3.4, 10.0.0.1, 2001:db8::1, 9.0.0.1, ::1.
[Collection(TrinoCollection.Name)]
public class IpAddressTrinoTests(TrinoFixture trino)
{
    private const string Table = "memory.default.netpeers13";

    private static readonly SemaphoreSlim s_gate = new(1, 1);
    private static TrinoFixture? s_prepared;

    public class NetPeer
    {
        public string Id { get; set; } = string.Empty;

        public IPAddress? Ip { get; set; }

        public List<IPAddress?>? Ips { get; set; }

        public Dictionary<string, IPAddress?>? Tags { get; set; }

        public NetHop? Hop { get; set; }
    }

    public class NetHop
    {
        public IPAddress? Ip { get; set; }

        public string? Name { get; set; }
    }

    // The column of text of the same table: cast by the engine, or compared as the text it is.
    public class NetCast
    {
        public string Id { get; set; } = string.Empty;

        [AthenaColumn("txt", TryCast = true)]
        public IPAddress? Client { get; set; }
    }

    public class NetMark
    {
        public string Id { get; set; } = string.Empty;

        [AthenaColumn("txt")]
        [AthenaConverter(typeof(AthenaIpAddressTextConverter))]
        public IPAddress? Label { get; set; }
    }

    // A property of addresses over a column of text, with nothing that says what to do with it.
    public class NetPlain
    {
        public string Id { get; set; } = string.Empty;

        [AthenaColumn("txt")]
        public IPAddress? Client { get; set; }
    }

    [ExtendObjectType(typeof(Query))]
    public class Fields
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<NetPeer> GetNetPeers(IResolverContext context) => context.AthenaQuery<NetPeer>(Table);

        [UsePaging]
        [UseSorting]
        public Task<Connection<NetPeer>> GetNetPeerPages(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<NetPeer>(Table).ToConnectionAsync(context, cancellationToken);

        [UseAthenaAggregation<NetPeer>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetNetPeersAggregate(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaAggregation<NetPeer>(Table).ExecuteAsync(cancellationToken);

        [UseFiltering]
        [UseSorting]
        public IExecutable<NetCast> GetNetCasts(IResolverContext context) => context.AthenaQuery<NetCast>(Table);

        [UseFiltering]
        [UseSorting]
        public IExecutable<NetMark> GetNetMarks(IResolverContext context) => context.AthenaQuery<NetMark>(Table);

        [UseFiltering]
        [UseSorting]
        public IExecutable<NetPlain> GetNetPlains(IResolverContext context) => context.AthenaQuery<NetPlain>(Table);

        public IExecutable<NetPeer> GetNetKnown(IResolverContext context)
            => context.AthenaQuery<NetPeer>(Table)
                .Where(p => p.Ip == IPAddress.Parse("10.0.0.1"))
                .Where(p => p.Id != "none");
    }

    private async Task<JsonElement> ExecuteAsync(string query, Action<AthenaOptions>? configure = null)
    {
        await PrepareAsync();

        return await trino.ExecuteAsync(query, configure, configureSchema: schema => schema.AddTypeExtension<Fields>());
    }

    private async Task<string> ExecuteRawAsync(string query)
    {
        await PrepareAsync();

        return await trino.ExecuteRawAsync(query, configureSchema: schema => schema.AddTypeExtension<Fields>());
    }

    private async Task PrepareAsync()
    {
        await s_gate.WaitAsync();

        try
        {
            if (ReferenceEquals(s_prepared, trino))
            {
                return;
            }

            await trino.Runner.ExecuteAsync(new AthenaStatement(
                """
                CREATE TABLE IF NOT EXISTS memory.default.netpeers13 (
                    id varchar, ip ipaddress, ips array(ipaddress), tags map(varchar, ipaddress),
                    hop row(ip ipaddress, name varchar), txt varchar)
                """,
                []));

            const string Hop = "ROW(ip ipaddress, name varchar)";

            await Insert(
                $"""
                ('p-1', IPADDRESS '10.0.0.1', ARRAY[IPADDRESS '10.0.0.2', NULL, IPADDRESS '2001:db8::1'],
                 MAP(ARRAY['gw'], ARRAY[IPADDRESS '10.0.0.254']), CAST(ROW(IPADDRESS '10.1.1.1', 'a') AS {Hop}), '10.0.0.1')
                """);
            await Insert(
                """
                ('p-2', IPADDRESS '9.0.0.1', CAST(ARRAY[] AS array(ipaddress)), MAP(ARRAY['x'], ARRAY[CAST(NULL AS ipaddress)]), NULL, '2001:DB8::1')
                """);
            await Insert("('p-3', IPADDRESS '2001:db8::1', NULL, NULL, NULL, 'garbage')");
            await Insert("('p-4', NULL, NULL, NULL, NULL, NULL)");
            await Insert("('p-5', IPADDRESS '::ffff:1.2.3.4', NULL, NULL, NULL, '1.2.3.4')");
            await Insert("('p-6', IPADDRESS '::1', NULL, NULL, NULL, 'x')");

            s_prepared = trino;
        }
        finally
        {
            s_gate.Release();
        }

        Task Insert(string values) => trino.Runner.ExecuteAsync(new AthenaStatement($"INSERT INTO memory.default.netpeers13 VALUES {values}", []));
    }

    private async Task<string> RowsAsync(string field, string where, string order = "{ id: ASC }")
    {
        var data = await ExecuteAsync($"{{ {field}(where: {{ {where} }}, order: [{order}]) {{ id }} }}");

        return string.Join(",", data.GetProperty(field).EnumerateArray().Select(s => s.GetProperty("id").GetString()));
    }

    private async Task<string> ErrorAsync(string query)
    {
        var json = await ExecuteRawAsync(query);

        Assert.Contains("errors", json);

        return json;
    }

    // ---- reading

    [Fact]
    public async Task The_addresses_are_read_and_a_missing_one_is_null()
    {
        var data = await ExecuteAsync("{ netPeers(order: [{ id: ASC }]) { id ip } }");
        var rows = data.GetProperty("netPeers");

        Assert.Equal("10.0.0.1", rows[0].GetProperty("ip").GetString());
        Assert.Equal("9.0.0.1", rows[1].GetProperty("ip").GetString());
        Assert.Equal("2001:db8::1", rows[2].GetProperty("ip").GetString());
        Assert.Equal(JsonValueKind.Null, rows[3].GetProperty("ip").ValueKind);
        // ::ffff:1.2.3.4 and 1.2.3.4 are one address: the engine prints it as IPv4
        Assert.Equal("1.2.3.4", rows[4].GetProperty("ip").GetString());
        Assert.Equal("::1", rows[5].GetProperty("ip").GetString());
    }

    [Fact]
    public async Task Addresses_in_collections_maps_and_rows_are_read()
    {
        var data = await ExecuteAsync("{ netPeers(order: [{ id: ASC }]) { id ips tags { key value } hop { ip name } } }");
        var rows = data.GetProperty("netPeers");

        Assert.Equal(["10.0.0.2", null, "2001:db8::1"], rows[0].GetProperty("ips").EnumerateArray().Select(s => s.GetString()));
        Assert.Equal("gw=10.0.0.254", string.Join(",", rows[0].GetProperty("tags").EnumerateArray().Select(m => $"{m.GetProperty("key").GetString()}={m.GetProperty("value").GetString()}")));
        Assert.Equal("10.1.1.1", rows[0].GetProperty("hop").GetProperty("ip").GetString());
        Assert.Equal("a", rows[0].GetProperty("hop").GetProperty("name").GetString());

        Assert.Empty(rows[1].GetProperty("ips").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("tags")[0].GetProperty("value").ValueKind);
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("hop").ValueKind);
    }

    // ---- filters

    [Theory]
    [InlineData("""ip: { eq: "10.0.0.1" }""", "p-1")]
    [InlineData("""ip: { eq: "1.2.3.4" }""", "p-5")]
    // the same address written as IPv6, and in other forms
    [InlineData("""ip: { eq: "::ffff:1.2.3.4" }""", "p-5")]
    [InlineData("""ip: { eq: "2001:DB8:0:0:0:0:0:1" }""", "p-3")]
    [InlineData("""ip: { eq: "::1" }""", "p-6")]
    [InlineData("""ip: { neq: "10.0.0.1" }""", "p-2,p-3,p-5,p-6")]
    [InlineData("""ip: { gt: "10.0.0.1" }""", "p-3")]
    [InlineData("""ip: { gte: "10.0.0.1" }""", "p-1,p-3")]
    [InlineData("""ip: { lt: "9.0.0.1" }""", "p-5,p-6")]
    [InlineData("""ip: { lte: "9.0.0.1" }""", "p-2,p-5,p-6")]
    // every IPv6 address of the engine is above the IPv4 ones but those of ::1 and the like, which are below
    [InlineData("""ip: { gt: "255.255.255.255" }""", "p-3")]
    [InlineData("""ip: { lt: "0.0.0.0" }""", "p-6")]
    [InlineData("""ip: { gte: "9.0.0.0", lte: "10.255.255.255" }""", "p-1,p-2")]
    [InlineData("""ip: { in: ["10.0.0.1", "::1", "8.8.8.8"] }""", "p-1,p-6")]
    [InlineData("""ip: { nin: ["10.0.0.1"] }""", "p-2,p-3,p-5,p-6")]
    [InlineData("""ip: { eq: null }""", "p-4")]
    [InlineData("""ip: { neqOrNull: "10.0.0.1" }""", "p-2,p-3,p-4,p-5,p-6")]
    [InlineData("""ip: { ngt: "9.0.0.1" }""", "p-2,p-5,p-6")]
    public async Task A_filter_with_an_address_compares_the_addresses(string where, string expected)
        => Assert.Equal(expected, await RowsAsync("netPeers", where));

    [Fact]
    public async Task A_filter_by_the_address_of_a_row_and_by_an_element_of_an_array_works()
    {
        Assert.Equal("p-1", await RowsAsync("netPeers", """hop: { ip: { eq: "10.1.1.1" } }"""));
        Assert.Equal("p-1", await RowsAsync("netPeers", """ips: { some: { eq: "10.0.0.2" } }"""));
        Assert.Equal("p-1", await RowsAsync("netPeers", """ips: { some: { gt: "2001:db8::" } }"""));
        Assert.Equal("", await RowsAsync("netPeers", """ips: { some: { eq: "1.1.1.1" } }"""));
    }

    [Fact]
    public async Task An_address_of_the_ipv6_form_of_an_ipv4_address_is_that_address_for_the_engine()
    {
        // what the engine does with the literal the library writes: the same value, printed as IPv4
        var result = await trino.Runner.ExecuteAsync(new AthenaStatement($"SELECT {PrestoSqlFormatter.FormatValue(IPAddress.Parse("::ffff:0.0.0.1"))}", []));

        Assert.Equal("0.0.0.1", result.Rows[0][0]);
    }

    [Fact]
    public async Task A_condition_written_in_code_compares_with_the_literal()
    {
        var data = await ExecuteAsync("{ netKnown { id } }");

        Assert.Equal(["p-1"], data.GetProperty("netKnown").EnumerateArray().Select(r => r.GetProperty("id").GetString()));
        Assert.Contains(
            """SELECT "id" FROM "memory"."default"."netpeers13" WHERE "ip" = IPADDRESS '10.0.0.1' AND "id" <> 'none' LIMIT 100""",
            trino.Runner.Statements);
    }

    // ---- sorting and pages

    [Theory]
    [InlineData("{ ip: ASC_NULLS_LAST }", "p-6,p-5,p-2,p-1,p-3,p-4")]
    [InlineData("{ ip: ASC_NULLS_FIRST }", "p-4,p-6,p-5,p-2,p-1,p-3")]
    [InlineData("{ ip: DESC_NULLS_LAST }", "p-3,p-1,p-2,p-5,p-6,p-4")]
    [InlineData("{ ip: DESC_NULLS_FIRST }", "p-4,p-3,p-1,p-2,p-5,p-6")]
    public async Task Rows_are_sorted_by_the_address_and_not_by_the_text(string order, string expected)
    {
        var data = await ExecuteAsync($"{{ netPeers(order: [{order}]) {{ id }} }}");

        Assert.Equal(expected, string.Join(",", data.GetProperty("netPeers").EnumerateArray().Select(s => s.GetProperty("id").GetString())));
    }

    [Theory]
    [InlineData("{ ip: ASC_NULLS_LAST }", "p-6,p-5,p-2,p-1,p-3,p-4")]
    [InlineData("{ ip: ASC_NULLS_FIRST }", "p-4,p-6,p-5,p-2,p-1,p-3")]
    [InlineData("{ ip: DESC_NULLS_LAST }", "p-3,p-1,p-2,p-5,p-6,p-4")]
    [InlineData("{ ip: DESC_NULLS_FIRST }", "p-4,p-3,p-1,p-2,p-5,p-6")]
    public async Task Pages_with_cursors_walk_the_rows_by_an_address_both_ways(string order, string expected)
    {
        Assert.Equal(expected, string.Join(",", await WalkAsync(order, backward: false)));
        Assert.Equal(expected, string.Join(",", await WalkAsync(order, backward: true)));
    }

    private async Task<List<string>> WalkAsync(string order, bool backward)
    {
        var ids = new List<string>();
        string? cursor = null;

        for (var page = 0; page < 10; page++)
        {
            var position = cursor is null ? "" : backward ? $", before: \"{cursor}\"" : $", after: \"{cursor}\"";
            var data = await ExecuteAsync(
                $"{{ netPeerPages({(backward ? "last" : "first")}: 2{position}, order: [{order}]) "
                + "{ nodes { id } pageInfo { hasNextPage hasPreviousPage startCursor endCursor } } }");
            var connection = data.GetProperty("netPeerPages");
            var rows = connection.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("id").GetString()!).ToList();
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

    // ---- aggregation

    [Fact]
    public async Task Groups_count_and_extremes_work_on_addresses()
    {
        var data = await ExecuteAsync(
            """
            {
              netPeersAggregate { count min { ip } max { ip } countDistinct { ip } approxDistinct { ip } }
              byIp: netPeersAggregate(groupBy: [IP], order: [{ key: IP }]) { keys { ip } count }
            }
            """);

        var totals = data.GetProperty("netPeersAggregate")[0];

        Assert.Equal(6, totals.GetProperty("count").GetInt32());
        // the least is ::1 and the greatest an IPv6 address: by the 16 bytes, not by the text
        Assert.Equal("::1", totals.GetProperty("min").GetProperty("ip").GetString());
        Assert.Equal("2001:db8::1", totals.GetProperty("max").GetProperty("ip").GetString());
        Assert.Equal(5, totals.GetProperty("countDistinct").GetProperty("ip").GetInt64());
        Assert.Equal(5, totals.GetProperty("approxDistinct").GetProperty("ip").GetInt64());

        Assert.Equal(
            ["::1:1", "1.2.3.4:1", "9.0.0.1:1", "10.0.0.1:1", "2001:db8::1:1", ":1"],
            data.GetProperty("byIp").EnumerateArray().Select(g => $"{g.GetProperty("keys").GetProperty("ip").GetString()}:{g.GetProperty("count").GetInt32()}"));
    }

    [Fact]
    public async Task The_addresses_of_a_group_are_gathered_in_a_list_and_in_a_text()
    {
        var data = await ExecuteAsync(
            """
            {
              netPeersAggregate {
                arrayAgg { ip(orderBy: ID) }
                listAgg { ip(orderBy: ID, direction: DESC, separator: " | ") }
              }
            }
            """);

        var group = data.GetProperty("netPeersAggregate")[0];

        Assert.Equal(
            ["10.0.0.1", "9.0.0.1", "2001:db8::1", "1.2.3.4", "::1"],
            group.GetProperty("arrayAgg").GetProperty("ip").EnumerateArray().Select(v => v.GetString()));
        Assert.Equal("::1 | 1.2.3.4 | 2001:db8::1 | 9.0.0.1 | 10.0.0.1", group.GetProperty("listAgg").GetProperty("ip").GetString());
    }

    [Fact]
    public async Task The_elements_of_an_array_of_addresses_are_grouped()
    {
        var data = await ExecuteAsync(
            "{ netPeersAggregate(groupByElement: IPS, order: [{ element: IPS }]) { keys { ips } count } }");

        // The NULL element of p-1 is a group of its own and stands last; an empty array and a missing one have no element.
        Assert.Equal(
            ["10.0.0.2:1", "2001:db8::1:1", ":1"],
            data.GetProperty("netPeersAggregate").EnumerateArray().Select(g => $"{g.GetProperty("keys").GetProperty("ips").GetString()}:{g.GetProperty("count").GetInt32()}"));
    }

    // ---- a column of text

    [Fact]
    public async Task A_column_of_text_is_cast_by_the_engine_and_the_addresses_are_compared_as_addresses()
    {
        var data = await ExecuteAsync(
            """
            {
              all: netCasts(order: [{ id: ASC }]) { id client }
              from: netCasts(where: { client: { gte: "10.0.0.0" } }, order: [{ client: ASC }]) { id client }
              exact: netCasts(where: { client: { eq: "2001:db8::1" } }) { id }
              none: netCasts(where: { client: { eq: null } }, order: [{ id: ASC }]) { id }
            }
            """);

        // The text that is no address is NULL, the upper case of the text is the lower case of the address.
        Assert.Equal(
            ["p-1=10.0.0.1", "p-2=2001:db8::1", "p-3=", "p-4=", "p-5=1.2.3.4", "p-6="],
            data.GetProperty("all").EnumerateArray().Select(r => $"{r.GetProperty("id").GetString()}={r.GetProperty("client").GetString()}"));
        Assert.Equal(["p-1", "p-2"], data.GetProperty("from").EnumerateArray().Select(r => r.GetProperty("id").GetString()));
        Assert.Equal(["p-2"], data.GetProperty("exact").EnumerateArray().Select(r => r.GetProperty("id").GetString()));
        Assert.Equal(["p-3", "p-4", "p-6"], data.GetProperty("none").EnumerateArray().Select(r => r.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task A_column_of_text_is_compared_as_text_through_the_converter_and_another_form_of_an_address_does_not_match()
    {
        Assert.Equal("p-1", await RowsAsync("netMarks", """label: { eq: "10.0.0.1" }"""));
        Assert.Equal("p-1,p-5", await RowsAsync("netMarks", """label: { in: ["10.0.0.1", "1.2.3.4", "8.8.8.8"] }"""));

        // The column holds 2001:DB8::1, the library writes 2001:db8::1: the text differs.
        Assert.Equal("", await RowsAsync("netMarks", """label: { eq: "2001:db8::1" }"""));
    }

    [Fact]
    public async Task A_text_that_is_no_address_in_a_column_that_is_read_as_an_address_is_an_error_that_names_the_column()
    {
        var json = await ErrorAsync("{ netMarks { id label } }");

        // the message names the column of the table, not the property, and not the text
        Assert.Contains("The value of `txt` in row", json);
        Assert.Contains("cannot be read as IPAddress", json);
        Assert.Contains("ATHENA_INVALID_VALUE", json);
        Assert.DoesNotContain("garbage", json);
    }

    [Fact]
    public async Task A_property_of_addresses_over_a_column_of_text_is_refused_by_the_engine_when_it_is_compared()
    {
        var json = await ErrorAsync("""{ netPlains(where: { client: { eq: "10.0.0.1" } }) { id } }""");

        Assert.Contains("Cannot apply operator: varchar = ipaddress", json);
    }

    // ---- what the engine does with an address

    [Fact]
    public async Task The_engine_compares_an_address_with_an_address_and_not_with_text()
    {
        var error = await Assert.ThrowsAnyAsync<GraphQLException>(
            () => trino.Runner.ExecuteAsync(new AthenaStatement("SELECT IPADDRESS '10.0.0.1' = '10.0.0.1'", [])));

        Assert.Contains("Cannot apply operator: ipaddress = varchar", error.Message);
    }

    [Fact]
    public async Task The_engine_does_not_cast_an_address_to_json_so_the_nested_values_go_through_text()
    {
        var error = await Assert.ThrowsAnyAsync<GraphQLException>(
            () => trino.Runner.ExecuteAsync(new AthenaStatement("SELECT CAST(ARRAY[IPADDRESS '10.0.0.1'] AS JSON)", [])));

        Assert.Contains("Cannot cast array(ipaddress) to json", error.Message);
    }

    [Fact]
    public async Task The_engine_prints_the_compressed_form_and_the_type_name_is_ipaddress()
    {
        var result = await trino.Runner.ExecuteAsync(
            new AthenaStatement("SELECT IPADDRESS '2001:0DB8:0:0:0:0:0:1', IPADDRESS '::ffff:1.2.3.4', IPADDRESS '0:0:0:0:0:0:0:1', typeof(IPADDRESS '1.2.3.4')", []));

        Assert.Equal(["2001:db8::1", "1.2.3.4", "::1", "ipaddress"], result.Rows[0]);

        var columns = await trino.Runner.ExecuteAsync(new AthenaStatement("SHOW COLUMNS FROM memory.default.netpeers13", []));

        Assert.Equal(["ip", "ipaddress"], columns.Rows.Single(row => row[0] == "ip").Take(2));
        Assert.Equal("array(ipaddress)", columns.Rows.Single(row => row[0] == "ips")[1]);
        Assert.Equal(AthenaTypeKind.IpAddress, AthenaDataType.Parse("ipaddress").Kind);
    }

    [Theory]
    [InlineData("1.2.3.04")]
    [InlineData("1.2.3")]
    [InlineData("1")]
    [InlineData(" 1.2.3.4")]
    [InlineData("1.2.3.4/24")]
    public async Task What_the_library_does_not_read_as_an_address_the_engine_does_not_either(string text)
    {
        Assert.False(AthenaIpAddressForTests.TryParse(text));

        var error = await Assert.ThrowsAnyAsync<GraphQLException>(
            () => trino.Runner.ExecuteAsync(new AthenaStatement($"SELECT CAST('{text}' AS ipaddress)", [])));

        Assert.Contains("Cannot cast value to IPADDRESS", error.Message);
    }

    // What the library writes for an address is what the engine reads back as the same address.
    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("1.2.3.4")]
    [InlineData("255.255.255.255")]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("2001:db8::1")]
    [InlineData("fe80::1")]
    [InlineData("2001:db8:85a3::8a2e:370:7334")]
    [InlineData("ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff")]
    public async Task A_literal_the_library_writes_is_read_back_as_the_same_address(string text)
    {
        var address = IPAddress.Parse(text);

        var result = await trino.Runner.ExecuteAsync(new AthenaStatement($"SELECT {PrestoSqlFormatter.FormatValue(address)}", []));

        Assert.Equal(address, AthenaRowMapper.ConvertValue(result.Rows[0][0]!, typeof(IPAddress)));
    }

    [Fact]
    public async Task The_scope_of_an_address_is_not_written_and_the_engine_would_drop_it_too()
    {
        var scoped = IPAddress.Parse("fe80::1%7");

        var written = await trino.Runner.ExecuteAsync(new AthenaStatement($"SELECT {PrestoSqlFormatter.FormatValue(scoped)}", []));
        var engine = await trino.Runner.ExecuteAsync(new AthenaStatement("SELECT IPADDRESS 'fe80::1%7'", []));

        Assert.Equal("fe80::1", written.Rows[0][0]);
        Assert.Equal("fe80::1", engine.Rows[0][0]);
    }

    [Fact]
    public async Task The_literal_stays_in_the_text_when_the_typed_literals_become_parameters()
    {
        await PrepareAsync();
        var before = trino.Runner.Parameterized;

        var data = await ExecuteAsync(
            """{ netPeers(where: { id: { eq: "p-1" }, ip: { gt: "9.0.0.1" } }) { id } }""",
            o =>
            {
                o.UseExecutionParameters = true;
                o.ParameterizeTypedLiterals = true;
            });

        Assert.Equal("p-1", data.GetProperty("netPeers")[0].GetProperty("id").GetString());
        Assert.True(trino.Runner.Parameterized > before, "The statement carried no parameters.");
        Assert.Contains("IPADDRESS '9.0.0.1'", trino.Runner.Statements[^1]);
    }

    // ---- rows without a class

    [Fact]
    public async Task A_row_query_without_a_class_reads_the_addresses_of_the_table_and_compares_them()
    {
        await PrepareAsync();

        var columns = await trino.Runner.ExecuteAsync(new AthenaStatement($"SHOW COLUMNS FROM {Table}", []));
        var definition = new AthenaTableDefinition(
            new AthenaTable("netpeers13", "default", "memory"),
            columns.Rows.Select(row => new AthenaColumnDefinition(row[0]!, AthenaDataType.Parse(row[1]!))));

        Assert.Empty(definition.Unsupported);

        var services = new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(trino.Runner)
            .AddSingleton<IAthenaTableCatalog>(new NoCatalog())
            .AddAthenaGateway(o => o.RequirePartitionFilter = false)
            .BuildServiceProvider();
        var query = services.CreateScope().ServiceProvider.GetRequiredService<IAthenaRowQueryFactory>().Create(definition);

        var rows = await query.OrderBy("id").ToListAsync();

        Assert.Equal(IPAddress.Parse("10.0.0.1"), rows[0]["ip"]);
        Assert.Equal([IPAddress.Parse("10.0.0.2"), null, IPAddress.Parse("2001:db8::1")], Assert.IsType<List<IPAddress?>>(rows[0]["ips"]));
        Assert.Equal(IPAddress.Parse("10.0.0.254"), Assert.IsType<Dictionary<string, IPAddress?>>(rows[0]["tags"])["gw"]);
        Assert.Null(rows[3]["ip"]);

        var above = (await query.Where("ip", AthenaRowOperator.Greater, "10.0.0.1").ToListAsync()).Select(r => (string)r["id"]!);
        var below = (await query.Where("ip", AthenaRowOperator.LessOrEqual, IPAddress.Parse("9.0.0.1")).ToListAsync()).Select(r => (string)r["id"]!).Order();
        var listed = (await query.WhereIn("ip", ["::1", IPAddress.Parse("1.2.3.4")]).ToListAsync()).Select(r => (string)r["id"]!).Order();

        Assert.Equal(["p-3"], above);
        Assert.Equal(["p-2", "p-5", "p-6"], below);
        Assert.Equal(["p-5", "p-6"], listed);
    }

    // The text the library checks addresses by, with what it refuses seen from outside.
    private static class AthenaIpAddressForTests
    {
        public static bool TryParse(string text)
        {
            try
            {
                AthenaRowMapper.ConvertValue(text, typeof(IPAddress));

                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }
    }

    private sealed class NoCatalog : IAthenaTableCatalog
    {
        public Task<AthenaTableDefinition> GetTableAsync(AthenaTable table, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<AthenaTableDefinition>> ListTablesAsync(string? database = null, string? catalog = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> ListDatabasesAsync(string? catalog = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public void Invalidate()
        {
        }
    }
}
