using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Data.Athena.Antlr;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Execution;
using HotChocolate.Language;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// TYPE-13: ipaddress as IPAddress
public class IpAddressTests
{
    private readonly FakeRunner _runner = new()
    {
        ResultSet = new AthenaResultSet(["id", "ip", "gateway"], [["p-1", "192.168.0.1", "10.0.0.254"]])
    };

    // ---- reading the text of the engine

    [Theory]
    [InlineData("192.168.0.1", "c0a80001")]
    [InlineData("0.0.0.0", "00000000")]
    [InlineData("255.255.255.255", "ffffffff")]
    [InlineData("1.2.3.4", "01020304")]
    [InlineData("10.0.0.1", "0a000001")]
    [InlineData("2001:db8::1", "20010db8000000000000000000000001")]
    // the forms the engine reads but does not print
    [InlineData("2001:DB8::1", "20010db8000000000000000000000001")]
    [InlineData("2001:0db8:0000:0000:0000:0000:0000:0001", "20010db8000000000000000000000001")]
    [InlineData("::1", "00000000000000000000000000000001")]
    [InlineData("::", "00000000000000000000000000000000")]
    [InlineData("fe80::1", "fe800000000000000000000000000001")]
    [InlineData("2001:db8:85a3::8a2e:370:7334", "20010db885a3000000008a2e03707334")]
    [InlineData("::ffff:1.2.3.4", "00000000000000000000ffff01020304")]
    [InlineData("2001:db8::1.2.3.4", "20010db8000000000000000001020304")]
    public void The_text_of_the_engine_is_read_as_an_address(string text, string bytes)
    {
        var address = Assert.IsType<IPAddress>(AthenaRowMapper.ConvertValue(text, typeof(IPAddress)));

        Assert.Equal(bytes, Convert.ToHexString(address.GetAddressBytes()).ToLowerInvariant());
        Assert.Equal(bytes.Length == 8 ? System.Net.Sockets.AddressFamily.InterNetwork : System.Net.Sockets.AddressFamily.InterNetworkV6, address.AddressFamily);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    // .NET reads these as an address; the engine does not, and a number is no address
    [InlineData("1")]
    [InlineData("2130706433")]
    [InlineData("1.2")]
    [InlineData("1.2.3")]
    [InlineData("1.2.3.4.5")]
    [InlineData("256.1.1.1")]
    [InlineData("1.2.3.256")]
    [InlineData("1.2.3.04")]
    [InlineData("01.2.3.4")]
    [InlineData("0x1.2.3.4")]
    [InlineData("1.2.3.-4")]
    [InlineData("+1.2.3.4")]
    [InlineData("1..3.4")]
    [InlineData("1.2.3.4.")]
    [InlineData(" 1.2.3.4")]
    [InlineData("1.2.3.4 ")]
    [InlineData("1.2.3.4\n")]
    [InlineData("1.2.3.4/24")]
    [InlineData("1.2.3.4:80")]
    // digits of other scripts
    [InlineData("١.٢.٣.٤")]
    // IPv6: a scope, a prefix, brackets and what is no hex
    [InlineData("fe80::1%eth0")]
    [InlineData("fe80::1%2")]
    [InlineData("2001:db8::/32")]
    [InlineData("[::1]")]
    [InlineData("[::1]:80")]
    [InlineData("::g")]
    [InlineData("::1::2")]
    [InlineData(":::")]
    [InlineData(":")]
    [InlineData("12345::1")]
    [InlineData("1:2:3:4:5:6:7:8:9")]
    [InlineData("1:2:3:4:5:6:7")]
    [InlineData("::ffff:1.2.3.04")]
    [InlineData("::ffff:1.2.3")]
    [InlineData("::1.2.3.4:5")]
    [InlineData(" ::1")]
    public void Text_that_is_no_address_is_not_read(string text)
    {
        Assert.Throws<FormatException>(() => AthenaRowMapper.ConvertValue(text, typeof(IPAddress)));
    }

    [Fact]
    public void An_address_is_a_plain_column_that_is_selected_as_it_is()
    {
        Assert.Equal(AthenaColumnKind.Scalar, AthenaRowMapper.GetKind(typeof(IPAddress)));
        Assert.Equal(AthenaColumnKind.Scalar, AthenaRowMapper.GetKind(typeof(IPAddress)));
        Assert.False(AthenaEntityMap.For<Peer>().FindByColumn("ip")!.IsConverted);
    }

    // ---- rows

    [Fact]
    public void A_row_is_read_with_its_addresses()
    {
        var peers = AthenaRowMapper.Map<Peer>(new AthenaResultSet(
            ["id", "ip", "gateway"],
            [["a", "192.168.0.1", "2001:db8::1"], ["b", null, "0.0.0.0"]]));

        Assert.Equal(IPAddress.Parse("192.168.0.1"), peers[0].Ip);
        Assert.Equal(IPAddress.Parse("2001:db8::1"), peers[0].Gateway);
        Assert.Null(peers[1].Ip);
        Assert.Equal(IPAddress.Any, peers[1].Gateway);
    }

    [Fact]
    public void The_address_the_engine_prints_for_an_ipv4_in_ipv6_is_an_ipv4_address()
    {
        // The engine keeps every address in 16 bytes and prints those of ::ffff:0:0/96 as IPv4: 1.2.3.4 and ::ffff:1.2.3.4 are one value.
        var peer = Assert.Single(AthenaRowMapper.Map<Peer>(new AthenaResultSet(["id", "ip"], [["a", "1.2.3.4"]])));

        Assert.Equal(System.Net.Sockets.AddressFamily.InterNetwork, peer.Ip!.AddressFamily);
    }

    [Fact]
    public void A_text_that_is_no_address_is_an_invalid_value_and_the_message_has_not_the_text()
    {
        var result = new AthenaResultSet(["id", "ip"], [["a", "10.0.0.256"]])
        {
            ColumnInfo = [new AthenaColumnInfo("id", "varchar", 0, 0, true), new AthenaColumnInfo("ip", "ipaddress", 0, 0, true)]
        };

        var error = Assert.ThrowsAny<GraphQLException>(() => AthenaRowMapper.Map<Peer>(result)).Errors[0];

        Assert.Equal(AthenaErrorCodes.InvalidValue, error.Code);
        Assert.Equal("The value of `ip` in row 1 cannot be read as IPAddress. The column is ipaddress in Athena.", error.Message);
        Assert.DoesNotContain("10.0.0.256", error.Message);
    }

    [Fact]
    public void A_text_that_is_no_address_becomes_null_when_the_settings_allow_it_and_is_counted()
    {
        using var probe = MetricsProbe.Start();
        var options = new AthenaOptions { InvalidValueHandling = AthenaInvalidValueHandling.UseNull };

        var peers = AthenaRowMapper.Map<Peer>(
            new AthenaResultSet(["id", "ip", "gateway"], [["a", "nope", "1.1.1.1"], ["b", "fe80::1%2", "1.1.1.1"], ["c", "8.8.8.8", "1.1.1.1"]]),
            options);

        Assert.Null(peers[0].Ip);
        Assert.Null(peers[1].Ip);
        Assert.Equal(IPAddress.Parse("8.8.8.8"), peers[2].Ip);
        Assert.Equal(2, probe.Sum("athena.values.replaced"));
    }

    [Fact]
    public void A_null_in_a_property_that_has_to_have_a_value_follows_the_null_rules()
    {
        var error = Assert.ThrowsAny<GraphQLException>(
            () => AthenaRowMapper.Map<Peer>(new AthenaResultSet(["id", "gateway"], [["a", null]]))).Errors[0];

        Assert.Equal(AthenaErrorCodes.NullValue, error.Code);

        var kept = AthenaRowMapper.Map<Peer>(
            new AthenaResultSet(["id", "gateway"], [["a", null]]),
            new AthenaOptions { NullHandling = AthenaNullHandling.UseDefault });

        Assert.Equal(IPAddress.None, kept.Single().Gateway);
    }

    // ---- addresses inside complex values

    [Fact]
    public async Task An_address_in_a_collection_is_turned_into_text_because_the_engine_cannot_cast_it_to_json()
    {
        var runner = new FakeRunner();

        await ExecuteAsync("{ peers { hops names { key value } route { next } } }", runner: runner);

        Assert.Equal(
            "SELECT "
            + """CAST(transform("hops", x0 -> CAST(x0 AS varchar)) AS JSON) AS "hops", """
            + """CAST(transform_values("names", (k0, v0) -> CAST(v0 AS varchar)) AS JSON) AS "names", """
            + """CAST(IF("route" IS NULL, NULL, map_from_entries(ARRAY[ROW('next', CAST(CAST("route"."next" AS varchar) AS JSON))])) AS JSON) AS "route" """
            + """FROM "peers" LIMIT 100""",
            runner.Sql);
    }

    [Fact]
    public void Addresses_in_collections_are_read_from_the_text_of_the_engine()
    {
        var peers = AthenaRowMapper.Map<Peer>(new AthenaResultSet(
            ["id", "hops", "names", "route"],
            [["a", """["10.0.0.2",null,"2001:db8::1"]""", """{"gw":"10.0.0.254","none":null}""", """{"next":"10.1.1.1"}"""]]));

        var peer = Assert.Single(peers);

        Assert.Equal([IPAddress.Parse("10.0.0.2"), null, IPAddress.Parse("2001:db8::1")], peer.Hops);
        Assert.Equal(IPAddress.Parse("10.0.0.254"), peer.Names!["gw"]);
        Assert.Null(peer.Names["none"]);
        Assert.Equal(IPAddress.Parse("10.1.1.1"), peer.Route!.Next);
    }

    [Fact]
    public void A_text_in_a_collection_that_is_no_address_is_an_invalid_value_that_names_the_place()
    {
        var error = Assert.ThrowsAny<GraphQLException>(
            () => AthenaRowMapper.Map<Peer>(new AthenaResultSet(["id", "hops"], [["a", """["10.0.0.2","bad"]"""]]))).Errors[0];

        Assert.Equal(AthenaErrorCodes.InvalidValue, error.Code);
        Assert.DoesNotContain("bad", error.Message);
    }

    // The operators the row query hangs on its expression trees: they follow the order of the engine, the 16 bytes.
    [Theory]
    [InlineData("::1", "1.2.3.4", -1)]
    [InlineData("1.2.3.4", "9.0.0.1", -1)]
    [InlineData("255.255.255.255", "2001:db8::1", -1)]
    [InlineData("10.0.0.1", "10.0.0.1", 0)]
    [InlineData("::ffff:10.0.0.1", "10.0.0.1", 0)]
    [InlineData("2001:db8::2", "2001:db8::1", 1)]
    [InlineData("0.0.0.0", "::", 1)]
    public void The_comparison_of_addresses_follows_the_order_of_the_engine(string left, string right, int sign)
    {
        var a = IPAddress.Parse(left);
        var b = IPAddress.Parse(right);

        Assert.Equal(sign > 0, AthenaIpAddress.Greater(a, b));
        Assert.Equal(sign >= 0, AthenaIpAddress.GreaterOrEqual(a, b));
        Assert.Equal(sign < 0, AthenaIpAddress.Less(a, b));
        Assert.Equal(sign <= 0, AthenaIpAddress.LessOrEqual(a, b));
    }

    // ---- literals

    [Theory]
    [InlineData("192.168.0.1", "IPADDRESS '192.168.0.1'")]
    [InlineData("0.0.0.0", "IPADDRESS '0.0.0.0'")]
    [InlineData("255.255.255.255", "IPADDRESS '255.255.255.255'")]
    [InlineData("2001:db8::1", "IPADDRESS '2001:db8::1'")]
    [InlineData("2001:DB8:0:0:0:0:0:1", "IPADDRESS '2001:db8::1'")]
    [InlineData("::1", "IPADDRESS '::1'")]
    [InlineData("::", "IPADDRESS '::'")]
    [InlineData("::ffff:1.2.3.4", "IPADDRESS '::ffff:1.2.3.4'")]
    // The scope id names an interface of this computer: the engine has none, and it reads a scope and drops it.
    [InlineData("fe80::1%7", "IPADDRESS 'fe80::1'")]
    public void An_address_is_written_as_an_ipaddress_literal(string address, string expected)
    {
        Assert.Equal(expected, PrestoSqlFormatter.FormatValue(IPAddress.Parse(address)));
    }

    [Fact]
    public void The_constants_of_ipaddress_have_literals_the_engine_reads()
    {
        Assert.Equal("IPADDRESS '255.255.255.255'", PrestoSqlFormatter.FormatValue(IPAddress.Broadcast));
        Assert.Equal("IPADDRESS '127.0.0.1'", PrestoSqlFormatter.FormatValue(IPAddress.Loopback));
        Assert.Equal("IPADDRESS '::1'", PrestoSqlFormatter.FormatValue(IPAddress.IPv6Loopback));
        Assert.Equal("IPADDRESS '::'", PrestoSqlFormatter.FormatValue(IPAddress.IPv6Any));
    }

    [Fact]
    public void What_is_written_is_read_back_the_same()
    {
        foreach (var text in new[] { "0.0.0.0", "1.2.3.4", "255.255.255.255", "::1", "::", "2001:db8::1", "fe80::1", "2001:db8:85a3::8a2e:370:7334", "::ffff:1.2.3.4" })
        {
            var address = IPAddress.Parse(text);
            var literal = PrestoSqlFormatter.FormatValue(address);
            var printed = literal["IPADDRESS '".Length..^1];

            Assert.Equal(address, AthenaRowMapper.ConvertValue(printed, typeof(IPAddress)));
        }
    }

    [Fact]
    public void A_list_of_addresses_is_written_as_a_list_of_literals()
    {
        Assert.Equal(
            "(IPADDRESS '10.0.0.1', IPADDRESS '2001:db8::1')",
            PrestoSqlFormatter.FormatList(new[] { IPAddress.Parse("10.0.0.1"), IPAddress.Parse("2001:db8::1") }));
    }

    [Fact]
    public void The_literal_of_an_address_stays_in_the_text_of_the_statement_for_execution_parameters()
    {
        var literal = PrestoSqlFormatter.FormatValue(IPAddress.Parse("10.0.0.1"));
        var sql = $"""SELECT "id" FROM "peers" WHERE "ip" = {literal} AND "id" = 'p-1'""";

        // as it is with and without the typed literals of the statement
        foreach (var typed in new[] { false, true })
        {
            var statement = PrestoSqlAntlrProcessor.ValidateAndParameterize(sql, parameterizeTypedLiterals: typed);

            Assert.Equal($"""SELECT "id" FROM "peers" WHERE "ip" = {literal} AND "id" = ?""", statement.Sql);
            Assert.Equal(["'p-1'"], statement.Parameters);
        }
    }

    [Fact]
    public async Task The_gateway_sends_the_address_of_a_filter_in_the_text_and_the_rest_as_parameters()
    {
        var json = await ExecuteAsync(
            """{ peers(where: { id: { eq: "p-1" }, ip: { gt: "10.0.0.1" } }) { id } }""",
            configure: o =>
            {
                o.UseExecutionParameters = true;
                o.ParameterizeTypedLiterals = true;
            });

        Assert.DoesNotContain("errors", json);
        Assert.Equal("""SELECT "id" FROM "peers" WHERE "id" = ? AND "ip" > IPADDRESS '10.0.0.1' LIMIT 100""", _runner.Sql);
        Assert.Equal(["'p-1'"], _runner.Parameters);
    }

    [Fact]
    public void The_address_of_a_statement_is_not_in_the_text_that_is_logged()
    {
        Assert.Equal(
            """SELECT "id" FROM "peers" WHERE "ip" = ?""",
            PrestoSqlAntlrProcessor.Redact("""SELECT "id" FROM "peers" WHERE "ip" = IPADDRESS '10.0.0.1'"""));
    }

    // ---- GraphQL

    [Fact]
    public async Task An_address_is_an_ip_address_in_the_schema_and_in_the_response()
    {
        var executor = await BuildAsync();

        var sdl = executor.Schema.ToString();

        Assert.Contains("scalar IpAddress", sdl);
        Assert.Contains("ip: IpAddress", sdl);
        Assert.Contains("gateway: IpAddress!", sdl);
        Assert.Contains("input IpAddressOperationFilterInput", sdl);
        Assert.Contains("ip: IpAddressOperationFilterInput", sdl);
        Assert.Contains("ip: SortEnumType", sdl);
        Assert.Contains("gateway: SortEnumType", sdl);

        var json = (await executor.ExecuteAsync("{ peers { id ip gateway } }")).ToJson();

        Assert.Contains("\"ip\": \"192.168.0.1\"", json);
        Assert.Contains("\"gateway\": \"10.0.0.254\"", json);
        Assert.Equal("""SELECT "id", "ip", "gateway" FROM "peers" LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task An_address_a_resolver_returns_has_no_scope_in_the_response()
    {
        var executor = await BuildAsync();

        var json = (await executor.ExecuteAsync("{ local }")).ToJson();

        Assert.Contains("\"local\": \"fe80::1\"", json);
        Assert.Equal("fe80::1", Assert.IsType<StringValueNode>(new AthenaIpAddressType().ValueToLiteral(IPAddress.Parse("fe80::1%7"))).Value);
    }

    [Theory]
    [InlineData("10.0.0.1", "10.0.0.1")]
    [InlineData("2001:db8::1", "2001:db8::1")]
    // printed the way .NET prints it, which is the way the engine does
    [InlineData("::1", "::1")]
    [InlineData("2001:0db8:0:0:0:0:0:1", "2001:db8::1")]
    public async Task The_response_has_the_canonical_text_of_the_address(string raw, string expected)
    {
        var runner = new FakeRunner { ResultSet = new AthenaResultSet(["id", "ip", "gateway"], [["a", raw, "0.0.0.0"]]) };

        var json = await ExecuteAsync("{ peers { ip } }", runner: runner);

        Assert.Contains($"\"ip\": \"{expected}\"", json);
    }

    [Fact]
    public async Task An_address_that_is_null_is_null_in_the_response()
    {
        var runner = new FakeRunner { ResultSet = new AthenaResultSet(["id", "ip", "gateway"], [["a", null, "1.1.1.1"]]) };

        var json = await ExecuteAsync("{ peers { ip } }", runner: runner);

        Assert.Contains("\"ip\": null", json);
    }

    [Theory]
    [InlineData("eq: \"10.0.0.1\"", "\"ip\" = IPADDRESS '10.0.0.1'")]
    [InlineData("neq: \"10.0.0.1\"", "\"ip\" <> IPADDRESS '10.0.0.1'")]
    [InlineData("gt: \"10.0.0.1\"", "\"ip\" > IPADDRESS '10.0.0.1'")]
    [InlineData("gte: \"2001:db8::1\"", "\"ip\" >= IPADDRESS '2001:db8::1'")]
    [InlineData("lt: \"192.168.0.0\"", "\"ip\" < IPADDRESS '192.168.0.0'")]
    [InlineData("lte: \"::1\"", "\"ip\" <= IPADDRESS '::1'")]
    [InlineData("ngt: \"10.0.0.1\"", "NOT (\"ip\" > IPADDRESS '10.0.0.1')")]
    [InlineData("in: [\"10.0.0.1\", \"2001:db8::1\"]", "\"ip\" IN (IPADDRESS '10.0.0.1', IPADDRESS '2001:db8::1')")]
    [InlineData("nin: [\"10.0.0.1\"]", "\"ip\" NOT IN (IPADDRESS '10.0.0.1')")]
    [InlineData("neqOrNull: \"10.0.0.1\"", "(\"ip\" IS NULL OR \"ip\" <> IPADDRESS '10.0.0.1')")]
    [InlineData("eq: null", "\"ip\" IS NULL")]
    // the same address in another form is one address
    [InlineData("eq: \"2001:DB8:0:0:0:0:0:1\"", "\"ip\" = IPADDRESS '2001:db8::1'")]
    public async Task A_filter_compares_the_column_with_an_ipaddress_literal(string where, string expected)
    {
        var json = await ExecuteAsync($"{{ peers(where: {{ ip: {{ {where} }} }}) {{ id }} }}");

        Assert.DoesNotContain("errors", json);
        Assert.Equal($"""SELECT "id" FROM "peers" WHERE {expected} LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_filter_on_a_property_that_cannot_be_null_has_the_same_literal()
    {
        await ExecuteAsync("""{ peers(where: { gateway: { lte: "10.255.255.255" } }) { id } }""");

        Assert.Equal("""SELECT "id" FROM "peers" WHERE "gateway" <= IPADDRESS '10.255.255.255' LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task An_address_in_a_variable_is_a_literal_too()
    {
        var executor = await BuildAsync();

        var json = (await executor.ExecuteAsync(
            OperationRequestBuilder.New()
                .SetDocument("query($ip: IpAddress, $list: [IpAddress!]) { peers(where: { ip: { eq: $ip }, gateway: { in: $list } }) { id } }")
                .SetVariableValues(new Dictionary<string, object?> { ["ip"] = "2001:DB8::1", ["list"] = new[] { "10.0.0.1", "10.0.0.2" } })
                .Build())).ToJson();

        Assert.DoesNotContain("errors", json);
        Assert.Equal(
            """SELECT "id" FROM "peers" WHERE "ip" = IPADDRESS '2001:db8::1' AND "gateway" IN (IPADDRESS '10.0.0.1', IPADDRESS '10.0.0.2') LIMIT 100""",
            _runner.Sql);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("1.2.3")]
    [InlineData("1.2.3.4.5")]
    [InlineData("256.0.0.1")]
    [InlineData("01.2.3.4")]
    [InlineData("1")]
    [InlineData("1.2.3.4/24")]
    [InlineData("fe80::1%eth0")]
    [InlineData("[::1]")]
    [InlineData(" 10.0.0.1")]
    [InlineData("10.0.0.1' OR '1'='1")]
    [InlineData("10.0.0.1'; DROP TABLE peers; --")]
    public async Task A_value_that_is_no_address_never_reaches_the_query(string value)
    {
        var executor = await BuildAsync();

        // as a literal of the query
        var inline = (await executor.ExecuteAsync($$"""{ peers(where: { ip: { eq: "{{value}}" } }) { id } }""")).ToJson();

        Assert.Contains("errors", inline);
        Assert.Contains("IpAddress", inline);

        // and as a variable
        var variable = (await executor.ExecuteAsync(
            OperationRequestBuilder.New()
                .SetDocument("query($ip: IpAddress) { peers(where: { ip: { eq: $ip } }) { id } }")
                .SetVariableValues(new Dictionary<string, object?> { ["ip"] = value })
                .Build())).ToJson();

        Assert.Contains("errors", variable);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task A_number_or_a_boolean_is_no_address()
    {
        var executor = await BuildAsync();

        foreach (var literal in new[] { "5", "true", "1.5", "[\"10.0.0.1\"]" })
        {
            // the validation of the query refuses a literal that is no string, before a value is coerced
            Assert.Contains("does not match the field type", (await executor.ExecuteAsync($"{{ peers(where: {{ ip: {{ eq: {literal} }} }}) {{ id }} }}")).ToJson());
        }

        Assert.Contains(
            "errors",
            (await executor.ExecuteAsync(
                OperationRequestBuilder.New()
                    .SetDocument("query($ip: IpAddress) { peers(where: { ip: { eq: $ip } }) { id } }")
                    .SetVariableValues(new Dictionary<string, object?> { ["ip"] = 167772161 })
                    .Build())).ToJson());
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task An_address_is_sorted_by_the_engine()
    {
        await ExecuteAsync("{ peers(order: [{ ip: DESC_NULLS_FIRST }, { gateway: ASC }]) { id } }");

        Assert.Equal("""SELECT "id" FROM "peers" ORDER BY "ip" DESC NULLS FIRST, "gateway" ASC LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_condition_written_in_code_has_the_literal_too()
    {
        await ExecuteAsync("{ known { id } }");

        Assert.Equal(
            """SELECT "id" FROM "peers" WHERE "ip" = IPADDRESS '10.0.0.1' AND "ip" IN (IPADDRESS '10.0.0.2', IPADDRESS '2001:db8::1') AND "gateway" <> IPADDRESS '::' LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public async Task A_condition_written_in_code_with_an_address_that_has_a_scope_has_none_in_the_literal()
    {
        await ExecuteAsync("{ scoped { id } }");

        Assert.Equal("""SELECT "id" FROM "peers" WHERE "ip" = IPADDRESS 'fe80::1' LIMIT 100""", _runner.Sql);
    }

    // ---- cursors

    [Fact]
    public void A_cursor_over_an_address_compares_the_column_with_the_literal()
    {
        var item = new AthenaSortItem(AthenaEntityMap.For<Peer>().FindByColumn("ip")!, Descending: false);

        Assert.Equal(
            """("ip" > IPADDRESS '10.0.0.1' OR "ip" IS NULL)""",
            AthenaCursor.CreatePredicate([item], [IPAddress.Parse("10.0.0.1")]));
        Assert.Equal(
            """("ip" < IPADDRESS '2001:db8::1' OR "ip" IS NULL)""",
            AthenaCursor.CreatePredicate([item with { Descending = true }], [IPAddress.Parse("2001:db8::1")]));
        Assert.Equal(
            """("ip" < IPADDRESS '10.0.0.1')""",
            AthenaCursor.CreatePredicate([item], [IPAddress.Parse("10.0.0.1")], backward: true));
    }

    [Fact]
    public void A_cursor_keeps_the_address_of_the_row_it_points_at_as_text()
    {
        var map = AthenaEntityMap.For<Peer>();
        var items = new[] { new AthenaSortItem(map.FindByColumn("ip")!, Descending: false), new AthenaSortItem(map.FindByColumn("id")!, Descending: false) };

        foreach (var text in new[] { "10.0.0.1", "2001:db8::1", "::", "255.255.255.255" })
        {
            var cursor = AthenaCursor.Encode(new Peer { Id = "a", Ip = IPAddress.Parse(text) }, items);

            Assert.Equal($"[\"{text}\",\"a\"]", Encoding.UTF8.GetString(Convert.FromBase64String(cursor)));

            var values = AthenaCursor.Decode(cursor, items);

            Assert.Equal(IPAddress.Parse(text), values[0]);
            Assert.Equal("a", values[1]);
        }

        var none = AthenaCursor.Decode(AthenaCursor.Encode(new Peer { Id = "b" }, items), items);

        Assert.Null(none[0]);
    }

    [Fact]
    public void A_cursor_keeps_no_scope_of_an_address()
    {
        var map = AthenaEntityMap.For<Peer>();
        var items = new[] { new AthenaSortItem(map.FindByColumn("ip")!, Descending: false), new AthenaSortItem(map.FindByColumn("id")!, Descending: false) };

        var cursor = AthenaCursor.Encode(new Peer { Id = "a", Ip = IPAddress.Parse("fe80::1%7") }, items);

        Assert.Equal("[\"fe80::1\",\"a\"]", Encoding.UTF8.GetString(Convert.FromBase64String(cursor)));
    }

    [Fact]
    public void The_converter_of_a_cursor_reads_text_that_is_an_address_and_nothing_else()
    {
        var options = new JsonSerializerOptions { Converters = { new AthenaIpAddressJsonConverter() } };

        Assert.Equal(IPAddress.Parse("10.0.0.1"), JsonSerializer.Deserialize<IPAddress>("\"10.0.0.1\"", options));
        Assert.Equal("\"2001:db8::1\"", JsonSerializer.Serialize(IPAddress.Parse("2001:DB8:0:0:0:0:0:1"), options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<IPAddress>("10", options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<IPAddress>("\"1.2.3\"", options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<IPAddress>("{}", options));
    }

    [Theory]
    [InlineData("""["not an address","a"]""")]
    [InlineData("""[10,"a"]""")]
    [InlineData("""[{"AddressFamily":2},"a"]""")]
    [InlineData("""["fe80::1%2","a"]""")]
    public void A_cursor_with_a_value_that_is_no_address_is_invalid(string json)
    {
        var map = AthenaEntityMap.For<Peer>();
        var items = new[] { new AthenaSortItem(map.FindByColumn("ip")!, Descending: false), new AthenaSortItem(map.FindByColumn("id")!, Descending: false) };

        var error = Assert.ThrowsAny<GraphQLException>(() => AthenaCursor.Decode(Convert.ToBase64String(Encoding.UTF8.GetBytes(json)), items)).Errors[0];

        Assert.Equal(AthenaErrorCodes.InvalidCursor, error.Code);
    }

    [Fact]
    public async Task A_page_after_a_cursor_continues_after_the_address_and_the_end_cursor_holds_the_address()
    {
        var runner = new FakeRunner
        {
            ResultSet = new AthenaResultSet(["id", "ip", "gateway"], [["p-1", "10.0.0.1", "1.1.1.1"], ["p-2", "2001:db8::1", "1.1.1.1"]])
        };

        var first = await ExecuteAsync(
            "{ peerPages(first: 1, order: [{ ip: ASC }]) { nodes { id } pageInfo { hasNextPage endCursor } } }",
            runner: runner);

        Assert.Equal("""SELECT "id", "ip" FROM "peers" ORDER BY "ip" ASC, "id" ASC LIMIT 2""", runner.Sql);
        Assert.Contains($"\"endCursor\": \"{Cursor("""["10.0.0.1","p-1"]""")}\"", first);

        await ExecuteAsync(
            $$"""{ peerPages(first: 1, after: "{{Cursor("""["10.0.0.1","p-1"]""")}}", order: [{ ip: ASC }]) { nodes { id } } }""",
            runner: runner);

        Assert.Equal(
            """SELECT "id", "ip" FROM "peers" WHERE (("ip" > IPADDRESS '10.0.0.1' OR "ip" IS NULL) OR ("ip" = IPADDRESS '10.0.0.1' AND "id" > 'p-1')) ORDER BY "ip" ASC, "id" ASC LIMIT 2""",
            runner.Sql);

        // and backward from the address of an IPv6 value
        await ExecuteAsync(
            $$"""{ peerPages(last: 1, before: "{{Cursor("""["2001:db8::1","p-2"]""")}}", order: [{ ip: ASC }]) { nodes { id } } }""",
            runner: runner);

        Assert.Contains("""("ip" < IPADDRESS '2001:db8::1'""", runner.Sql);
    }

    private static string Cursor(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json));

    // ---- aggregation

    [Fact]
    public async Task An_address_is_a_key_and_has_a_least_and_a_greatest_but_no_sum_or_average()
    {
        var runner = new FakeRunner
        {
            ResultSet = new AthenaResultSet(["k_ip", "count", "min_ip", "max_ip"], [["10.0.0.1", "2", "1.2.3.4", "2001:db8::1"]])
        };

        var json = await ExecuteAsync(
            "{ peersAggregate(groupBy: [IP]) { keys { ip } count min { ip } max { ip } } }",
            runner: runner);

        Assert.DoesNotContain("errors", json);
        Assert.Equal(
            """SELECT "ip" AS "k_ip", count(*) AS "count", min("ip") AS "min_ip", max("ip") AS "max_ip" FROM "peers" GROUP BY "ip" LIMIT 100""",
            runner.Sql);
        Assert.Contains("\"ip\": \"10.0.0.1\"", json);
        Assert.Contains("\"ip\": \"1.2.3.4\"", json);
        Assert.Contains("\"ip\": \"2001:db8::1\"", json);

        Assert.Contains("errors", await ExecuteAsync("{ peersAggregate { sum { ip } } }", runner: runner));
        Assert.Contains("errors", await ExecuteAsync("{ peersAggregate { avg { ip } } }", runner: runner));
        Assert.Contains("errors", await ExecuteAsync("{ peersAggregate { approxPercentile(percentile: 0.5) { ip } } }", runner: runner));
        Assert.DoesNotContain("\"errors\"", await ExecuteAsync("{ peersAggregate { sum { attempts } } }", runner: runner));
    }

    [Fact]
    public async Task The_elements_of_an_array_of_addresses_are_grouped()
    {
        var runner = new FakeRunner { ResultSet = new AthenaResultSet(["k_hops", "count"], [["10.0.0.2", "2"], [null, "1"]]) };

        var json = await ExecuteAsync("{ peersAggregate(groupByElement: HOPS, order: [{ element: HOPS }]) { keys { hops } count } }", runner: runner);

        Assert.DoesNotContain("errors", json);
        Assert.Equal(
            """SELECT "athena_e" AS "k_hops", count(*) AS "count" FROM "peers" CROSS JOIN UNNEST ("hops") AS "athena_u" ("athena_e") GROUP BY "athena_e" ORDER BY "athena_e" ASC LIMIT 100""",
            runner.Sql);
        Assert.Contains("\"hops\": \"10.0.0.2\"", json);
    }

    [Fact]
    public async Task The_distinct_addresses_are_counted_by_the_engine()
    {
        var runner = new FakeRunner { ResultSet = new AthenaResultSet(["countdistinct_ip", "approxdistinct_ip"], [["3", "3"]]) };

        var json = await ExecuteAsync("{ peersAggregate { countDistinct { ip } approxDistinct { ip } } }", runner: runner);

        Assert.DoesNotContain("errors", json);
        Assert.Equal(
            """SELECT count(DISTINCT "ip") AS "countdistinct_ip", approx_distinct("ip") AS "approxdistinct_ip" FROM "peers" LIMIT 100""",
            runner.Sql);
    }

    [Fact]
    public async Task The_addresses_of_a_group_are_gathered_through_text_because_the_engine_does_not_cast_them_to_json()
    {
        var runner = new FakeRunner
        {
            ResultSet = new AthenaResultSet(
                ["arrayagg_ip_attempts_asc_5", "listagg_ip_attempts_asc_207C20"],
                [["[\"10.0.0.1\",\"2001:db8::1\"]", "10.0.0.1 | 2001:db8::1"]])
        };

        var json = await ExecuteAsync(
            """{ peersAggregate { arrayAgg { ip(orderBy: ATTEMPTS, limit: 5) } listAgg { ip(orderBy: ATTEMPTS, separator: " | ") } } }""",
            runner: runner);

        Assert.DoesNotContain("errors", json);
        Assert.Equal(
            """SELECT CAST(transform(slice(array_agg("ip" ORDER BY "attempts" ASC) FILTER (WHERE "ip" IS NOT NULL), 1, 5), x0 -> CAST(x0 AS varchar)) AS JSON) AS "arrayagg_ip_attempts_asc_5", listagg (CAST("ip" AS varchar), ' | ' ON OVERFLOW TRUNCATE '...' WITH COUNT) WITHIN GROUP (ORDER BY "attempts" ASC) AS "listagg_ip_attempts_asc_207C20" FROM "peers" LIMIT 100""",
            runner.Sql);
        Assert.Contains("\"10.0.0.1\"", json);
        Assert.Contains("\"2001:db8::1\"", json);
        Assert.Contains("\"10.0.0.1 | 2001:db8::1\"", json);
    }

    // ---- a column of text

    [Fact]
    public async Task A_column_of_text_is_cast_by_the_engine_when_the_property_says_so_and_the_addresses_are_compared_as_addresses()
    {
        var runner = new FakeRunner { ResultSet = new AthenaResultSet(["id", "client_ip"], [["v-1", "10.0.0.1"]]) };

        var json = await ExecuteAsync(
            """{ visits(where: { client: { gte: "10.0.0.0" } }, order: [{ client: ASC }]) { id client } }""",
            runner: runner);

        Assert.DoesNotContain("errors", json);
        Assert.Equal(
            """SELECT "id", TRY_CAST("client_ip" AS ipaddress) AS "client_ip" FROM "visits" WHERE (TRY_CAST("client_ip" AS ipaddress)) >= IPADDRESS '10.0.0.0' ORDER BY (TRY_CAST("client_ip" AS ipaddress)) ASC LIMIT 100""",
            runner.Sql);
        Assert.Contains("\"client\": \"10.0.0.1\"", json);
    }

    [Fact]
    public async Task A_column_of_text_that_holds_the_canonical_form_is_compared_as_text_through_the_converter()
    {
        var runner = new FakeRunner { ResultSet = new AthenaResultSet(["id", "label"], [["v-1", "2001:db8::1"]]) };

        var json = await ExecuteAsync(
            """{ marked(where: { label: { in: ["10.0.0.1", "2001:DB8::1"] } }) { id label } }""",
            runner: runner);

        Assert.DoesNotContain("errors", json);
        Assert.Equal(
            """SELECT "id", "label" FROM "marks" WHERE "label" IN ('10.0.0.1', '2001:db8::1') LIMIT 100""",
            runner.Sql);
        Assert.Contains("\"label\": \"2001:db8::1\"", json);
    }

    [Fact]
    public void The_converter_of_text_writes_the_canonical_form_and_reads_what_the_engine_reads()
    {
        var converter = new AthenaIpAddressTextConverter();

        Assert.Equal("2001:db8::1", converter.ToStored(IPAddress.Parse("2001:DB8:0:0:0:0:0:1")));
        Assert.Equal("10.0.0.1", converter.ToStored(IPAddress.Parse("10.0.0.1")));
        // the scope names an interface of this computer: the column does not get it
        Assert.Equal("fe80::1", converter.ToStored(IPAddress.Parse("fe80::1%7")));
        Assert.Equal(IPAddress.Parse("10.0.0.1"), converter.FromStored("10.0.0.1"));
        Assert.Throws<FormatException>(() => converter.FromStored("10.0.0"));
    }

    // ---- the table check

    [Theory]
    [InlineData("ipaddress")]
    [InlineData("IPADDRESS")]
    public async Task A_column_that_holds_addresses_fits_an_address_property(string type)
    {
        Assert.Empty(await CheckAsync(typeof(Hosted), type));
    }

    [Theory]
    [InlineData("string", "the column is a text value, the property expects ipaddress.")]
    [InlineData("varchar(15)", "the column is a text value, the property expects ipaddress.")]
    [InlineData("bigint", "the column is an integer value, the property expects ipaddress.")]
    [InlineData("double", "the column is a floating value, the property expects ipaddress.")]
    [InlineData("uuid", "the column is a uuid value, the property expects ipaddress.")]
    [InlineData("interval day to second", "the column is an interval value, the property expects ipaddress.")]
    public async Task A_column_that_cannot_hold_an_address_is_found_and_the_finding_says_what_to_do_with_text(string type, string reason)
    {
        var finding = Assert.Single(await CheckAsync(typeof(Hosted), type));

        Assert.Contains(reason, finding);

        if (type is "string" or "varchar(15)")
        {
            Assert.Contains("TryCast", finding);
            Assert.Contains(nameof(AthenaIpAddressTextConverter), finding);
        }
    }

    [Fact]
    public async Task A_column_of_text_fits_a_property_that_casts_it_or_converts_it()
    {
        Assert.Empty(await CheckAsync(typeof(Visit), "string", "client_ip"));
        Assert.Empty(await CheckAsync(typeof(Mark), "varchar", "label"));
    }

    [Fact]
    public async Task A_property_that_cannot_read_a_column_of_addresses_is_found()
    {
        var finding = Assert.Single(await CheckAsync(typeof(Counted), "ipaddress"));

        Assert.EndsWith("the column is an ipaddress value, the property expects integer.", finding);
    }

    [Fact]
    public async Task A_text_property_still_reads_a_column_that_holds_addresses()
    {
        Assert.Empty(await CheckAsync(typeof(Texted), "ipaddress"));
    }

    // ---- rows without a class of their own

    [Theory]
    [InlineData("ipaddress")]
    [InlineData("IPADDRESS")]
    [InlineData("  ipaddress  ")]
    public void The_type_of_a_column_of_addresses_is_known_to_the_dynamic_types(string text)
    {
        var type = AthenaDataType.Parse(text);

        Assert.Equal(AthenaTypeKind.IpAddress, type.Kind);
        Assert.Equal("ipaddress", type.ToString());
        Assert.Equal(AthenaDataType.Of(AthenaTypeKind.IpAddress), type);
    }

    [Fact]
    public void An_address_nests_like_any_type_and_a_field_may_be_named_after_it()
    {
        Assert.Equal("array(ipaddress)", AthenaDataType.Parse("array<ipaddress>").ToString());
        Assert.Equal("map(varchar, ipaddress)", AthenaDataType.Parse("map(varchar, ipaddress)").ToString());

        var row = AthenaDataType.Parse("row(ip ipaddress, ipaddress ipaddress, \"day\" ipaddress)");

        Assert.Equal(["ip", "ipaddress", "day"], row.Fields.Select(f => f.Name));
        Assert.All(row.Fields, f => Assert.Equal(AthenaTypeKind.IpAddress, f.Type.Kind));

        var hive = AthenaDataType.Parse("struct<ip:ipaddress>");

        Assert.Equal("ip", hive.Fields[0].Name);
        Assert.Equal(AthenaTypeKind.IpAddress, hive.Fields[0].Type.Kind);

        var unnamed = AthenaDataType.Parse("row(ipaddress, double)");

        Assert.Equal([null, null], unnamed.Fields.Select(f => f.Name));
        Assert.Equal([AthenaTypeKind.IpAddress, AthenaTypeKind.Double], unnamed.Fields.Select(f => f.Type.Kind));
    }

    [Fact]
    public async Task A_catalog_that_lists_a_column_of_addresses_leaves_it_in_the_table()
    {
        var athena = Substitute.For<IAmazonAthena>();
        athena.GetTableMetadataAsync(Arg.Any<GetTableMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetTableMetadataResponse
            {
                TableMetadata = new TableMetadata
                {
                    Name = "hosts",
                    Columns = [new Column { Name = "id", Type = "string" }, new Column { Name = "ip", Type = "ipaddress" }, new Column { Name = "hops", Type = "array<ipaddress>" }]
                }
            });

        var catalog = new AthenaTableCatalog(athena, Options.Create(new AthenaOptions { Database = "zoo" }), TimeProvider.System);
        var definition = await catalog.GetTableAsync(new AthenaTable("hosts"));

        Assert.Equal(["id", "ip", "hops"], definition.Columns.Select(c => c.Name));
        Assert.Equal(AthenaTypeKind.IpAddress, definition.Columns[1].Type.Kind);
        Assert.Empty(definition.Unsupported);
    }

    [Fact]
    public void A_query_over_rows_takes_an_address_as_text_or_as_an_address()
    {
        var query = RowFactory().Create(HostsDefinition())
            .Where("ip", AthenaRowOperator.Greater, "10.0.0.1")
            .Where("ip", AthenaRowOperator.Less, IPAddress.Parse("2001:db8::1"))
            .Where("ip", AthenaRowOperator.NotEqual, "::1")
            .Where("ip", AthenaRowOperator.GreaterOrEqual, "1.2.3.4")
            .Where("ip", AthenaRowOperator.LessOrEqual, "255.255.255.255")
            .Where("ip", AthenaRowOperator.Equal, "192.168.0.1");

        Assert.Equal(
            """SELECT "id", "ip" FROM "hosts" WHERE "ip" > IPADDRESS '10.0.0.1' AND "ip" < IPADDRESS '2001:db8::1' AND "ip" <> IPADDRESS '::1' AND "ip" >= IPADDRESS '1.2.3.4' AND "ip" <= IPADDRESS '255.255.255.255' AND "ip" = IPADDRESS '192.168.0.1' LIMIT 100""",
            query.Print());
        Assert.Throws<ArgumentException>(() => RowFactory().Create(HostsDefinition()).Where("ip", AthenaRowOperator.Greater, "somewhere"));
        Assert.Throws<ArgumentException>(() => RowFactory().Create(HostsDefinition()).Where("ip", AthenaRowOperator.Equal, "1.2.3"));
    }

    [Fact]
    public void A_list_of_addresses_over_rows_is_a_list_of_literals()
    {
        var query = RowFactory().Create(HostsDefinition()).WhereIn("ip", ["10.0.0.1", IPAddress.Parse("::1"), null]);

        Assert.Equal(
            """SELECT "id", "ip" FROM "hosts" WHERE "ip" IN (IPADDRESS '10.0.0.1', IPADDRESS '::1') LIMIT 100""",
            query.Print());
    }

    [Fact]
    public async Task A_row_without_a_class_has_the_address_of_its_column()
    {
        var runner = new FakeRunner { ResultSet = new AthenaResultSet(["id", "ip"], [["h-1", "10.0.0.1"], ["h-2", null]]) };
        var rows = await RowFactory(runner).Create(HostsDefinition()).ToListAsync();

        Assert.Equal(IPAddress.Parse("10.0.0.1"), rows[0]["ip"]);
        Assert.Null(rows[1]["ip"]);
    }

    [Fact]
    public void A_class_made_from_a_catalog_names_the_address_and_compiles()
    {
        var definition = new AthenaTableDefinition(
            new AthenaTable("hosts", "net"),
            [
                new AthenaColumnDefinition("id", AthenaDataType.Parse("string")),
                new AthenaColumnDefinition("ip", AthenaDataType.Parse("ipaddress")),
                new AthenaColumnDefinition("hops", AthenaDataType.Parse("array<ipaddress>")),
                new AthenaColumnDefinition("route", AthenaDataType.Parse("row(next ipaddress)"))
            ]);

        var source = AthenaEntityGenerator.Generate(definition).Source;

        Assert.Contains("using System.Net;", source);
        Assert.Contains("public IPAddress? Ip { get; set; }", source);
        Assert.Contains("public List<IPAddress?>? Hops { get; set; }", source);
        Assert.Contains("public IPAddress? Next { get; set; }", source);

        var generated = Compile(source).GetType("Hosts")!;
        var emitted = AthenaRowTypes.For(definition);

        Assert.Equal(typeof(IPAddress), generated.GetProperty("Ip")!.PropertyType);
        Assert.Equal(typeof(IPAddress), emitted.GetProperty("Ip")!.PropertyType);
        Assert.Equal(typeof(List<IPAddress>), generated.GetProperty("Hops")!.PropertyType);
        Assert.Equal(AthenaColumnKind.Scalar, AthenaEntityMap.For(generated).FindByColumn("ip")!.Kind);
    }

    [Fact]
    public void A_class_made_from_a_catalog_without_addresses_needs_no_using_for_them()
    {
        var source = AthenaEntityGenerator.Generate(
            new AthenaTableDefinition(new AthenaTable("plain", "net"), [new AthenaColumnDefinition("id", AthenaDataType.Parse("string"))])).Source;

        Assert.DoesNotContain("System.Net", source);
    }

    // ---- the schema without what cannot be translated

    [Fact]
    public async Task An_address_stays_in_where_and_order_when_the_schema_leaves_out_what_the_library_cannot_translate()
    {
        var executor = await BuildAsync(removeUntranslatable: true);
        var sdl = executor.Schema.ToString();

        var filter = Cut(sdl, "input PeerFilterInput");
        var sort = Cut(sdl, "input PeerSortInput");

        Assert.Contains("ip: IpAddressOperationFilterInput", filter);
        Assert.Contains("gateway: IpAddressOperationFilterInput", filter);
        Assert.Contains("ip: SortEnumType", sort);
        Assert.Contains("gateway: SortEnumType", sort);

        // what an address would be to a library that did not know it: a class with properties of its own
        Assert.DoesNotContain("addressFamily", sdl);
        Assert.DoesNotContain("scopeId", sdl);
        Assert.DoesNotContain("isIPv6", sdl);
    }

    private static string Cut(string sdl, string start)
    {
        var from = sdl.IndexOf(start, StringComparison.Ordinal);

        Assert.True(from >= 0, $"The schema has no `{start}`:\n{sdl}");

        return sdl[from..sdl.IndexOf('}', from)];
    }

    // ---- support

    private async Task<IRequestExecutor> BuildAsync(Action<AthenaOptions>? configure = null, FakeRunner? runner = null, bool removeUntranslatable = true)
        => await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(runner ?? _runner)
            .AddAthenaGateway(o =>
            {
                o.RequirePartitionFilter = false;
                configure?.Invoke(o);
            })
            .AddGraphQLServer()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddQueryType<Query>()
            .AddAthenaFiltering(removeUntranslatable: removeUntranslatable)
            .AddAthenaSorting(removeUntranslatable: removeUntranslatable));

    private async Task<string> ExecuteAsync(string query, Action<AthenaOptions>? configure = null, FakeRunner? runner = null)
        => (await (await BuildAsync(configure, runner)).ExecuteAsync(query)).ToJson();

    private static IAthenaRowQueryFactory RowFactory(FakeRunner? runner = null)
        => new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(runner ?? new FakeRunner())
            .AddSingleton(Substitute.For<IAmazonAthena>())
            .AddAthenaGateway(o => o.RequirePartitionFilter = false)
            .BuildServiceProvider()
            .CreateScope()
            .ServiceProvider
            .GetRequiredService<IAthenaRowQueryFactory>();

    private static AthenaTableDefinition HostsDefinition()
        => new(
            new AthenaTable("hosts"),
            [new AthenaColumnDefinition("id", AthenaDataType.Of(AthenaTypeKind.Varchar)), new AthenaColumnDefinition("ip", AthenaDataType.Of(AthenaTypeKind.IpAddress))]);

    private static async Task<IReadOnlyList<string>> CheckAsync(Type entity, string type, string column = "ip")
    {
        var athena = Substitute.For<IAmazonAthena>();
        athena.GetTableMetadataAsync(Arg.Any<GetTableMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetTableMetadataResponse
            {
                TableMetadata = new TableMetadata
                {
                    Name = "hosts",
                    Columns = [new Column { Name = "id", Type = "string" }, new Column { Name = column, Type = type }]
                }
            });

        return await new AthenaTableChecker(
            athena,
            Options.Create(new AthenaOptions { Database = "zoo" }),
            [new AthenaTableRegistration(entity, new AthenaTable("hosts"), false)]).CheckAsync();
    }

    private static Assembly Compile(string source)
    {
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(a => (MetadataReference)MetadataReference.CreateFromFile(a.Location))
            .ToArray();

        var compilation = CSharpCompilation.Create(
            "Generated" + Guid.NewGuid().ToString("N"),
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest))],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        var problems = result.Diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning).Select(d => d.ToString()).ToArray();

        Assert.True(result.Success && problems.Length == 0, string.Join("\n", problems) + "\n" + source);

        return Assembly.Load(stream.ToArray());
    }

    private static readonly IPAddress s_known = IPAddress.Parse("10.0.0.1");

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Peer> GetPeers(IResolverContext context) => context.AthenaQuery<Peer>("peers");

        [UsePaging]
        [UseSorting]
        public Task<Connection<Peer>> GetPeerPages(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Peer>("peers").ToConnectionAsync(context, cancellationToken);

        public IExecutable<Peer> GetKnown(IResolverContext context)
            => context.AthenaQuery<Peer>("peers")
                .Where(p => p.Ip == s_known)
                .WhereIn(p => p.Ip, new IPAddress?[] { IPAddress.Parse("10.0.0.2"), IPAddress.Parse("2001:db8::1") })
                .Where(p => p.Gateway != IPAddress.IPv6Any);

        public IPAddress GetLocal() => IPAddress.Parse("fe80::1%7");

        public IExecutable<Peer> GetScoped(IResolverContext context)
            => context.AthenaQuery<Peer>("peers").Where(p => p.Ip == IPAddress.Parse("fe80::1%7"));

        [UseAthenaAggregation<Peer>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetPeersAggregate(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaAggregation<Peer>("peers").ExecuteAsync(cancellationToken);

        [UseFiltering]
        [UseSorting]
        public IExecutable<Visit> GetVisits(IResolverContext context) => context.AthenaQuery<Visit>("visits");

        [UseFiltering]
        public IExecutable<Mark> GetMarked(IResolverContext context) => context.AthenaQuery<Mark>("marks");
    }

    public class Peer
    {
        public string Id { get; set; } = string.Empty;

        public IPAddress? Ip { get; set; }

        public IPAddress Gateway { get; set; } = IPAddress.None;

        public int Attempts { get; set; }

        public List<IPAddress?>? Hops { get; set; }

        public Dictionary<string, IPAddress?>? Names { get; set; }

        public Route? Route { get; set; }
    }

    public class Route
    {
        public IPAddress? Next { get; set; }
    }

    // A column of text that the engine casts, and one that is compared as the text it is.
    public class Visit
    {
        public string Id { get; set; } = string.Empty;

        [AthenaColumn("client_ip", TryCast = true)]
        public IPAddress? Client { get; set; }
    }

    public class Mark
    {
        public string Id { get; set; } = string.Empty;

        [AthenaConverter(typeof(AthenaIpAddressTextConverter))]
        public IPAddress? Label { get; set; }
    }

    public class Hosted
    {
        public string Id { get; set; } = string.Empty;

        public IPAddress? Ip { get; set; }
    }

    public class Counted
    {
        public string Id { get; set; } = string.Empty;

        public long Ip { get; set; }
    }

    public class Texted
    {
        public string Id { get; set; } = string.Empty;

        public string? Ip { get; set; }
    }
}
