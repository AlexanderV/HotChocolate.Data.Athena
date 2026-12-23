using System.Net;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Testing;

namespace HotChocolate.Data.Athena.Testing.Tests;

// TYPE-13: an IPAddress in a canned result is written the way the engine prints an ipaddress.
public class IpAddressResultsTests
{
    [Theory]
    [InlineData("10.0.0.1", "10.0.0.1")]
    [InlineData("2001:db8::1", "2001:db8::1")]
    [InlineData("2001:DB8:0:0:0:0:0:1", "2001:db8::1")]
    [InlineData("::1", "::1")]
    [InlineData("::ffff:1.2.3.4", "1.2.3.4")]
    [InlineData("fe80::1%7", "fe80::1")]
    public void An_address_is_written_the_way_the_engine_prints_it(string address, string expected)
    {
        var result = AthenaResults.Of(["ip"], [IPAddress.Parse(address)]);

        Assert.Equal(expected, result.Rows.Single()[0]);
    }

    [Fact]
    public void A_missing_address_is_null()
    {
        var result = AthenaResults.Of(["ip"], new object?[] { null });

        Assert.Null(result.Rows.Single()[0]);
    }

    [Fact]
    public void Typed_rows_with_addresses_are_read_back_by_the_mapper_of_the_library()
    {
        var read = AthenaRowMapper.Map<Lease>(AthenaResults.From(
            [new Lease { Id = "a", Ip = IPAddress.Parse("10.0.0.1") }, new Lease { Id = "b", Ip = IPAddress.Parse("2001:db8::1") }, new Lease { Id = "c" }]));

        Assert.Equal([IPAddress.Parse("10.0.0.1"), IPAddress.Parse("2001:db8::1"), null], read.Select(l => l.Ip));
    }

    public class Lease
    {
        public string Id { get; set; } = string.Empty;

        public IPAddress? Ip { get; set; }
    }
}
