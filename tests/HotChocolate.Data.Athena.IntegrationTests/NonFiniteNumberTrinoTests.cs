using System.Text.Json;

namespace HotChocolate.Data.Athena.IntegrationTests;

// BUG-07
[Collection(TrinoCollection.Name)]
public class NonFiniteNumberTrinoTests(TrinoFixture trino)
{
    [Theory]
    [InlineData("score: { isNan: true }", "m-2")]
    [InlineData("score: { isNan: false }", "m-1,m-3")]
    [InlineData("score: { isFinite: true }", "m-1")]
    [InlineData("score: { isFinite: false }", "m-2,m-3")]
    [InlineData("ratio: { isFinite: false }", "m-2")]
    [InlineData("history: { some: { isNan: true } }", "m-2")]
    [InlineData("history: { all: { isFinite: true } }", "m-1")]
    public async Task Operators_select_the_rows(string where, string expected)
    {
        var data = await trino.ExecuteAsync($"{{ metrics(where: {{ {where} }}, order: [{{ id: ASC }}]) {{ id }} }}");

        Assert.Equal(expected, Ids(data.GetProperty("metrics")));
    }

    [Fact]
    public async Task Server_predicates_find_nan_and_infinity()
    {
        var data = await trino.ExecuteAsync("{ nanMetrics { id } }");

        Assert.Equal("m-2,m-3", string.Join(",", Ids(data.GetProperty("nanMetrics")).Split(',').Order(StringComparer.Ordinal)));
    }

    [Fact]
    public async Task Values_are_read_as_null_when_the_settings_allow_it()
    {
        var data = await trino.ExecuteAsync(
            "{ metrics(order: [{ id: ASC }]) { id score ratio history } }",
            o => o.NonFiniteNumberHandling = AthenaNonFiniteHandling.UseNull);

        var metrics = data.GetProperty("metrics");

        Assert.Equal(1.5, metrics[0].GetProperty("score").GetDouble());
        Assert.Equal(JsonValueKind.Null, metrics[1].GetProperty("score").ValueKind);
        Assert.Equal(JsonValueKind.Null, metrics[1].GetProperty("ratio").ValueKind);
        Assert.Equal(JsonValueKind.Null, metrics[1].GetProperty("history")[0].ValueKind);
        Assert.Equal(1, metrics[1].GetProperty("history")[1].GetDouble());
        Assert.Equal(JsonValueKind.Null, metrics[2].GetProperty("score").ValueKind);
    }

    [Fact]
    public async Task Nan_sorts_as_the_largest_value()
    {
        var data = await trino.ExecuteAsync(
            "{ metrics(order: [{ score: DESC }]) { id } }",
            o => o.NonFiniteNumberHandling = AthenaNonFiniteHandling.UseNull);

        Assert.Equal("m-2,m-1,m-3", Ids(data.GetProperty("metrics")));
    }

    private static string Ids(JsonElement items)
        => string.Join(",", items.EnumerateArray().Select(i => i.GetProperty("id").GetString()));
}
