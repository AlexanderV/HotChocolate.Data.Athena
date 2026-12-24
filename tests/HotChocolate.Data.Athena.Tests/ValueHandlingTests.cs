using System.Diagnostics.Metrics;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Resolvers;

namespace HotChocolate.Data.Athena.Tests;

// BUG-04, BUG-05
public class ValueHandlingTests
{
    private static readonly string[] s_columns = ["id", "age", "name", "kind", "token", "seen", "lines", "note"];

    private static AthenaResultSet Rows(params string?[][] rows) => new(s_columns, rows);

    private static string?[] Row(
        string? age = "3",
        string? name = "Leo",
        string? kind = "Cat",
        string? token = "12151fd2-7586-11e9-8f9e-2a86e4085a59",
        string? seen = "2024-01-15 10:30:00.000",
        string? lines = """[{"qty":1}]""",
        string? note = "n")
        => ["a", age, name, kind, token, seen, lines, note];

    [Theory]
    [InlineData("age", "Animal.Age")]
    [InlineData("name", "Animal.Name")]
    [InlineData("kind", "Animal.Kind")]
    public void Null_in_a_non_nullable_property_is_an_error(string column, string property)
    {
        var row = column switch
        {
            "age" => Row(age: null),
            "name" => Row(name: null),
            _ => Row(kind: null)
        };

        var error = Assert.ThrowsAny<GraphQLException>(() => AthenaRowMapper.Map<Animal>(Rows(Row(), row))).Errors[0];

        Assert.Equal(AthenaErrorCodes.NullValue, error.Code);
        Assert.Equal(
            $"The column `{column}` is NULL in row 2, but the property `{property}` does not accept null. "
            + "Declare the property as nullable or allow AthenaNullHandling.UseDefault.",
            error.Message);
    }

    [Fact]
    public void Null_in_a_nullable_property_is_fine()
    {
        var animal = AthenaRowMapper.Map<Animal>(Rows(Row(token: null, seen: null, lines: null, note: null))).Single();

        Assert.Null(animal.Token);
        Assert.Null(animal.Seen);
        Assert.Null(animal.Lines);
        Assert.Null(animal.Note);
    }

    [Fact]
    public void Null_keeps_the_initial_value_when_the_settings_allow_it()
    {
        var options = new AthenaOptions { NullHandling = AthenaNullHandling.UseDefault };

        var animal = AthenaRowMapper.Map<Animal>(Rows(Row(age: null, name: null, kind: null)), options).Single();

        Assert.Equal(0, animal.Age);
        Assert.Equal("unknown", animal.Name);
        Assert.Equal(Kind.Unknown, animal.Kind);
    }

    [Fact]
    public void A_column_overrides_the_null_handling_of_the_gateway()
    {
        var result = new AthenaResultSet(["id", "tags", "strict"], [["a", null, "x"], ["b", null, null]]);

        var error = Assert.ThrowsAny<GraphQLException>(
            () => AthenaRowMapper.Map<Tagged>(result, new AthenaOptions { NullHandling = AthenaNullHandling.UseDefault }));

        Assert.Contains("`strict` is NULL in row 2", error.Errors[0].Message);
        Assert.Empty(AthenaRowMapper.Map<Tagged>(new AthenaResultSet(["id", "tags"], [["a", null]])).Single().Tags);
    }

    [Theory]
    [InlineData("age", "abc", "The value of `age` in row 2 cannot be read as Int32.")]
    [InlineData("age", "99999999999", "The value of `age` in row 2 does not fit into Int32.")]
    [InlineData("kind", "Dragon", "The value of `kind` in row 2 cannot be read as Kind.")]
    [InlineData("token", "not-a-guid", "The value of `token` in row 2 cannot be read as Guid.")]
    [InlineData("seen", "yesterday", "The value of `seen` in row 2 cannot be read as DateTimeOffset.")]
    [InlineData("lines", """[{"qty":1},{"qty":"many"}]""", "The value of `lines` in row 2 at `$[1].qty` cannot be read as List`1.")]
    public void A_value_that_cannot_be_converted_is_an_error_without_the_value(string column, string value, string message)
    {
        var error = Assert.ThrowsAny<GraphQLException>(() => AthenaRowMapper.Map<Animal>(Rows(Row(), With(column, value)))).Errors[0];

        Assert.Equal(message, error.Message);
        Assert.Equal(
            message.Contains("fit") ? AthenaErrorCodes.ValueOutOfRange : AthenaErrorCodes.InvalidValue,
            error.Code);
        Assert.DoesNotContain(value, error.Message);
    }

    [Fact]
    public void Invalid_values_become_null_when_the_settings_allow_it()
    {
        var options = new AthenaOptions { InvalidValueHandling = AthenaInvalidValueHandling.UseNull };
        var replaced = 0L;

        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == AthenaDiagnostics.Name && instrument.Name == "athena.values.replaced")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref replaced, value));
        listener.Start();

        var animals = AthenaRowMapper.Map<Animal>(
            Rows(Row(), Row(token: "not-a-guid", seen: "yesterday", lines: "{")),
            options);

        Assert.NotNull(animals[0].Token);
        Assert.Null(animals[1].Token);
        Assert.Null(animals[1].Seen);
        Assert.Null(animals[1].Lines);
        Assert.True(Interlocked.Read(ref replaced) >= 3);

        // A property that does not accept null is still protected by the null handling.
        var error = Assert.ThrowsAny<GraphQLException>(() => AthenaRowMapper.Map<Animal>(Rows(Row(kind: "Dragon")), options));

        Assert.Equal(AthenaErrorCodes.NullValue, error.Errors[0].Code);
    }

    [Fact]
    public void A_column_overrides_the_invalid_value_handling_of_the_gateway()
    {
        var result = new AthenaResultSet(["id", "loose", "level"], [["a", "x", "1"], ["b", "2", "y"]]);

        var error = Assert.ThrowsAny<GraphQLException>(() => AthenaRowMapper.Map<Loose>(result));

        Assert.Contains("`level` in row 2", error.Errors[0].Message);
        Assert.Null(AthenaRowMapper.Map<Loose>(new AthenaResultSet(["id", "loose"], [["a", "x"]])).Single().LooseValue);
    }

    [Fact]
    public async Task The_client_gets_the_error_with_its_code()
    {
        var runner = new FakeRunner { ResultSet = Rows(Row(), Row(age: null)) };

        var json = await TestGateway.ExecuteAsync<Query>("{ animals { id age } }", runner);

        Assert.Contains(AthenaErrorCodes.NullValue, json);
        Assert.Contains("The column `age` is NULL in row 2", json);
    }

    [Fact]
    public async Task The_gateway_settings_reach_the_mapper()
    {
        var runner = new FakeRunner { ResultSet = Rows(Row(age: null, token: "broken")) };

        var json = await TestGateway.ExecuteAsync<Query>(
            "{ animals { id age token } }",
            runner,
            o =>
            {
                o.NullHandling = AthenaNullHandling.UseDefault;
                o.InvalidValueHandling = AthenaInvalidValueHandling.UseNull;
            });

        Assert.DoesNotContain("errors", json);
        Assert.Contains("\"age\": 0", json);
        Assert.Contains("\"token\": null", json);
    }

    private static string?[] With(string column, string value)
    {
        var row = Row();
        row[Array.IndexOf(s_columns, column)] = value;
        return row;
    }

    public class Query
    {
        public IExecutable<Animal> GetAnimals(IResolverContext context) => context.AthenaQuery<Animal>("animals");
    }

    public enum Kind
    {
        Unknown,
        Cat
    }

    public class Animal
    {
        public string Id { get; set; } = string.Empty;

        public int Age { get; set; }

        public string Name { get; set; } = "unknown";

        public Kind Kind { get; set; }

        public Guid? Token { get; set; }

        public DateTimeOffset? Seen { get; set; }

        public List<Line>? Lines { get; set; }

        public string? Note { get; set; }
    }

    public class Line
    {
        public int Qty { get; set; }
    }

    public class Tagged
    {
        public string Id { get; set; } = string.Empty;

        [AthenaColumn(NullHandling = AthenaNullHandling.UseDefault)]
        public List<string> Tags { get; set; } = [];

        [AthenaColumn(NullHandling = AthenaNullHandling.Error)]
        public string Strict { get; set; } = string.Empty;
    }

    public class Loose
    {
        public string Id { get; set; } = string.Empty;

        [AthenaColumn("loose", InvalidValueHandling = AthenaInvalidValueHandling.UseNull)]
        public int? LooseValue { get; set; }

        public int? Level { get; set; }
    }
}
