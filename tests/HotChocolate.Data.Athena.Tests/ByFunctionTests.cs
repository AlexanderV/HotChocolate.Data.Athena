using System.Reflection;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// AGG-07
public class ByFunctionTests
{
    private readonly FakeRunner _runner = new()
    {
        Handler = sql => sql.Contains("k_owner")
            ? new AthenaResultSet(
                ["k_owner", "maxby_status_updated", "minby_status_updated", "maxby_status_priority"],
                [["ann", "closed", "open", "open"], ["bob", null, "open", "closed"]])
            : new AthenaResultSet(["owner", "latest", "first"], [["ann", "closed", "open"]])
    };

    [Fact]
    public async Task The_value_of_the_newest_and_the_oldest_row_is_read_in_the_description()
    {
        var json = await ExecuteAsync("{ ownerStats { owner latest first } }");

        Assert.Equal(
            """
            SELECT "owner" AS "owner", max_by("status", "updated") AS "latest", min_by("status", "updated") AS "first" FROM "tickets" GROUP BY "owner" LIMIT 100
            """.Trim(),
            _runner.Sql);
        Assert.Contains("\"latest\": \"closed\"", json);
        Assert.Contains("\"first\": \"open\"", json);
    }

    [Fact]
    public async Task Fields_of_a_function_of_two_columns_are_named_by_the_second_column()
    {
        var schema = (await TestGateway.CreateExecutorAsync<Query>(_runner)).Schema.ToString().ReplaceLineEndings("\n");

        Assert.Contains("maxBy: TicketMaxByFields!", schema);
        Assert.Contains("minBy: TicketMinByFields!", schema);

        var fields = Block(schema, "type TicketMaxByFields");

        Assert.Contains("status(by: TicketField!): String", fields.Replace("\n", " ").Replace("  ", " "));
        Assert.Contains("priority(by: TicketField!)", fields.Replace("\n", " ").Replace("  ", " "));

        // `having` and `order` name one column: they cannot name a function that needs two.
        var functions = Block(schema, "enum AthenaAggregateFunction ");
        Assert.DoesNotContain("MAX_BY", functions);
        Assert.DoesNotContain("MIN_BY", functions);
    }

    [Fact]
    public async Task The_client_names_the_column_that_picks_the_row()
    {
        var json = await ExecuteAsync(
            """
            {
              ticketsAggregate(groupBy: [OWNER]) {
                keys { owner }
                maxBy { status(by: UPDATED) }
                minBy { status(by: UPDATED) }
                byPriority: maxBy { status(by: PRIORITY) }
              }
            }
            """);

        Assert.Equal(
            """
            SELECT "owner" AS "k_owner", max_by("status", "updated") AS "maxby_status_updated", min_by("status", "updated") AS "minby_status_updated", max_by("status", "priority") AS "maxby_status_priority" FROM "tickets" GROUP BY "owner" LIMIT 100
            """.Trim(),
            _runner.Sql);
        Assert.Contains("\"maxBy\": {", json);
        Assert.Contains("\"status\": \"closed\"", json);
        Assert.Contains("\"byPriority\": {", json);
        Assert.Contains("\"status\": null", json);
    }

    [Fact]
    public async Task The_same_field_with_two_columns_is_two_values()
    {
        var json = await ExecuteAsync(
            """
            {
              ticketsAggregate(groupBy: [OWNER]) {
                keys { owner }
                maxBy {
                  newest: status(by: UPDATED)
                  highest: status(by: PRIORITY)
                }
              }
            }
            """);

        Assert.Contains("max_by(\"status\", \"updated\") AS \"maxby_status_updated\"", _runner.Sql);
        Assert.Contains("max_by(\"status\", \"priority\") AS \"maxby_status_priority\"", _runner.Sql);
        Assert.Contains("\"newest\": \"closed\"", json);
        Assert.Contains("\"highest\": \"open\"", json);
    }

    [Fact]
    public async Task The_column_may_come_from_a_variable()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(_runner);
        var result = await executor.ExecuteAsync(
            OperationRequestBuilder.New()
                .SetDocument("query($by: TicketField!) { ticketsAggregate(groupBy: [OWNER]) { keys { owner } maxBy { status(by: $by) } } }")
                .SetVariableValues(new Dictionary<string, object?> { ["by"] = "UPDATED" })
                .Build());

        Assert.DoesNotContain("\"errors\"", result.ToJson());
        Assert.Contains("max_by(\"status\", \"updated\")", _runner.Sql);
    }

    [Fact]
    public async Task The_server_may_allow_only_the_functions_of_two_columns()
    {
        var schema = (await TestGateway.CreateExecutorAsync<Query>(_runner)).Schema.ToString().ReplaceLineEndings("\n");
        var group = Block(schema, "type NewestAggregate ");

        Assert.Contains("maxBy", group);
        Assert.DoesNotContain("minBy", group);
        Assert.DoesNotContain("count", group);

        var arguments = Block(schema, "newestAggregate(", ')');

        Assert.DoesNotContain("having", arguments);
        Assert.Contains("order", arguments);
    }

    [Fact]
    public async Task The_column_that_picks_the_row_needs_the_right_to_read_it()
    {
        var executor = await TestGateway.CreateExecutorAsync<Query>(
            _runner,
            configureSchema: b => b.Services.AddScoped<IAthenaColumnAuthorizer, DenyPriority>());

        var json = (await executor.ExecuteAsync(
            "{ ticketsAggregate(groupBy: [OWNER]) { maxBy { status(by: PRIORITY) } } }")).ToJson();

        Assert.Contains(AthenaErrorCodes.ColumnForbidden, json);
        Assert.Empty(_runner.Statements);
    }

    [Fact]
    public void A_column_to_pick_by_has_to_be_named_in_the_description()
        => Assert.Throws<ArgumentException>(
            () => new AthenaAggregateBuilder<Ticket, OwnerStats>().MaxBy(s => s.Latest, t => t.Status, t => t.Id.Length));

    private async Task<string> ExecuteAsync(string query)
    {
        var json = await TestGateway.ExecuteAsync<Query>(query, _runner);

        Assert.False(json.Contains("\"errors\""), json);
        return json;
    }

    private static string Block(string schema, string start, char end = '}')
    {
        var index = schema.IndexOf(start, StringComparison.Ordinal);
        Assert.True(index >= 0, $"`{start}` is not in the schema.");

        var block = schema[(index + start.Length)..];
        return block[..block.IndexOf(end)].TrimStart(' ', '{').Trim();
    }

    private sealed class DenyPriority : IAthenaColumnAuthorizer
    {
        public bool IsAllowed(Type entityType, PropertyInfo property, AthenaColumnUsage usage)
            => property.Name != nameof(Ticket.Priority);
    }

    public class Query
    {
        public IExecutable<OwnerStats> GetOwnerStats(IResolverContext context)
            => context.AthenaAggregate<Ticket, OwnerStats>("tickets", g => g
                .Key(s => s.Owner, t => t.Owner)
                .MaxBy(s => s.Latest, t => t.Status, t => t.Updated)
                .MinBy(s => s.First, t => t.Status, t => t.Updated));

        [UseAthenaAggregation<Ticket>]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetTicketsAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Ticket>("tickets").ExecuteAsync(ct);

        [UseAthenaAggregation<Ticket>(Name = "Newest", Functions = AthenaAggregateFunctions.MaxBy)]
        public Task<IReadOnlyList<AthenaAggregateRow>> GetNewestAggregate(IResolverContext context, CancellationToken ct)
            => context.AthenaAggregation<Ticket>("tickets").ExecuteAsync(ct);
    }

    public class Ticket
    {
        public string Id { get; set; } = string.Empty;

        public string? Owner { get; set; }

        public string? Status { get; set; }

        public int Priority { get; set; }

        public DateTimeOffset Updated { get; set; }
    }

    public class OwnerStats
    {
        public string? Owner { get; set; }

        public string? Latest { get; set; }

        public string? First { get; set; }
    }
}
