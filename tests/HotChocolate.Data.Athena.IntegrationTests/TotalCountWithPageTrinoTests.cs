namespace HotChocolate.Data.Athena.IntegrationTests;

// COST-15: the page and its totalCount in one statement give the answer of two.
[Collection(TrinoCollection.Name)]
public class TotalCountWithPageTrinoTests(TrinoFixture trino)
{
    [Theory]
    [InlineData("""{ orderPages(where: { qty: { gte: 2 } }, order: [{ id: ASC }], skip: 0, take: 2) { items { id } pageInfo { hasNextPage } totalCount } }""")]
    [InlineData("""{ orderPages(where: { qty: { gte: 2 } }, order: [{ id: ASC }], skip: 1, take: 2) { items { id } pageInfo { hasNextPage } totalCount } }""")]
    [InlineData("""{ orderPages(order: [{ amount: DESC }], skip: 0, take: 10) { items { id } pageInfo { hasNextPage } totalCount } }""")]
    [InlineData("""{ orderPages(where: { customer: { eq: "nobody" } }, skip: 0, take: 5) { items { id } totalCount } }""")]
    [InlineData("""{ orderPages(skip: 500, take: 5) { items { id } totalCount } }""")]
    public async Task One_statement_answers_like_two(string query)
    {
        var two = (await trino.ExecuteAsync(query)).GetRawText();
        var before = trino.Runner.Statements.Count;

        var one = (await trino.ExecuteAsync(query, o => o.TotalCountWithPage = true)).GetRawText();

        Assert.Equal(two, one);
        Assert.Contains(trino.Runner.Statements.Skip(before), s => s.Contains("count(*) OVER () AS \"athena_total\""));
    }

    [Fact]
    public async Task A_first_page_takes_a_single_statement()
    {
        const string query = """{ orderPages(where: { qty: { gte: 2 } }, order: [{ id: ASC }], skip: 0, take: 2) { items { id } totalCount } }""";
        var before = trino.Runner.Statements.Count;

        await trino.ExecuteAsync(query, o => o.TotalCountWithPage = true);

        Assert.Single(trino.Runner.Statements.Skip(before));
    }
}
