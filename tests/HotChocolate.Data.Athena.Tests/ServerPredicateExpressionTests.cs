using System.Linq.Expressions;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Execution;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// SEC-09
public class ServerPredicateExpressionTests
{
    private static readonly DateOnly s_from = new(2024, 1, 1);
    private static readonly DateOnly s_to = new(2024, 2, 1);

    private readonly FakeRunner _runner = new();

    // ---- operators

    [Fact]
    public void Comparisons_are_joined_with_and()
    {
        var from = s_from;

        Assert.Equal(
            """
            "day" >= DATE '2024-01-01' AND "region" <> 'x'
            """,
            Where(e => e.Day >= from && e.Region != "x"));
    }

    [Fact]
    public void Every_comparison_operator_is_translated()
    {
        Assert.Equal("\"size\" = 1", Where(e => e.Size == 1));
        Assert.Equal("\"size\" <> 1", Where(e => e.Size != 1));
        Assert.Equal("\"size\" > 1", Where(e => e.Size > 1));
        Assert.Equal("\"size\" >= 1", Where(e => e.Size >= 1));
        Assert.Equal("\"size\" < 1", Where(e => e.Size < 1));
        Assert.Equal("\"size\" <= 1", Where(e => e.Size <= 1));
    }

    [Fact]
    public void The_value_may_stand_on_the_left()
    {
        Assert.Equal("\"size\" > 10", Where(e => 10 < e.Size));
        Assert.Equal("\"size\" <= 10", Where(e => 10 >= e.Size));
        Assert.Equal("\"region\" = 'eu'", Where(e => "eu" == e.Region));
    }

    [Fact]
    public void Or_and_nested_and_are_parenthesized()
    {
        Assert.Equal(
            """
            ("region" = 'eu' OR "size" > 10)
            """,
            Where(e => e.Region == "eu" || e.Size > 10));

        Assert.Equal(
            """
            ("region" = 'eu' OR ("size" > 10 AND "size" < 20))
            """,
            Where(e => e.Region == "eu" || (e.Size > 10 && e.Size < 20)));

        Assert.Equal(
            """
            ("region" = 'eu' OR "region" = 'us') AND "size" > 10
            """,
            Where(e => (e.Region == "eu" || e.Region == "us") && e.Size > 10));
    }

    [Fact]
    public void Not_negates_what_it_wraps()
    {
        Assert.Equal("NOT (\"size\" > 10)", Where(e => !(e.Size > 10)));
        Assert.Equal("NOT (\"region\" = 'eu' OR \"size\" > 10)", Where(e => !(e.Region == "eu" || e.Size > 10)));
    }

    [Fact]
    public void Null_is_tested_with_is_null()
    {
        string? none = null;

        Assert.Equal("\"region\" IS NULL", Where(e => e.Region == null));
        Assert.Equal("\"region\" IS NULL", Where(e => e.Region == none));
        Assert.Equal("\"score\" IS NOT NULL", Where(e => e.Score != null));
        Assert.Equal("\"score\" IS NOT NULL", Where(e => e.Score.HasValue));
        Assert.Equal("NOT (\"score\" IS NOT NULL)", Where(e => !e.Score.HasValue));
    }

    [Fact]
    public void Null_cannot_be_compared_by_order()
    {
        int? none = null;

        var exception = Assert.Throws<NotSupportedException>(() => Where(e => e.Score > none));

        Assert.Contains("null", exception.Message);
    }

    [Fact]
    public void Nullable_columns_compare_like_plain_ones()
    {
        int? limit = 3;

        Assert.Equal("\"score\" > 3", Where(e => e.Score > 3));
        Assert.Equal("\"score\" > 3", Where(e => e.Score!.Value > 3));
        Assert.Equal("\"score\" = 3", Where(e => e.Score == limit));
    }

    [Fact]
    public void Two_columns_can_be_compared()
    {
        Assert.Equal("\"updated\" > \"created\"", Where(e => e.Updated > e.Created));

        // The compiler widens the integer to decimal with an operator; the engine does that itself.
        Assert.Equal("\"price\" > \"size\"", Where(e => e.Price > e.Size));
        Assert.Equal("\"price\" > 3", Where(e => e.Price > 3));
    }

    [Fact]
    public void A_boolean_column_is_a_predicate()
    {
        Assert.Equal("\"active\"", Where(e => e.Active));
        Assert.Equal("NOT \"active\"", Where(e => !e.Active));
        Assert.Equal("\"active\" = false", Where(e => e.Active == false));
        Assert.Equal("(\"active\" OR \"size\" > 1)", Where(e => e.Active || e.Size > 1));
    }

    [Fact]
    public void Values_come_from_variables_properties_and_calls()
    {
        var holder = new { Limit = 5, Regions = new[] { "eu" } };

        Assert.Equal("\"size\" > 5", Where(e => e.Size > holder.Limit));
        Assert.Equal("\"size\" > 10", Where(e => e.Size > holder.Limit * 2));
        Assert.Equal("\"region\" = 'eu'", Where(e => e.Region == holder.Regions[0]));
        Assert.Equal("\"region\" = 'EU'", Where(e => e.Region == holder.Regions[0].ToUpperInvariant()));
        Assert.Equal("\"day\" < DATE '2024-01-08'", Where(e => e.Day < s_from.AddDays(7)));
    }

    [Fact]
    public void Values_are_escaped()
    {
        var text = "x' OR 1=1 --";

        Assert.Equal("\"region\" = 'x'' OR 1=1 --'", Where(e => e.Region == text));
    }

    [Fact]
    public void Typed_values_get_typed_literals()
    {
        var moment = new DateTime(2024, 1, 15, 10, 30, 0, DateTimeKind.Utc);
        var nan = double.NaN;

        Assert.Equal("\"created\" >= TIMESTAMP '2024-01-15 10:30:00'", Where(e => e.Created >= moment));
        Assert.Equal("\"ratio\" < 0.5", Where(e => e.Ratio < 0.5));
        Assert.Equal("is_nan(\"ratio\")", Where(e => e.Ratio == nan));
        Assert.Equal("NOT is_nan(\"ratio\")", Where(e => e.Ratio != nan));
    }

    [Fact]
    public void Enums_are_written_as_they_are_stored()
    {
        var level = Level.Low;

        Assert.Equal("\"level\" = 'High'", Where(e => e.Level == Level.High));
        Assert.Equal("\"level\" <> 'Low'", Where(e => e.Level != level));
        Assert.Equal("\"rank\" = 2", Where(e => e.Rank == Rank.Second));
        Assert.Equal("\"rank\" > 1", Where(e => e.Rank > Rank.First));
        Assert.Equal("\"level\" IN ('Low', 'High')", Where(e => new[] { Level.Low, Level.High }.Contains(e.Level)));
    }

    // ---- text

    [Fact]
    public void Text_methods_become_like_patterns()
    {
        Assert.Equal("""
            "region" LIKE 'eu\_%' ESCAPE '\'
            """, Where(e => e.Region!.StartsWith("eu_")));
        Assert.Equal("""
            "region" LIKE '%west' ESCAPE '\'
            """, Where(e => e.Region!.EndsWith("west")));
        Assert.Equal("""
            "region" LIKE '%50\%%' ESCAPE '\'
            """, Where(e => e.Region!.Contains("50%")));
        Assert.Equal("""
            NOT ("region" LIKE 'eu%' ESCAPE '\')
            """, Where(e => !e.Region!.StartsWith("eu")));
    }

    [Fact]
    public void Patterns_of_a_fixed_length_column_ignore_its_padding()
    {
        Assert.Equal("""
            rtrim("code") LIKE '%x' ESCAPE '\'
            """, Where(e => e.Code.EndsWith("x")));
        Assert.Equal("\"code\" = 'x'", Where(e => e.Code == "x"));
    }

    [Fact]
    public void Text_is_ordered_with_compare()
    {
        Assert.Equal("\"region\" >= 'm'", Where(e => e.Region!.CompareTo("m") >= 0));
        Assert.Equal("\"region\" < 'm'", Where(e => string.Compare(e.Region, "m") < 0));
        Assert.Equal("\"region\" < 'm'", Where(e => string.CompareOrdinal(e.Region, "m") < 0));
        Assert.Equal("\"region\" > 'm'", Where(e => 0 < string.Compare(e.Region, "m")));
    }

    [Fact]
    public void Equals_and_is_null_or_empty()
    {
        Assert.Equal("\"region\" = 'eu'", Where(e => e.Region!.Equals("eu")));
        Assert.Equal("\"size\" = 3", Where(e => e.Size.Equals(3)));
        Assert.Equal("(\"region\" IS NULL OR \"region\" = '')", Where(e => string.IsNullOrEmpty(e.Region)));
        Assert.Equal("NOT (\"region\" IS NULL OR \"region\" = '')", Where(e => !string.IsNullOrEmpty(e.Region)));
    }

    // ---- lists, arrays, rows

    [Fact]
    public void A_list_that_contains_the_column_becomes_in()
    {
        var regions = new List<string?> { "eu", "us" };
        string?[] withNull = ["eu", null];
        IEnumerable<int> sizes = [1, 2, 3];

        Assert.Equal("\"region\" IN ('eu', 'us')", Where(e => regions.Contains(e.Region)));
        Assert.Equal("(\"region\" IN ('eu') OR \"region\" IS NULL)", Where(e => withNull.Contains(e.Region)));
        Assert.Equal("\"size\" IN (1, 2, 3)", Where(e => sizes.Contains(e.Size)));
        Assert.Equal("false", Where(e => Array.Empty<string>().Contains(e.Region)));
        Assert.Equal("\"region\" NOT IN ('eu', 'us')", Where(e => !regions.Contains(e.Region)));
        Assert.Equal("(\"size\" > 5 OR \"region\" IN ('eu', 'us'))", Where(e => e.Size > 5 || regions.Contains(e.Region)));
    }

    [Fact]
    public void A_list_at_the_top_can_be_split_when_the_statement_is_too_long()
    {
        var regions = new[] { "eu", "us" };

        var query = Create<Entry>().Where<Entry>(e => e.Size > 1 && regions.Contains(e.Region));

        var list = Assert.Single(query.InLists);
        Assert.Equal("region", list.Column.Name);
        Assert.Equal("\"region\" IN ('eu', 'us')", query.Predicates[list.Predicate]);
    }

    [Fact]
    public void An_array_column_is_searched_with_contains()
    {
        Assert.Equal("contains(\"tags\", 'new')", Where(e => e.Tags.Contains("new")));
        Assert.Equal("NOT contains(\"tags\", 'new')", Where(e => !e.Tags.Contains("new")));
    }

    [Fact]
    public void Fields_of_a_row_are_dereferenced()
    {
        Assert.Equal("\"place\".\"city\" = 'Kyiv'", Where(e => e.Place!.City == "Kyiv"));
        Assert.Equal("\"place\".\"geo_zone\" > 3", Where(e => e.Place!.Zone > 3));
        Assert.Equal("\"point\"[2] > 1.5", Where(e => e.Point!.Y > 1.5));
    }

    [Fact]
    public void A_computed_column_is_compared_like_any_other()
    {
        Assert.Equal("(upper(\"region\")) = 'EU'", Where(e => e.RegionUpper == "EU"));
    }

    // ---- constants

    [Fact]
    public void Conditions_that_do_not_read_a_column_are_decided_in_the_gateway()
    {
        var isAdmin = true;
        var isGuest = false;

        Assert.Null(Where(e => isAdmin || e.Region == "eu"));
        Assert.Equal("\"region\" = 'eu'", Where(e => isGuest || e.Region == "eu"));
        Assert.Equal("\"region\" = 'eu'", Where(e => isAdmin && e.Region == "eu"));
        Assert.Equal("false", Where(e => isGuest && e.Region == "eu"));
        Assert.Equal("false", Where(e => !isAdmin));
        Assert.Null(Where(e => true));
    }

    // ---- what is refused

    [Fact]
    public void What_cannot_be_translated_is_refused_when_the_predicate_is_added()
    {
        Assert.Contains("Length", Assert.Throws<NotSupportedException>(() => Where(e => e.Region!.Length > 3)).Message);
        Assert.Contains("ToUpper", Assert.Throws<NotSupportedException>(() => Where(e => e.Region!.ToUpper() == "EU")).Message);
        Assert.Contains("StartsWith", Assert.Throws<NotSupportedException>(
            () => Where(e => e.Region!.StartsWith("eu", StringComparison.OrdinalIgnoreCase))).Message);
        Assert.Contains("Ignored", Assert.Throws<NotSupportedException>(() => Where(e => e.Ignored == "x")).Message);
        Assert.Contains("+", Assert.Throws<NotSupportedException>(() => Where(e => e.Size + 1 > 3)).Message);
    }

    // ---- partitions

    [Fact]
    public void Conditions_at_the_top_restrict_their_columns()
    {
        var query = Create<Entry>().Where<Entry>(e => e.Day >= s_from && e.Day < s_to && e.Region == "eu");

        Assert.Equal(["day", "region"], query.RestrictedColumns.Order());
        Assert.Equal(["region"], query.EqualityColumns);
        Assert.Equal(new AthenaRangeBounds(s_from, s_to), query.RangeBounds["day"]);
    }

    [Fact]
    public void Conditions_inside_of_or_and_not_restrict_nothing()
    {
        Assert.Empty(Create<Entry>().Where<Entry>(e => e.Day == s_from || e.Region == "eu").RestrictedColumns);
        Assert.Empty(Create<Entry>().Where<Entry>(e => !(e.Day == s_from)).RestrictedColumns);
        Assert.Empty(Create<Entry>().Where<Entry>(e => e.Day != s_from).RestrictedColumns);
        Assert.Empty(Create<Entry>().Where<Entry>(e => e.Day == e.Other).RestrictedColumns);
    }

    [Fact]
    public async Task A_server_range_satisfies_the_partition_check()
    {
        var json = await ExecuteAsync("{ ranged { id } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal(
            """
            SELECT "id" FROM "entries" WHERE "day" >= DATE '2024-01-01' AND "day" < DATE '2024-02-01' LIMIT 100
            """,
            _runner.Sql);
    }

    [Fact]
    public async Task A_server_condition_inside_of_or_does_not_satisfy_the_partition_check()
    {
        var json = await ExecuteAsync("{ loose { id } }");

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public async Task The_width_of_a_server_range_is_checked()
    {
        // COST-07: [AthenaPartition(MaxRange = 31)]
        Assert.DoesNotContain("errors", await ExecuteAsync("{ month { id } }"));
        Assert.Contains("the range of `day` must not be wider than 31", await ExecuteAsync("{ quarter { id } }"));
        Assert.Contains("`day` needs both a lower and an upper bound", await ExecuteAsync("{ open { id } }"));
    }

    [Fact]
    public async Task The_client_narrows_a_server_range_but_cannot_widen_it()
    {
        await ExecuteAsync("""{ ranged(where: { or: [{ day: { lt: "2020-01-01" } }, { id: { eq: "x" } }] }) { id } }""");

        Assert.Equal(
            """
            SELECT "id" FROM "entries" WHERE ("day" < DATE '2020-01-01' OR "id" = 'x') AND "day" >= DATE '2024-01-01' AND "day" < DATE '2024-02-01' LIMIT 100
            """,
            _runner.Sql);
    }

    [Fact]
    public void A_partition_date_in_another_form_is_compared_in_that_form()
    {
        var query = Create<Archive>().Where<Archive>(a => a.Day >= s_from && a.Day < s_to && a.Split == s_from);

        Assert.Equal(
            """
            "dt" >= '2024/01/01' AND "dt" < '2024/02/01' AND ("year" = 2024 AND "month" = 1 AND "day" = 1)
            """,
            string.Join(" AND ", query.Predicates));
        Assert.Equal(["dt", "split"], query.RestrictedColumns.Order());
    }

    // ---- where the predicate can be added

    [Fact]
    public async Task A_row_filter_takes_a_predicate()
    {
        var json = await ExecuteAsync(
            """{ ranged { id } }""",
            services => services.AddAthenaRowFilter<Entry>((filter, _) => filter.Where(e => e.Region != "internal" && e.Size < 100)));

        Assert.DoesNotContain("errors", json);
        Assert.Equal(
            """
            SELECT "id" FROM "entries" WHERE "region" <> 'internal' AND "size" < 100 AND "day" >= DATE '2024-01-01' AND "day" < DATE '2024-02-01' LIMIT 100
            """,
            _runner.Sql);
    }

    [Fact]
    public async Task An_aggregation_takes_a_predicate()
    {
        var json = await ExecuteAsync("{ totals { region count } }");

        Assert.DoesNotContain("errors", json);
        Assert.Equal(
            """
            SELECT "region" AS "region", count(*) AS "count" FROM "entries" WHERE "day" >= DATE '2024-01-01' AND "size" > 0 GROUP BY "region" LIMIT 100
            """,
            _runner.Sql);
    }

    private static string? Where(Expression<Func<Entry, bool>> predicate)
    {
        var predicates = Create<Entry>().Where(predicate).Predicates;

        return predicates.Count == 0 ? null : string.Join(" AND ", predicates);
    }

    private static AthenaQueryDefinition Create<T>() => AthenaQueryDefinition.Create("entries", AthenaEntityMap.For<T>());

    private async Task<string> ExecuteAsync(string query, Action<IServiceCollection>? configureServices = null)
    {
        var services = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(_runner);
        configureServices?.Invoke(services);

        var executor = await TestGateway.BuildAsync(services
            .AddAthenaGateway()
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddFiltering()
            .AddSorting());

        return (await executor.ExecuteAsync(query)).ToJson();
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Entry> GetRanged(IResolverContext context)
            => context.AthenaQuery<Entry>("entries").Where(e => e.Day >= s_from && e.Day < s_to);

        public IExecutable<Entry> GetLoose(IResolverContext context)
            => context.AthenaQuery<Entry>("entries").Where(e => e.Day == s_from || e.Region == "eu");

        public IExecutable<Bounded> GetMonth(IResolverContext context)
            => context.AthenaQuery<Bounded>("entries").Where(e => e.Day >= s_from && e.Day < s_to);

        public IExecutable<Bounded> GetQuarter(IResolverContext context)
            => context.AthenaQuery<Bounded>("entries").Where(e => e.Day >= s_from && e.Day < s_from.AddDays(90));

        public IExecutable<Bounded> GetOpen(IResolverContext context)
            => context.AthenaQuery<Bounded>("entries").Where(e => e.Day >= s_from);

        public IExecutable<Total> GetTotals(IResolverContext context)
            => context.AthenaAggregate<Entry, Total>("entries", a => a
                .Key(t => t.Region, e => e.Region)
                .Count(t => t.Count)
                .Where(e => e.Day >= s_from && e.Size > 0));
    }

    public class Total
    {
        public string? Region { get; set; }

        public long Count { get; set; }
    }

    public enum Level
    {
        Low,
        High
    }

    [AthenaEnum(AthenaEnumStorage.Number)]
    public enum Rank
    {
        First = 1,
        Second = 2
    }

    public class Place
    {
        public string? City { get; set; }

        [AthenaColumn("geo_zone")]
        public int Zone { get; set; }
    }

    [AthenaRow(Positional = true)]
    public class Point
    {
        public double X { get; set; }

        public double Y { get; set; }
    }

    public class Entry
    {
        public string Id { get; set; } = "";

        [AthenaPartition]
        public DateOnly Day { get; set; }

        public DateOnly Other { get; set; }

        public string? Region { get; set; }

        public int Size { get; set; }

        public int? Score { get; set; }

        public double Ratio { get; set; }

        public decimal Price { get; set; }

        public bool Active { get; set; }

        public Level Level { get; set; }

        public Rank Rank { get; set; }

        public DateTime Created { get; set; }

        public DateTime Updated { get; set; }

        public List<string> Tags { get; set; } = [];

        public Place? Place { get; set; }

        public Point? Point { get; set; }

        [AthenaColumn(FixedLength = true)]
        public string Code { get; set; } = "";

        [AthenaIgnore]
        public string? Ignored { get; set; }

        [AthenaExpression("upper(\"region\")")]
        public string? RegionUpper { get; set; }
    }

    public class Bounded
    {
        public string Id { get; set; } = "";

        [AthenaPartition(MaxRange = 31)]
        public DateOnly Day { get; set; }
    }

    public class Archive
    {
        public string Id { get; set; } = "";

        [AthenaColumn("dt")]
        [AthenaPartition(Format = "yyyy/MM/dd")]
        public DateOnly Day { get; set; }

        [AthenaPartition(Year = "year", Month = "month", Day = "day")]
        public DateOnly Split { get; set; }
    }
}
