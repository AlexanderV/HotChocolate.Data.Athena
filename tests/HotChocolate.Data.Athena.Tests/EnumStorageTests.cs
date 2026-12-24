using System.Runtime.Serialization;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Resolvers;

namespace HotChocolate.Data.Athena.Tests;

// BUG-08
public class EnumStorageTests
{
    private readonly FakeRunner _runner = new();

    [Theory]
    [InlineData("priority: { eq: HIGH }", "\"priority\" = 3")]
    [InlineData("priority: { in: [LOW, HIGH] }", "\"priority\" IN (1, 3)")]
    [InlineData("priority: { neq: LOW }", "\"priority\" <> 1")]
    [InlineData("status: { eq: IN_PROGRESS }", "\"status\" = 'in-progress'")]
    [InlineData("status: { nin: [DONE, IN_PROGRESS] }", "\"status\" NOT IN ('done', 'in-progress')")]
    [InlineData("kind: { eq: BUG }", "\"kind\" = 'Bug'")]
    [InlineData("labels: { some: { eq: IN_PROGRESS } }", "any_match(\"labels\", x -> x = 'in-progress')")]
    public async Task Filters_use_the_stored_form(string where, string expected)
    {
        var json = await TestGateway.ExecuteAsync<Query>($"{{ tickets(where: {{ {where} }}) {{ id }} }}", _runner);

        Assert.DoesNotContain("errors", json);
        Assert.Equal($"""SELECT "id" FROM "tickets" WHERE {expected} LIMIT 100""", _runner.Sql);
    }

    [Fact]
    public void Stored_values_are_read()
    {
        var result = new AthenaResultSet(
            ["id", "priority", "status", "kind", "labels", "access"],
            [
                ["t-1", "3", "in-progress", "bug", """["done","in-progress"]""", "3"],
                ["t-2", "1", "DONE", "Task", "[]", "0"]
            ]);

        var tickets = AthenaRowMapper.Map<Ticket>(result);

        Assert.Equal(Priority.High, tickets[0].Priority);
        Assert.Equal(Status.InProgress, tickets[0].Status);
        Assert.Equal(Kind.Bug, tickets[0].Kind);
        Assert.Equal([Status.Done, Status.InProgress], tickets[0].Labels!);
        Assert.Equal(Access.Read | Access.Write, tickets[0].Access);
        Assert.Equal(Status.Done, tickets[1].Status);
        Assert.Equal(Access.None, tickets[1].Access);
    }

    [Theory]
    [InlineData("priority", "7")]
    [InlineData("priority", "High")]
    [InlineData("priority", "1.5")]
    [InlineData("status", "2")]
    [InlineData("status", "unknown")]
    [InlineData("kind", "0")]
    [InlineData("labels", """["done","nope"]""")]
    public void Values_that_are_not_members_are_invalid(string column, string value)
    {
        var result = new AthenaResultSet(["id", column], [["t-1", value]]);

        var error = Assert.ThrowsAny<GraphQLException>(() => AthenaRowMapper.Map<Ticket>(result)).Errors[0];

        Assert.Equal(AthenaErrorCodes.InvalidValue, error.Code);
        Assert.DoesNotContain(value, error.Message);
    }

    [Fact]
    public void Literals_use_the_stored_form()
    {
        Assert.Equal("3", PrestoSqlFormatter.FormatValue(Priority.High));
        Assert.Equal("'in-progress'", PrestoSqlFormatter.FormatValue(Status.InProgress));
        Assert.Equal("'Bug'", PrestoSqlFormatter.FormatValue(Kind.Bug));
        Assert.Equal("3", PrestoSqlFormatter.FormatValue(Access.Read | Access.Write));
        Assert.Equal("'Read, Write'", PrestoSqlFormatter.FormatValue(Rights.Read | Rights.Write));
        Assert.Throws<NotSupportedException>(() => PrestoSqlFormatter.FormatValue((Kind)42));
    }

    [Fact]
    public async Task Server_predicates_and_group_keys_use_the_stored_form()
    {
        await TestGateway.ExecuteAsync<Query>("{ urgent { id } }", _runner);

        Assert.Equal(
            """SELECT "id" FROM "tickets" WHERE "priority" = 3 AND "status" IN ('open', 'in-progress') LIMIT 100""",
            _runner.Sql);
    }

    public class Query
    {
        [UseFiltering]
        public IExecutable<Ticket> GetTickets(IResolverContext context) => context.AthenaQuery<Ticket>("tickets");

        public IExecutable<Ticket> GetUrgent(IResolverContext context)
            => context.AthenaQuery<Ticket>("tickets")
                .Where(t => t.Priority, Priority.High)
                .WhereIn(t => t.Status, [Status.Open, Status.InProgress]);
    }

    [AthenaEnum(AthenaEnumStorage.Number)]
    public enum Priority
    {
        Low = 1,
        Normal = 2,
        High = 3
    }

    public enum Status
    {
        [EnumMember(Value = "open")]
        Open,

        [EnumMember(Value = "in-progress")]
        InProgress,

        [EnumMember(Value = "done")]
        Done
    }

    public enum Kind
    {
        Task,
        Bug
    }

    [Flags]
    [AthenaEnum(AthenaEnumStorage.Number)]
    public enum Access
    {
        None = 0,
        Read = 1,
        Write = 2
    }

    [Flags]
    public enum Rights
    {
        None = 0,
        Read = 1,
        Write = 2
    }

    public class Ticket
    {
        public string Id { get; set; } = string.Empty;

        public Priority? Priority { get; set; }

        public Status? Status { get; set; }

        public Kind? Kind { get; set; }

        public List<Status>? Labels { get; set; }

        public Access? Access { get; set; }
    }
}
