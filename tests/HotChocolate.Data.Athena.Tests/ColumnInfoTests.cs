using Amazon.Athena;
using Amazon.Athena.Model;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace HotChocolate.Data.Athena.Tests;

// API-18: the types Athena gives to the columns of a result.
public class ColumnInfoTests
{
    private readonly IAmazonAthena _athena = Substitute.For<IAmazonAthena>();

    public ColumnInfoTests()
    {
        _athena.StartQueryExecutionAsync(Arg.Any<StartQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new StartQueryExecutionResponse { QueryExecutionId = "q-1" });
        _athena.GetQueryExecutionAsync(Arg.Any<GetQueryExecutionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryExecutionResponse
            {
                QueryExecution = new QueryExecution
                {
                    StatementType = StatementType.DML,
                    Status = new QueryExecutionStatus { State = QueryExecutionState.SUCCEEDED }
                }
            });
        _athena.GetQueryResultsAsync(Arg.Any<GetQueryResultsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueryResultsResponse
            {
                ResultSet = new ResultSet
                {
                    ResultSetMetadata = new ResultSetMetadata
                    {
                        ColumnInfo =
                        [
                            new ColumnInfo { Name = "id", Type = "bigint", Precision = 19, Scale = 0, Nullable = ColumnNullable.NOT_NULL },
                            new ColumnInfo { Name = "price", Type = "decimal", Precision = 38, Scale = 10, Nullable = ColumnNullable.NULLABLE },
                            new ColumnInfo { Name = "note", Type = "varchar", Precision = 2147483647, Scale = 0, Nullable = ColumnNullable.UNKNOWN }
                        ]
                    },
                    Rows = [Row("id", "price", "note"), Row("1", "9.50", "x")]
                }
            });
    }

    [Fact]
    public async Task The_runner_reads_the_type_of_every_column()
    {
        var result = await Runner().ExecuteAsync("SELECT id, price, note FROM t");

        Assert.Equal(["id", "price", "note"], result.Columns);

        var info = result.ColumnInfo!;
        Assert.Equal(new AthenaColumnInfo("id", "bigint", 19, 0, false), info[0]);
        Assert.Equal(new AthenaColumnInfo("price", "decimal", 38, 10, true), info[1]);
        Assert.Null(info[2].Nullable);
    }

    [Fact]
    public async Task A_page_of_a_stored_result_has_them_too()
    {
        var page = await Runner().ReadAsync("q-1", null, 10);

        Assert.Equal("bigint", page.Result.ColumnInfo![0].Type);
        Assert.Equal(["1", "9.50", "x"], Assert.Single(page.Result.Rows));
    }

    [Fact]
    public void A_result_without_metadata_has_none()
    {
        Assert.Null(new AthenaResultSet(["id"], [["1"]]).ColumnInfo);
    }

    [Fact]
    public void An_invalid_value_is_named_with_the_type_of_its_column()
    {
        var result = new AthenaResultSet(["age"], [["x1"]])
        {
            ColumnInfo = [new AthenaColumnInfo("age", "varchar", 2147483647, 0, null)]
        };

        var error = Assert.ThrowsAny<GraphQLException>(() => AthenaRowMapper.Map<Person>(result)).Errors[0];

        Assert.Equal("The value of `age` in row 1 cannot be read as Int32. The column is varchar in Athena.", error.Message);
        Assert.DoesNotContain("x1", error.Message);
    }

    [Fact]
    public void A_decimal_column_is_named_with_its_precision_and_scale()
    {
        var result = new AthenaResultSet(["age"], [["99999999999"]])
        {
            ColumnInfo = [new AthenaColumnInfo("age", "decimal", 38, 0, true)]
        };

        var error = Assert.ThrowsAny<GraphQLException>(() => AthenaRowMapper.Map<Person>(result)).Errors[0];

        Assert.Equal("The value of `age` in row 1 does not fit into Int32. The column is decimal(38,0) in Athena.", error.Message);
        Assert.Equal(AthenaErrorCodes.ValueOutOfRange, error.Code);
    }

    [Fact]
    public void Without_the_types_the_message_is_what_it_was()
    {
        var error = Assert.ThrowsAny<GraphQLException>(() => AthenaRowMapper.Map<Person>(new AthenaResultSet(["age"], [["x1"]]))).Errors[0];

        Assert.Equal("The value of `age` in row 1 cannot be read as Int32.", error.Message);
    }

    [Fact]
    public void The_types_belong_to_the_columns_by_position_even_when_a_column_is_not_mapped()
    {
        var result = new AthenaResultSet(["other", "age"], [["a", "x1"]])
        {
            ColumnInfo = [new AthenaColumnInfo("other", "varchar", 10, 0, null), new AthenaColumnInfo("age", "double", 52, 0, null)]
        };

        var error = Assert.ThrowsAny<GraphQLException>(() => AthenaRowMapper.Map<Person>(result)).Errors[0];

        Assert.EndsWith("The column is double in Athena.", error.Message);
    }

    [Fact]
    public async Task A_query_of_GraphQL_names_the_type_of_the_column_in_its_error()
    {
        var runner = new FakeRunner
        {
            ResultSet = new AthenaResultSet(["age"], [["x1"]])
            {
                ColumnInfo = [new AthenaColumnInfo("age", "varchar", 2147483647, 0, null)]
            }
        };
        var executor = await TestGateway.BuildAsync(new ServiceCollection()
            .AddSingleton<IAthenaQueryRunner>(runner)
            .AddAthenaGateway()
            .AddGraphQLServer()
            .AddQueryType<PeopleQuery>()
            .ModifyCostOptions(o => o.EnforceCostLimits = false));

        var json = (await executor.ExecuteAsync("{ people { age } }")).ToJson();

        Assert.Contains("The column is varchar in Athena.", json);
    }

    private AthenaQueryRunner Runner()
        => new(
            _athena,
            Options.Create(new AthenaOptions { PollInterval = TimeSpan.FromMilliseconds(1), MaxPollInterval = TimeSpan.FromMilliseconds(2) }),
            NullLogger<AthenaQueryRunner>.Instance);

    private static Row Row(params string[] values) => new() { Data = [.. values.Select(v => new Datum { VarCharValue = v })] };

    public class Person
    {
        public int Age { get; set; }
    }

    public class PeopleQuery
    {
        public IExecutable<Person> GetPeople(IResolverContext context) => context.AthenaQuery<Person>("people");
    }
}
