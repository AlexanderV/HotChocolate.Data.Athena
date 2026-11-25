using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// TYPE-06
public class UuidColumnTests
{
    private const string Id1 = "3f2504e0-4f89-11d3-9a0c-0305e82c3301";
    private const string Id2 = "6ba7b810-9dad-11d1-80b4-00c04fd430c8";

    private readonly FakeRunner _runner = new()
    {
        ResultSet = new AthenaResultSet(["id", "uid", "text"], [["t-1", Id1, Id2]])
    };

    [Theory]
    [InlineData($"uid: {{ eq: \"{Id1}\" }}", $"\"uid\" = UUID '{Id1}'")]
    [InlineData($"uid: {{ neq: \"{Id1}\" }}", $"\"uid\" <> UUID '{Id1}'")]
    [InlineData($"uid: {{ in: [\"{Id1}\", \"{Id2}\"] }}", $"\"uid\" IN (UUID '{Id1}', UUID '{Id2}')")]
    [InlineData($"uid: {{ nin: [\"{Id1}\"] }}", $"\"uid\" NOT IN (UUID '{Id1}')")]
    [InlineData($"uid: {{ ngt: \"{Id1}\" }}", $"NOT (\"uid\" > UUID '{Id1}')")]
    [InlineData("uid: { eq: null }", "\"uid\" IS NULL")]
    // A column of text holds the guid as text: nothing changes for it.
    [InlineData($"text: {{ eq: \"{Id1}\" }}", $"\"text\" = '{Id1}'")]
    public async Task A_uuid_is_compared_with_a_uuid_literal(string where, string expected)
    {
        var json = await ExecuteAsync($"{{ tokens(where: {{ {where} }}) {{ id }} }}");

        Assert.DoesNotContain("errors", json);
        Assert.Equal($"""SELECT "id" FROM "tokens" WHERE {expected} LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public async Task A_uuid_is_read_as_a_guid()
    {
        var json = await ExecuteAsync("{ tokens { id uid text } }");

        Assert.Contains($"\"uid\": \"{Id1}\"", json);
        Assert.Contains($"\"text\": \"{Id2}\"", json);
    }

    [Fact]
    public async Task A_condition_written_in_code_uses_the_literal_too()
    {
        await ExecuteAsync("{ known { id } }");

        Assert.Equal(
            $"""SELECT "id" FROM "tokens" WHERE "uid" = UUID '{Id1}' AND "uid" IN (UUID '{Id1}', UUID '{Id2}') AND "text" = '{Id2}' LIMIT 100""",
            _runner.Sql);
    }

    [Fact]
    public void A_cursor_over_a_uuid_compares_it_with_the_literal()
    {
        var item = new AthenaSortItem(AthenaEntityMap.For<Token>().FindByColumn("uid")!, Descending: false);

        Assert.Contains($"\"uid\" > UUID '{Id1}'", AthenaCursor.CreatePredicate([item], [Guid.Parse(Id1)]));
    }

    [Fact]
    public void A_uuid_column_may_be_grouped_and_aggregated()
    {
        Assert.Contains(AthenaAggregateSchema.Columns(typeof(Token)), c => c.Property.Name == nameof(Token.Uid));
    }

    [Fact]
    public void A_uuid_has_to_be_a_guid()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => AthenaEntityMap.For<NotGuid>());

        Assert.Contains("it has to be a Guid", ex.Message);
    }

    [Fact]
    public void A_uuid_cannot_be_a_partition_a_converter_or_a_key_of_a_relation()
    {
        Assert.Contains("partition column", Assert.Throws<InvalidOperationException>(() => AthenaEntityMap.For<Partitioned>()).Message);
        Assert.Contains("one or the other", Assert.Throws<InvalidOperationException>(() => AthenaEntityMap.For<Both>()).Message);
        Assert.Contains(
            "is a key of a relation",
            Assert.Throws<InvalidOperationException>(
                () => new AthenaRelationAttribute("tokens", nameof(Token.Uid), nameof(Token.Id)).RequirePlainKeys(typeof(Token), typeof(Token))).Message);
    }

    // ---- support

    private async Task<string> ExecuteAsync(string query)
    {
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(_runner)
            .AddAthenaGateway(o => o.RequirePartitionFilter = false)
            .AddGraphQLServer()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddSorting());

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Token> GetTokens(IResolverContext context) => context.AthenaQuery<Token>("tokens");

        public IExecutable<Token> GetKnown(IResolverContext context)
            => context.AthenaQuery<Token>("tokens")
                .Where(t => t.Uid == Guid.Parse(Id1))
                .WhereIn(t => t.Uid, new Guid?[] { Guid.Parse(Id1), Guid.Parse(Id2) })
                .Where(t => t.Text == Guid.Parse(Id2));
    }

    public class Token
    {
        public string Id { get; set; } = string.Empty;

        [AthenaColumn(Uuid = true)]
        public Guid? Uid { get; set; }

        public Guid? Text { get; set; }
    }

    public sealed class NotGuid
    {
        [AthenaColumn(Uuid = true)]
        public string? Uid { get; set; }
    }

    public sealed class Partitioned
    {
        [AthenaPartition]
        [AthenaColumn(Uuid = true)]
        public Guid Uid { get; set; }
    }

    public sealed class Both
    {
        [AthenaColumn(Uuid = true)]
        [AthenaConverter(typeof(AthenaYesNoConverter))]
        public Guid Uid { get; set; }
    }
}
