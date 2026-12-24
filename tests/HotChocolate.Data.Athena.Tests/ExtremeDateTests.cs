using HotChocolate.Data.Athena.Metadata;

namespace HotChocolate.Data.Athena.Tests;

// BUG-15
public class ExtremeDateTests
{
    [Theory]
    [InlineData("born", "+12345-06-07", "DateOnly")]
    [InlineData("born", "-0044-03-15", "DateOnly")]
    [InlineData("seen", "+12345-06-07 01:02:03.000", "DateTime")]
    [InlineData("seen", "-0044-03-15 00:00:00.000", "DateTime")]
    [InlineData("zoned", "+12345-06-07 01:02:03.000 UTC", "DateTimeOffset")]
    [InlineData("days", """["2024-01-15","+12345-06-07"]""", "List`1")]
    public void Dates_beyond_the_range_of_dotnet_are_reported_with_their_column(string column, string value, string type)
    {
        var result = new AthenaResultSet(["id", column], [["a", null], ["b", value]]);

        var error = Assert.ThrowsAny<GraphQLException>(() => AthenaRowMapper.Map<Fossil>(result)).Errors[0];

        Assert.Equal(AthenaErrorCodes.InvalidValue, error.Code);
        Assert.StartsWith($"The value of `{column}` in row 2", error.Message);
        Assert.EndsWith($"cannot be read as {type}.", error.Message);
    }

    [Fact]
    public void They_become_null_when_the_settings_allow_it()
    {
        var result = new AthenaResultSet(
            ["id", "born", "seen", "zoned"],
            [["a", "-0044-03-15", "+12345-06-07 01:02:03.000", "2024-01-15 10:30:00.000 UTC"]]);

        var fossil = AthenaRowMapper
            .Map<Fossil>(result, new AthenaOptions { InvalidValueHandling = AthenaInvalidValueHandling.UseNull })
            .Single();

        Assert.Null(fossil.Born);
        Assert.Null(fossil.Seen);
        Assert.NotNull(fossil.Zoned);
    }

    [Fact]
    public void The_edges_of_the_range_are_read()
    {
        var result = new AthenaResultSet(
            ["id", "born", "seen"],
            [["a", "0001-01-01", "9999-12-31 23:59:59.999"]]);

        var fossil = AthenaRowMapper.Map<Fossil>(result).Single();

        Assert.Equal(DateOnly.MinValue, fossil.Born);
        Assert.Equal(9999, fossil.Seen!.Value.Year);
    }

    public class Fossil
    {
        public string Id { get; set; } = string.Empty;

        public DateOnly? Born { get; set; }

        public DateTime? Seen { get; set; }

        public DateTimeOffset? Zoned { get; set; }

        public List<DateOnly>? Days { get; set; }
    }
}
