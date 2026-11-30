using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// GQL-10: one table, several GraphQL types told apart by a discriminator column.
public class InterfaceTableTests
{
    [InterfaceType("Activity")]
    [AthenaSubtype(typeof(Click), "click")]
    [AthenaSubtype(typeof(Purchase), "purchase", "refund")]
    public abstract class Activity
    {
        public int Id { get; set; }

        [AthenaDiscriminator]
        public string? Kind { get; set; }

        public string? Owner { get; set; }

        [AthenaRelation("accounts", nameof(Owner), nameof(Account.Login))]
        public Account? Account { get; set; }
    }

    public class Click : Activity
    {
        public string? Url { get; set; }

        [UseAthenaArrayArguments]
        public List<string>? Tags { get; set; }

        public int? PageId { get; set; }

        [AthenaRelation("pages", nameof(PageId), nameof(Page.Id), Join = true)]
        public Page? Page { get; set; }
    }

    public class Purchase : Activity
    {
        public decimal Amount { get; set; }

        public string Label([Parent] Purchase purchase) => $"{purchase.Owner}:{purchase.Amount}";
    }

    public class Account
    {
        public string? Login { get; set; }

        public string? Email { get; set; }
    }

    public class Page
    {
        public int Id { get; set; }

        public string? Title { get; set; }
    }

    public enum Level
    {
        Low,
        High
    }

    [InterfaceType("Ticket")]
    [AthenaSubtype(typeof(Minor), Level.Low)]
    [AthenaSubtype(typeof(Major), Level.High)]
    public abstract class Ticket
    {
        public int Id { get; set; }

        [AthenaDiscriminator]
        public Level Level { get; set; }
    }

    public class Minor : Ticket;

    public class Major : Ticket;

    public class Bookmark
    {
        public int ActivityId { get; set; }

        [AthenaRelation("activities", nameof(ActivityId), nameof(Activity.Id), Join = true)]
        public Activity? Activity { get; set; }
    }

    public class Session
    {
        public int Id { get; set; }

        [AthenaRelation("activities", nameof(Id), nameof(Activity.Id))]
        public List<Activity> Activities { get; set; } = [];
    }

    // The rest of the rows, those without a kind too, are of the type that names no value.
    [InterfaceType("Signal")]
    [AthenaSubtype(typeof(Alarm), "alarm")]
    [AthenaSubtype(typeof(Noise))]
    public abstract class Signal
    {
        public int Id { get; set; }

        [AthenaDiscriminator]
        public string? Kind { get; set; }

        public string? Owner { get; set; }

        [AthenaRelation("accounts", nameof(Owner), nameof(Account.Login), Join = true)]
        public Account? Account { get; set; }
    }

    public class Alarm : Signal
    {
        public int? Level { get; set; }
    }

    public class Noise : Signal
    {
        public string? Text { get; set; }
    }

    [UnionType("Media")]
    [AthenaSubtype(typeof(Photo), 1)]
    [AthenaSubtype(typeof(Video), 2)]
    public abstract class Media
    {
        public int Id { get; set; }

        [AthenaDiscriminator]
        public int Format { get; set; }
    }

    public class Photo : Media
    {
        public int? Width { get; set; }

        [AthenaExpression("upper(\"title\")")]
        public string? Loud { get; set; }
    }

    public class Video : Media
    {
        public int? Seconds { get; set; }
    }

    [InterfaceType("Animal")]
    [AthenaSubtype(typeof(Parrot), "parrot")]
    [AthenaSubtype(typeof(Eagle), "eagle")]
    [AthenaSubtype(typeof(Dog), "dog")]
    public abstract class Animal
    {
        public int Id { get; set; }

        [AthenaDiscriminator]
        public string Species { get; set; } = "";
    }

    [InterfaceType("Bird")]
    public abstract class Bird : Animal
    {
        public int? Wingspan { get; set; }
    }

    public class Parrot : Bird
    {
        public string? Word { get; set; }
    }

    public class Eagle : Bird;

    public class Dog : Animal
    {
        public string? Owner { get; set; }
    }

    [InterfaceType("Reading")]
    [AthenaSubtype(typeof(Temperature), "t")]
    public abstract class Reading
    {
        public int Id { get; set; }

        [AthenaDiscriminator]
        [AthenaPartition]
        public string Sensor { get; set; } = "";
    }

    public class Temperature : Reading
    {
        public double? Degrees { get; set; }
    }

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Activity> GetActivities(IResolverContext context) => context.AthenaQuery<Activity>("activities");

        [UsePaging(IncludeTotalCount = true)]
        [UseFiltering]
        public Task<HotChocolate.Types.Pagination.Connection<Activity>> GetActivityPages(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaQuery<Activity>("activities").ToConnectionAsync(context, cancellationToken);

        [UseFiltering]
        [UseSorting]
        public IExecutable<Click> GetClicks(IResolverContext context) => context.AthenaQuery<Click>("activities");

        [UseFiltering]
        public IExecutable<Session> GetSessions(IResolverContext context) => context.AthenaQuery<Session>("sessions");

        [UseAthenaAggregation<Activity>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetActivityStats(IResolverContext context, CancellationToken cancellationToken)
            => context.AthenaAggregation<Activity>("activities").ExecuteAsync(cancellationToken);

        [UseFiltering]
        public IExecutable<Signal> GetSignals(IResolverContext context) => context.AthenaQuery<Signal>("signals");

        public IExecutable<Noise> GetNoise(IResolverContext context) => context.AthenaQuery<Noise>("signals");

        [UseFiltering]
        public IExecutable<Media> GetMedia(IResolverContext context) => context.AthenaQuery<Media>("media");

        public IExecutable<Animal> GetAnimals(IResolverContext context) => context.AthenaQuery<Animal>("animals");

        public IExecutable<Bird> GetBirds(IResolverContext context) => context.AthenaQuery<Bird>("animals");

        public IExecutable<Reading> GetReadings(IResolverContext context) => context.AthenaQuery<Reading>("readings");

        public IExecutable<Temperature> GetTemperatures(IResolverContext context) => context.AthenaQuery<Temperature>("readings");

        public IExecutable<Ticket> GetTickets(IResolverContext context) => context.AthenaQuery<Ticket>("tickets");

        public IExecutable<Bookmark> GetBookmarks(IResolverContext context) => context.AthenaQuery<Bookmark>("bookmarks");

        public async Task<List<string>> FactoryActivities([Service] IAthenaQueryFactory factory, CancellationToken cancellationToken)
            => (await factory.Query<Activity>("activities").ToListAsync(cancellationToken)).Select(a => a.GetType().Name).ToList();
    }

    private static Task<IRequestExecutor> CreateAsync(
        FakeRunner runner,
        Action<IServiceCollection>? services = null,
        Action<AthenaOptions>? configure = null,
        Action<IRequestExecutorBuilder>? schema = null)
    {
        var collection = new ServiceCollection().AddSingleton<IAthenaQueryRunner>(runner).AddAthenaGateway(configure);
        services?.Invoke(collection);

        var builder = collection
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddAthenaFiltering()
            .AddSorting()
            .ModifyCostOptions(o => o.EnforceCostLimits = false)
            .ModifyRequestOptions(o => o.IncludeExceptionDetails = true)
            .AddType<Click>()
            .AddType<Purchase>()
            .AddType<Alarm>()
            .AddType<Noise>()
            .AddType<Photo>()
            .AddType<Video>()
            .AddType<Parrot>()
            .AddType<Eagle>()
            .AddType<Dog>()
            .AddType<Temperature>()
            .AddType<Minor>()
            .AddType<Major>();

        schema?.Invoke(builder);

        return TestGateway.BuildAsync(builder);
    }

    private static FakeRunner Rows(string[] columns, params string?[][] rows) => new() { ResultSet = new AthenaResultSet(columns, rows) };

    private static FakeRunner Activities() => Rows(
        ["id", "url", "amount", "kind", "owner"],
        ["1", "/a", null, "click", "ann"],
        ["2", null, "9.5", "refund", "bob"]);

    private static async Task<string> RunAsync(FakeRunner runner, string query, Action<IServiceCollection>? services = null, Action<AthenaOptions>? configure = null)
        => (await (await CreateAsync(runner, services, configure)).ExecuteAsync(query)).ToJson();

    private const string AllKinds = "\"kind\" IN ('click', 'purchase', 'refund')";

    [Fact]
    public async Task The_fields_of_each_type_and_the_discriminator_are_read()
    {
        var runner = Activities();

        var json = await RunAsync(runner, "{ activities { __typename id ... on Click { url } ... on Purchase { amount } } }");

        Assert.Equal($"SELECT \"id\", \"url\", \"amount\", \"kind\" FROM \"activities\" WHERE {AllKinds} LIMIT 100", Assert.Single(runner.Statements));
        Assert.Matches("""(?s)"__typename": "Click",\s*"id": 1,\s*"url": "/a".*"__typename": "Purchase",\s*"id": 2,\s*"amount": 9.5""", json);
    }

    [Fact]
    public async Task A_field_of_one_type_only_is_read_for_that_type()
    {
        var runner = Activities();

        var json = await RunAsync(runner, "{ activities { ... on Click { url } } }");

        // The refund row has no amount, which its property does not accept as NULL: it is not read for it.
        Assert.Equal($"SELECT \"url\", \"kind\" FROM \"activities\" WHERE {AllKinds} LIMIT 100", Assert.Single(runner.Statements));
        Assert.DoesNotContain("errors", json);
    }

    [Fact]
    public async Task A_resolver_of_a_subtype_reads_every_column_of_every_type()
    {
        var runner = Rows(["id", "kind", "owner", "url", "tags", "pageid", "amount"], ["2", "purchase", "bob", null, null, null, "3"]);

        var json = await RunAsync(runner, "{ activities { ... on Purchase { label } } }");

        Assert.Equal(
            $"SELECT \"id\", \"kind\", \"owner\", \"url\", CAST(\"tags\" AS JSON) AS \"tags\", \"pageid\", \"amount\" FROM \"activities\" WHERE {AllKinds} LIMIT 100",
            Assert.Single(runner.Statements));
        Assert.Contains("\"label\": \"bob:3\"", json);
    }

    [Fact]
    public async Task The_client_filters_and_sorts_by_the_columns_of_the_base_type()
    {
        var runner = Activities();

        await RunAsync(runner, "{ activities(where: { owner: { eq: \"ann\" } }, order: { id: DESC }) { id } }");

        Assert.Equal(
            $"SELECT \"id\", \"kind\" FROM \"activities\" WHERE {AllKinds} AND \"owner\" = 'ann' ORDER BY \"id\" DESC LIMIT 100",
            Assert.Single(runner.Statements));
    }

    [Fact]
    public async Task A_query_of_a_subtype_is_restricted_to_its_values_and_filters_by_its_columns()
    {
        var runner = Rows(["id", "url"], ["1", "/a"]);

        var json = await RunAsync(runner, "{ clicks(where: { url: { eq: \"/a\" } }) { id url } }");

        Assert.Equal(
            "SELECT \"id\", \"url\" FROM \"activities\" WHERE \"kind\" = 'click' AND \"url\" = '/a' LIMIT 100",
            Assert.Single(runner.Statements));
        Assert.Contains("\"url\": \"/a\"", json);
    }

    [Fact]
    public async Task A_fallback_type_takes_the_other_rows_and_those_without_a_value()
    {
        var runner = Rows(["id", "level", "text", "kind"], ["1", "3", null, "alarm"], ["2", null, "hum", "buzz"], ["3", null, "x", null]);

        var json = await RunAsync(runner, "{ signals { __typename ... on Alarm { level } ... on Noise { text } } }");

        Assert.Equal("SELECT \"level\", \"text\", \"kind\" FROM \"signals\" LIMIT 100", Assert.Single(runner.Statements));
        Assert.Matches("""(?s)"Alarm",\s*"level": 3.*"Noise",\s*"text": "hum".*"Noise",\s*"text": "x"\s*""", json);
    }

    [Fact]
    public async Task A_query_of_the_fallback_type_leaves_out_the_values_of_the_others()
    {
        var runner = Rows(["id"], ["2"]);

        await RunAsync(runner, "{ noise { id } }");

        Assert.Equal("SELECT \"id\" FROM \"signals\" WHERE (\"kind\" IS NULL OR NOT (\"kind\" = 'alarm')) LIMIT 100", Assert.Single(runner.Statements));
    }

    [Fact]
    public async Task A_union_works_the_same_way_and_the_discriminator_can_be_a_number()
    {
        var runner = Rows(["id", "width", "seconds", "format"], ["1", "640", null, "1"], ["2", null, "30", "2"]);

        var json = await RunAsync(runner, "{ media(where: { id: { gt: 0 } }) { __typename ... on Photo { id width } ... on Video { seconds } } }");

        Assert.Equal(
            "SELECT \"id\", \"width\", \"seconds\", \"format\" FROM \"media\" WHERE \"format\" IN (1, 2) AND \"id\" > 0 LIMIT 100",
            Assert.Single(runner.Statements));
        Assert.Matches("""(?s)"Photo",\s*"id": 1,\s*"width": 640.*"Video",\s*"seconds": 30""", json);
    }

    [Fact]
    public async Task An_intermediate_type_reads_its_own_subtypes()
    {
        var runner = Rows(["id", "word", "wingspan", "species"], ["1", "hi", "30", "parrot"], ["2", null, "200", "eagle"]);

        var json = await RunAsync(runner, "{ birds { __typename wingspan ... on Parrot { word } } }");

        Assert.Equal(
            "SELECT \"wingspan\", \"word\", \"species\" FROM \"animals\" WHERE \"species\" IN ('parrot', 'eagle') LIMIT 100",
            Assert.Single(runner.Statements));
        Assert.Matches("""(?s)"Parrot",\s*"wingspan": 30,\s*"word": "hi".*"Eagle",\s*"wingspan": 200""", json);
    }

    [Fact]
    public async Task A_connection_pages_over_the_types_and_counts_only_their_rows()
    {
        var runner = new FakeRunner
        {
            Handler = sql => sql.StartsWith("SELECT count(*)", StringComparison.Ordinal)
                ? new AthenaResultSet(["_col0"], [["2"]])
                : new AthenaResultSet(["id", "url", "kind"], [["1", "/a", "click"]])
        };

        var json = await RunAsync(runner, "{ activityPages(first: 1) { totalCount nodes { id ... on Click { url } } } }");

        Assert.Contains($"SELECT count(*) FROM \"activities\" WHERE {AllKinds}", runner.Statements);
        Assert.Contains($"SELECT \"id\", \"url\", \"kind\" FROM \"activities\" WHERE {AllKinds} ORDER BY \"id\" ASC LIMIT 2", runner.Statements);
        Assert.DoesNotContain("errors", json);
    }

    [Fact]
    public async Task A_relation_of_the_base_type_and_one_of_a_subtype_are_loaded()
    {
        var runner = new FakeRunner
        {
            Handler = sql => sql switch
            {
                _ when sql.Contains("FROM \"accounts\"") => new AthenaResultSet(["login", "email"], [["ann", "a@zoo"], ["bob", "b@zoo"]]),
                _ when sql.Contains("FROM \"pages\"") => new AthenaResultSet(["id", "title"], [["7", "Home"]]),
                _ => new AthenaResultSet(["owner", "pageid", "kind"], [["ann", "7", "click"], ["bob", null, "refund"]])
            }
        };

        var json = await RunAsync(runner, "{ activities { account { email } ... on Click { page { title } } } }");

        // The relation of a subtype is not joined: the rows of the other types have no such property.
        Assert.Contains($"SELECT \"owner\", \"pageid\", \"kind\" FROM \"activities\" WHERE {AllKinds} LIMIT 100", runner.Statements);
        Assert.Contains(runner.Statements, s => s.Contains("FROM \"pages\" WHERE \"id\" IN (7)"));
        // A relation is a field of each type: the one of the base type is loaded once per type of the rows.
        Assert.Equal(2, runner.Statements.Count(s => s.Contains("FROM \"accounts\"")));
        Assert.Matches("""(?s)"a@zoo".*"title": "Home".*"b@zoo"\s*""", json);
    }

    [Fact]
    public async Task A_relation_can_lead_to_the_base_type()
    {
        var runner = new FakeRunner
        {
            Handler = sql => sql.Contains("FROM \"sessions\"")
                ? new AthenaResultSet(["id"], [["1"]])
                : new AthenaResultSet(["id", "url", "kind"], [["1", "/a", "click"]])
        };

        var json = await RunAsync(runner, "{ sessions { activities { __typename ... on Click { url } } } }");

        Assert.Contains($"SELECT \"url\", \"kind\", \"id\" FROM \"activities\" WHERE {AllKinds} AND \"id\" IN (1) LIMIT 1001", runner.Statements);
        Assert.Matches("""(?s)"Click",\s*"url": "/a"\s*""", json);
    }

    [Fact]
    public async Task The_array_of_a_subtype_is_cut()
    {
        var runner = Rows(["tags", "kind"], ["[\"a\"]", "click"]);

        await RunAsync(runner, "{ activities { ... on Click { tags(take: 1) } } }");

        Assert.Contains("slice(\"tags\", 1, 1)", Assert.Single(runner.Statements));
    }

    [Fact]
    public async Task The_factory_reads_the_columns_of_every_type()
    {
        var runner = Rows(["id", "kind", "owner", "url", "tags", "pageid", "amount"], ["1", "click", null, null, null, null, null]);

        var json = await RunAsync(runner, "{ factoryActivities }");

        Assert.Equal(
            $"SELECT \"id\", \"kind\", \"owner\", \"url\", CAST(\"tags\" AS JSON) AS \"tags\", \"pageid\", \"amount\" FROM \"activities\" WHERE {AllKinds} LIMIT 100",
            Assert.Single(runner.Statements));
        Assert.Contains("\"Click\"", json);
    }

    [Fact]
    public async Task A_row_filter_of_the_base_type_applies_to_the_subtypes()
    {
        var runner = Rows(["id", "kind"], ["1", "click"]);
        Action<IServiceCollection> filter = s => s.AddAthenaRowFilter<Activity>((f, _) => f.Where(a => a.Owner, "ann"));

        await RunAsync(runner, "{ clicks { id } }", filter);
        await RunAsync(runner, "{ activities { id } }", filter);

        Assert.Equal("SELECT \"id\" FROM \"activities\" WHERE \"kind\" = 'click' AND \"owner\" = 'ann' LIMIT 100", runner.Statements[0]);
        Assert.Equal($"SELECT \"id\", \"kind\" FROM \"activities\" WHERE {AllKinds} AND \"owner\" = 'ann' LIMIT 100", runner.Statements[1]);
    }

    [Fact]
    public async Task A_row_filter_of_a_subtype_cannot_be_passed_by_asking_for_the_base_type()
    {
        var runner = Rows(["id", "kind"]);

        var json = await RunAsync(runner, "{ activities { id } }", s => s.AddAthenaRowFilter<Click>((f, _) => f.Where(c => c.Url, "/a")));

        Assert.Empty(runner.Statements);
        Assert.Contains("register it on `Activity`", json);
    }

    [Fact]
    public async Task A_mask_of_a_subtype_holds_for_a_query_of_the_base_type()
    {
        var runner = Rows(["url", "kind"], ["x", "click"]);

        await RunAsync(runner, "{ activities { ... on Click { url } } }", s => s.AddAthenaColumnMask<Click, string?>(c => c.Url, AthenaColumnMask.Replace(".+", "x")));

        Assert.Contains("regexp_replace(\"url\"", Assert.Single(runner.Statements));
    }

    [Fact]
    public async Task A_mask_of_the_base_type_holds_for_a_subtype()
    {
        var runner = Rows(["owner"], ["x"]);

        await RunAsync(runner, "{ clicks { owner } }", s => s.AddAthenaColumnMask<Activity, string?>(a => a.Owner, AthenaColumnMask.Replace(".+", "x")));

        Assert.Contains("regexp_replace(\"owner\"", Assert.Single(runner.Statements));
    }

    private sealed class Deny(Type type, string property) : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, System.Reflection.PropertyInfo info, AthenaColumnUsage usage)
            => entityType != type || info.Name != property;
    }

    [Theory]
    [InlineData(typeof(Click), nameof(Click.Url), "{ activities { ... on Click { url } } }")]
    [InlineData(typeof(Activity), nameof(Activity.Owner), "{ clicks { owner } }")]
    [InlineData(typeof(Activity), nameof(Activity.Owner), "{ activities { ... on Purchase { owner } } }")]
    public async Task A_column_the_user_may_not_read_is_refused(Type type, string property, string query)
    {
        var runner = Rows(["id", "kind"]);

        var json = await RunAsync(runner, query, s => s.AddSingleton<IAthenaColumnAuthorizer>(new Deny(type, property)));

        Assert.Empty(runner.Statements);
        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
    }

    [Fact]
    public async Task A_masked_discriminator_does_not_tell_the_types_apart()
    {
        var runner = Rows(["id", "kind"]);

        var json = await RunAsync(runner, "{ activities { id } }", s => s.AddAthenaColumnMask<Activity, string?>(a => a.Kind, AthenaColumnMask.Null));

        Assert.Empty(runner.Statements);
        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
    }

    [Fact]
    public async Task A_partitioned_discriminator_restricts_a_subtype_and_not_the_base_type()
    {
        var runner = Rows(["id", "sensor"], ["1", "t"]);

        var all = await RunAsync(runner, "{ readings { id } }");
        await RunAsync(runner, "{ temperatures { id } }");

        Assert.Contains(AthenaErrorCodes.PartitionFilterRequired, all);
        Assert.Equal("SELECT \"id\" FROM \"readings\" WHERE \"sensor\" = 't' LIMIT 100", Assert.Single(runner.Statements));
    }

    [Fact]
    public async Task The_settings_of_the_base_type_apply_to_a_subtype()
    {
        var runner = Rows(["id"], ["1"]);

        await RunAsync(runner, "{ clicks { id } }", configure: o => o.Entities["Activity"] = new() { DefaultLimit = 7 });

        Assert.EndsWith("LIMIT 7", Assert.Single(runner.Statements));
    }

    [Fact]
    public async Task A_joined_relation_of_the_base_type_is_joined_once()
    {
        var runner = Rows(["kind", "owner", "athena_j1_email", "athena_j1_login"], ["alarm", "ann", "a@zoo", "ann"]);

        var json = await RunAsync(runner, "{ signals { account { email } ... on Alarm { other: account { login } } } }");

        var sql = Assert.Single(runner.Statements);
        Assert.Contains("LEFT JOIN", sql);
        Assert.DoesNotContain("athena_j2", sql);
        Assert.Contains("\"email\": \"a@zoo\"", json);
        Assert.Contains("\"login\": \"ann\"", json);
    }

    [Fact]
    public async Task An_aggregation_of_the_base_type_counts_its_rows_only()
    {
        var runner = Rows(["owner", "count"], ["ann", "2"]);

        await RunAsync(runner, "{ activityStats(groupBy: [OWNER]) { keys { owner } count } }");

        Assert.Contains($"FROM \"activities\" WHERE {AllKinds} GROUP BY \"owner\"", Assert.Single(runner.Statements));
    }

    [Fact]
    public async Task A_condition_on_related_rows_of_the_base_type_sees_its_rows_only()
    {
        var runner = Rows(["id"], ["1"]);

        await RunAsync(runner, "{ sessions(where: { activities: { some: { owner: { eq: \"ann\" } } } }) { id } }");

        Assert.Contains("\"kind\" IN ('click', 'purchase', 'refund')", Assert.Single(runner.Statements));
        Assert.Contains("EXISTS", runner.Sql);
    }

    [Fact]
    public async Task A_computed_column_of_a_subtype_is_read_under_the_base_type()
    {
        var runner = Rows(["loud", "format"], ["HI", "1"]);

        var json = await RunAsync(runner, "{ media { ... on Photo { loud } } }");

        Assert.Equal("SELECT upper(\"title\") AS \"loud\", \"format\" FROM \"media\" WHERE \"format\" IN (1, 2) LIMIT 100", Assert.Single(runner.Statements));
        Assert.Contains("\"loud\": \"HI\"", json);
    }

    [Fact]
    public async Task Pages_of_distinct_rows_cannot_be_sorted_by_a_field_of_a_subtype()
    {
        var runner = Rows(["url", "kind"]);
        var executor = await CreateAsync(runner, schema: b => b.AddAthenaEntity<Activity>("events", "activities", o => o.Arguments = AthenaArguments.Distinct));

        var json = (await executor.ExecuteAsync("{ eventsConnection(distinct: true) { nodes { ... on Click { url } } } }")).ToJson();

        Assert.Empty(runner.Statements);
        Assert.Contains(AthenaErrorCodes.InvalidDistinct, json);
    }

    [Fact]
    public async Task The_discriminator_can_be_an_enum()
    {
        var runner = Rows(["id", "level"], ["1", "High"]);

        var json = await RunAsync(runner, "{ tickets { __typename id } }");

        Assert.Equal("SELECT \"id\", \"level\" FROM \"tickets\" WHERE \"level\" IN ('Low', 'High') LIMIT 100", Assert.Single(runner.Statements));
        Assert.Contains("\"Major\"", json);
    }

    [Fact]
    public async Task A_denied_discriminator_still_tells_the_types_apart_and_cannot_be_selected()
    {
        var runner = Rows(["id", "kind"], ["1", "click"]);
        Action<IServiceCollection> deny = s => s.AddSingleton<IAthenaColumnAuthorizer>(new Deny(typeof(Activity), nameof(Activity.Kind)));

        var types = await RunAsync(runner, "{ activities { __typename id } }", deny);
        var values = await RunAsync(runner, "{ activities { kind } }", deny);

        Assert.Contains("\"Click\"", types);
        Assert.Contains(AthenaErrorCodes.ColumnForbidden, values);
        Assert.Single(runner.Statements);
    }

    [Fact]
    public async Task A_relation_that_leads_to_the_base_type_is_not_joined()
    {
        var runner = new FakeRunner
        {
            Handler = sql => sql.Contains("FROM \"bookmarks\"")
                ? new AthenaResultSet(["activityid"], [["1"]])
                : new AthenaResultSet(["id", "kind"], [["1", "click"]])
        };

        var json = await RunAsync(runner, "{ bookmarks { activity { __typename } } }");

        Assert.Equal(2, runner.Statements.Count);
        Assert.DoesNotContain(runner.Statements, s => s.Contains("JOIN"));
        Assert.Contains("\"Click\"", json);
    }

    // GQL-13
    [Fact]
    public async Task A_default_of_the_base_type_applies_to_a_subtype()
    {
        var runner = Rows(["id"], ["1"]);

        await RunAsync(runner, "{ clicks { id } }", s => s.AddAthenaDefaultFilter<Activity>(_ => a => a.Owner == "ann"));

        Assert.Equal("SELECT \"id\" FROM \"activities\" WHERE \"kind\" = 'click' AND \"owner\" = 'ann' LIMIT 100", Assert.Single(runner.Statements));
    }

    [Fact]
    public async Task A_generated_field_is_of_the_interface()
    {
        var runner = Rows(["id", "url", "kind"], ["1", "/a", "click"]);
        var executor = await CreateAsync(
            runner,
            schema: b => b.AddAthenaEntity<Activity>("events", "activities", o => o.SingularName = "event"));

        var list = (await executor.ExecuteAsync("{ events { ... on Click { url } } }")).ToJson();
        var single = (await executor.ExecuteAsync("{ event(id: 1) { __typename } }")).ToJson();

        Assert.Contains("\"url\": \"/a\"", list);
        Assert.Contains("\"Click\"", single);
        Assert.Equal($"SELECT \"url\", \"kind\" FROM \"activities\" WHERE {AllKinds} LIMIT 100", runner.Statements[0]);
        Assert.Equal($"SELECT \"kind\" FROM \"activities\" WHERE {AllKinds} AND \"id\" = 1 LIMIT 1", runner.Statements[1]);
    }

    [AthenaSubtype(typeof(Lonely), "a")]
    public abstract class Mislaid
    {
        public int Id { get; set; }
    }

    public class Lonely : Mislaid;

    [AthenaSubtype(typeof(First), "a")]
    [AthenaSubtype(typeof(Second), "a")]
    public abstract class SameValue
    {
        [AthenaDiscriminator]
        public string? Kind { get; set; }
    }

    public class First : SameValue;

    public class Second : SameValue;

    [AthenaSubtype(typeof(Left))]
    [AthenaSubtype(typeof(Right))]
    public abstract class TwoFallbacks
    {
        [AthenaDiscriminator]
        public string? Kind { get; set; }
    }

    public class Left : TwoFallbacks;

    public class Right : TwoFallbacks;

    [AthenaSubtype(typeof(Text), "t")]
    [AthenaSubtype(typeof(Number), "n")]
    public abstract class TwoShapes
    {
        [AthenaDiscriminator]
        public string? Kind { get; set; }
    }

    public class Text : TwoShapes
    {
        [AthenaColumn("value", FixedLength = true)]
        public string? Value { get; set; }
    }

    public class Number : TwoShapes
    {
        [AthenaColumn("value")]
        public int? Value { get; set; }
    }

    [AthenaSubtype(typeof(Account), "a")]
    public abstract class Stranger
    {
        [AthenaDiscriminator]
        public string? Kind { get; set; }
    }

    [Theory]
    [InlineData(typeof(Mislaid), "[AthenaDiscriminator]")]
    [InlineData(typeof(SameValue), "the value `a`")]
    [InlineData(typeof(TwoFallbacks), "names no value")]
    [InlineData(typeof(TwoShapes), "the column `value`")]
    [InlineData(typeof(Stranger), "does not derive")]
    public void A_declaration_that_cannot_work_is_told(Type type, string message)
    {
        var error = Assert.ThrowsAny<Exception>(
            () => Sql.AthenaQueryDefinition.Create("t", Metadata.AthenaEntityMap.For(type)));

        Assert.Contains(message, error.GetBaseException().Message);
    }
}
