using System.Text.Json;
using System.Text.RegularExpressions;
using HotChocolate.Execution;
using HotChocolate.Language;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Tests;

// GQL-21
public class ScalarSpecificationTests
{
    private const string BigIntDescription =
        "A signed 64-bit integer (`bigint` of Athena: from -9223372036854775808 to 9223372036854775807), written as a decimal string, for example `\\\"9007199254740993\\\"`, " +
        "so that a client that reads JSON numbers as doubles (JavaScript) does not lose digits above 2^53. " +
        "As input a string of digits with an optional sign (`-5`, `+5`) or an integer number is accepted; " +
        "a fraction, an exponent, spaces, a hexadecimal number and a value outside the 64-bit range are refused.";

    private const string BigDecimalDescription =
        "An exact decimal number of any length, for example `12345678901234567890.12` or `-0.50`, written as a plain decimal string without an exponent and with its scale kept (`1.50` stays `1.50`), " +
        "so that no digit is lost: `decimal(38, s)` of Athena has more digits than a double or a .NET `decimal`; the scalar itself does not limit the number of digits. " +
        "As input a string or a number is accepted, in the numeric string syntax of the General Decimal Arithmetic Specification: " +
        "an optional sign, digits with an optional point and an optional exponent (`1.5E3` is `1500`; the exponent is at most 1000 in absolute value). " +
        "`NaN`, `Infinity`, spaces, group separators, a hexadecimal number and a text that is not a number are refused.";

    private const string LocalDateTimeDescription =
        "A date and a time of day on the wall clock, without a time zone and without an offset: `2024-01-15T10:30:00.123`. " +
        "The form is `full-date`, `T` and `partial-time` of RFC 3339 (section 5.6), that is the `date-time` of that RFC without its `time-offset`. " +
        "The value is not converted and is not UTC. " +
        "As output the seconds are always written and the fraction only when it is not zero (up to 7 digits); " +
        "as input the seconds may be left out (`2024-01-15T10:30`), which RFC 3339 does not allow, and the fraction has up to 7 digits. " +
        "A value with `Z` or an offset, a date alone, a time alone, a space or a lower-case `t` instead of `T`, a leap second (`:60`) and a fraction of more than 7 digits are refused.";

    private const string IpAddressDescription =
        "An IPv4 address in dotted decimals or an IPv6 address, written as a string: \"192.168.0.1\", \"2001:db8::1\". " +
        "A scope, a prefix, brackets and leading zeros are not accepted.";

    private const string BigDecimalUrl = "https://speleotrove.com/decimal/daconvs.html#refnumsyn";

    private const string LocalDateTimeUrl = "https://www.rfc-editor.org/rfc/rfc3339#section-5.6";

    // ---- the schema

    [Fact]
    public async Task The_scalars_of_the_library_are_printed_with_their_descriptions_and_specifications()
    {
        var sdl = (await CreateExecutorAsync()).Schema.ToString();

        Assert.Equal($"\"{BigIntDescription}\" scalar BigInt", ScalarBlock(sdl, "BigInt"));
        Assert.Equal($"\"{BigDecimalDescription}\" scalar BigDecimal @specifiedBy(url: \"{BigDecimalUrl}\")", ScalarBlock(sdl, "BigDecimal"));
        Assert.Equal($"\"{LocalDateTimeDescription}\" scalar LocalDateTime @specifiedBy(url: \"{LocalDateTimeUrl}\")", ScalarBlock(sdl, "LocalDateTime"));

        // No document describes the form the engine takes, so there is no @specifiedBy (TYPE-13).
        Assert.Equal($"\"{IpAddressDescription.Replace("\"", "\\\"")}\" scalar IpAddress", ScalarBlock(sdl, "IpAddress"));
    }

    [Fact]
    public async Task The_scalars_of_Hot_Chocolate_keep_their_own_descriptions_and_specifications()
    {
        var executor = await CreateExecutorAsync();
        var sdl = executor.Schema.ToString();

        Assert.Equal(
            "\"The `DateTime` scalar type represents a date and time with time zone offset information.\" scalar DateTime @specifiedBy(url: \"https://scalars.graphql.org/chillicream/date-time.html\")",
            ScalarBlock(sdl, "DateTime"));
        Assert.Equal(
            "\"The `Long` scalar type represents a signed 64-bit integer.\" scalar Long @specifiedBy(url: \"https://scalars.graphql.org/chillicream/long.html\")",
            ScalarBlock(sdl, "Long"));
        Assert.Equal(
            "\"The `Decimal` scalar type represents a decimal floating-point number with high precision.\" scalar Decimal @specifiedBy(url: \"https://scalars.graphql.org/chillicream/decimal.html\")",
            ScalarBlock(sdl, "Decimal"));

        var others = executor.Schema.Types.OfType<ScalarType>()
            .Where(t => t.GetType().Assembly != typeof(AthenaBigIntType).Assembly && t.Name is not ("String" or "Int" or "Float" or "Boolean" or "ID"))
            .ToList();

        Assert.NotEmpty(others);
        Assert.All(others, t => Assert.StartsWith("https://scalars.graphql.org/chillicream/", t.SpecifiedBy));
    }

    [Fact]
    public async Task A_client_reads_the_specification_of_a_scalar_in_introspection()
    {
        var executor = await CreateExecutorAsync();

        var json = (await executor.ExecuteAsync(
            OperationRequestBuilder.New()
                .SetDocument("""{ a: __type(name: "BigInt") { description specifiedByURL } b: __type(name: "BigDecimal") { description specifiedByURL } c: __type(name: "LocalDateTime") { description specifiedByURL } }""")
                .AllowIntrospection()
                .Build())).ToJson();
        Assert.True(JsonDocument.Parse(json).RootElement.TryGetProperty("data", out var data), json);

        Assert.Equal(BigIntDescription.Replace("\\\"", "\""), data.GetProperty("a").GetProperty("description").GetString());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("a").GetProperty("specifiedByURL").ValueKind);
        Assert.Equal(BigDecimalDescription, data.GetProperty("b").GetProperty("description").GetString());
        Assert.Equal(BigDecimalUrl, data.GetProperty("b").GetProperty("specifiedByURL").GetString());
        Assert.Equal(LocalDateTimeDescription, data.GetProperty("c").GetProperty("description").GetString());
        Assert.Equal(LocalDateTimeUrl, data.GetProperty("c").GetProperty("specifiedByURL").GetString());
    }

    [Fact]
    public void Every_scalar_of_the_library_is_one_of_those_the_schema_test_prints()
    {
        var scalars = typeof(AthenaBigIntType).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(ScalarType).IsAssignableFrom(t))
            .Select(t => (ScalarType)Activator.CreateInstance(t)!)
            .ToList();

        // A new scalar has to be added to the tests above, with a description and, where a document specifies it, @specifiedBy.
        Assert.Equal(new[] { "BigDecimal", "BigInt", "IpAddress", "LocalDateTime" }, scalars.Select(s => s.Name).Order().ToArray());
        Assert.All(scalars, s => Assert.False(string.IsNullOrWhiteSpace(s.Description), s.Name));
        Assert.Equal(new[] { "BigInt", "IpAddress" }, scalars.Where(s => s.SpecifiedBy is null).Select(s => s.Name).Order().ToArray());
        Assert.All(
            scalars.Where(s => s.SpecifiedBy is not null),
            s => Assert.True(Uri.TryCreate(s.SpecifiedBy, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps, s.Name));
    }

    // ---- BigInt: what the description says

    [Theory]
    [InlineData("\"0\"", 0L)]
    [InlineData("\"-5\"", -5L)]
    [InlineData("\"+5\"", 5L)]
    [InlineData("\"-9223372036854775808\"", long.MinValue)]
    [InlineData("\"9223372036854775807\"", long.MaxValue)]
    [InlineData("5", 5L)]
    [InlineData("-5", -5L)]
    public void BigInt_reads_a_string_of_digits_with_an_optional_sign_and_an_integer_number(string literal, long expected)
    {
        var type = new AthenaBigIntType();

        Assert.Equal(expected, type.CoerceInputLiteral(Utf8GraphQLParser.Syntax.ParseValueLiteral(literal)));
        Assert.Equal(expected, type.CoerceInputValue(JsonDocument.Parse(literal).RootElement, null!));
    }

    [Theory]
    [InlineData("\"1.5\"")]
    [InlineData("\"1e2\"")]
    [InlineData("\" 5\"")]
    [InlineData("\"5 \"")]
    [InlineData("\"0x10\"")]
    [InlineData("\"1_000\"")]
    [InlineData("\"\"")]
    [InlineData("\"-\"")]
    [InlineData("\"9223372036854775808\"")]
    [InlineData("\"-9223372036854775809\"")]
    [InlineData("true")]
    public void BigInt_refuses_what_the_description_says_it_refuses(string literal)
    {
        var type = new AthenaBigIntType();

        Assert.Throws<LeafCoercionException>(() => type.CoerceInputLiteral(Utf8GraphQLParser.Syntax.ParseValueLiteral(literal)));
        Assert.Throws<LeafCoercionException>(() => type.CoerceInputValue(JsonDocument.Parse(literal).RootElement, null!));
    }

    [Theory]
    [InlineData("1.5")]
    [InlineData("1.0")]
    [InlineData("1e2")]
    [InlineData("9223372036854775808")]
    public void BigInt_refuses_a_number_with_a_fraction_an_exponent_or_beyond_64_bits(string number)
    {
        var type = new AthenaBigIntType();

        Assert.Throws<LeafCoercionException>(() => type.CoerceInputValue(JsonDocument.Parse(number).RootElement, null!));
    }

    [Theory]
    [InlineData("1.5")]
    [InlineData("1e2")]
    public void BigInt_refuses_a_float_literal(string literal)
        => Assert.Throws<LeafCoercionException>(() => new AthenaBigIntType().CoerceInputLiteral(Utf8GraphQLParser.Syntax.ParseValueLiteral(literal)));

    [Theory]
    [InlineData(9007199254740993L, "9007199254740993")]
    [InlineData(-5L, "-5")]
    [InlineData(0L, "0")]
    [InlineData(long.MinValue, "-9223372036854775808")]
    public void BigInt_writes_a_decimal_string_without_a_plus_or_leading_zeros(long value, string expected)
        => Assert.Equal(expected, ((StringValueNode)new AthenaBigIntType().ValueToLiteral(value)).Value);

    // ---- BigDecimal: what the description says

    [Theory]
    [InlineData("1", "1")]
    [InlineData("+1.5", "1.5")]
    [InlineData("-0.50", "-0.50")]
    [InlineData(".5", "0.5")]
    [InlineData("1.50", "1.50")]
    [InlineData("1.5E3", "1500")]
    [InlineData("1E+3", "1000")]
    [InlineData("125e-4", "0.0125")]
    [InlineData("12345678901234567890123456789012345678901234567890.12", "12345678901234567890123456789012345678901234567890.12")]
    public void BigDecimal_reads_the_numeric_string_syntax_and_writes_it_plain_with_the_scale(string text, string expected)
    {
        var type = new AthenaDecimalType();

        Assert.Equal(expected, ((AthenaDecimal)type.CoerceInputLiteral(new StringValueNode(text))).ToString());
        Assert.Equal(expected, ((StringValueNode)type.ValueToLiteral(AthenaDecimal.Parse(text))).Value);
    }

    [Theory]
    [InlineData("1", "1")]
    [InlineData("-1.5", "-1.5")]
    [InlineData("1e3", "1000")]
    [InlineData("1.5E-3", "0.0015")]
    [InlineData("12345678901234567890.12", "12345678901234567890.12")]
    public void BigDecimal_reads_a_json_number_too(string number, string expected)
        => Assert.Equal(expected, ((AthenaDecimal)new AthenaDecimalType().CoerceInputValue(JsonDocument.Parse(number).RootElement, null!)).ToString());

    [Theory]
    [InlineData("5", "5")]
    [InlineData("1.5", "1.5")]
    [InlineData("1e3", "1000")]
    public void BigDecimal_reads_an_int_and_a_float_literal(string literal, string expected)
        => Assert.Equal(expected, ((AthenaDecimal)new AthenaDecimalType().CoerceInputLiteral(Utf8GraphQLParser.Syntax.ParseValueLiteral(literal))).ToString());

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Inf")]
    [InlineData(" 1")]
    [InlineData("1 ")]
    [InlineData("1,5")]
    [InlineData("1_000")]
    [InlineData("1 000")]
    [InlineData("0x10")]
    [InlineData("1e1001")]
    [InlineData("1e")]
    [InlineData("1.2.3")]
    [InlineData("--1")]
    [InlineData("-")]
    [InlineData(".")]
    [InlineData("")]
    [InlineData("abc")]
    public void BigDecimal_refuses_what_the_description_says_it_refuses(string text)
    {
        var type = new AthenaDecimalType();

        Assert.Throws<LeafCoercionException>(() => type.CoerceInputLiteral(new StringValueNode(text)));
        Assert.Throws<LeafCoercionException>(() => type.CoerceInputValue(JsonDocument.Parse($"\"{text}\"").RootElement, null!));
    }

    [Theory]
    [InlineData("true")]
    [InlineData("null")]
    [InlineData("[1]")]
    public void BigDecimal_refuses_what_is_neither_a_string_nor_a_number(string json)
        => Assert.Throws<LeafCoercionException>(() => new AthenaDecimalType().CoerceInputValue(JsonDocument.Parse(json).RootElement, null!));

    [Fact]
    public void BigDecimal_reads_an_exponent_of_1000_and_refuses_one_of_1001()
    {
        var type = new AthenaDecimalType();

        Assert.Equal("1" + new string('0', 1000), ((AthenaDecimal)type.CoerceInputLiteral(new StringValueNode("1e1000"))).ToString());
        Assert.Equal("0." + new string('0', 999) + "1", ((AthenaDecimal)type.CoerceInputLiteral(new StringValueNode("1e-1000"))).ToString());
        Assert.Throws<LeafCoercionException>(() => type.CoerceInputLiteral(new StringValueNode("1e1001")));
        Assert.Throws<LeafCoercionException>(() => type.CoerceInputLiteral(new StringValueNode("1e-1001")));
    }

    // ---- LocalDateTime: what the description says

    [Theory]
    [InlineData("2024-01-15T10:30:00", "2024-01-15T10:30:00")]
    [InlineData("2024-01-15T10:30:00.5", "2024-01-15T10:30:00.5")]
    [InlineData("2024-01-15T10:30:00.1234567", "2024-01-15T10:30:00.1234567")]
    [InlineData("2024-01-15T10:30:00.1200000", "2024-01-15T10:30:00.12")]
    [InlineData("2024-01-15T10:30", "2024-01-15T10:30:00")]
    [InlineData("0001-01-01T00:00:00", "0001-01-01T00:00:00")]
    [InlineData("9999-12-31T23:59:59.9999999", "9999-12-31T23:59:59.9999999")]
    public void LocalDateTime_reads_the_form_of_RFC_3339_without_an_offset_and_writes_the_seconds_always(string text, string expected)
    {
        var type = new AthenaLocalDateTimeType();
        var value = (DateTime)type.CoerceInputLiteral(new StringValueNode(text));

        Assert.Equal(DateTimeKind.Unspecified, value.Kind);
        Assert.Equal(expected, ((StringValueNode)type.ValueToLiteral(value)).Value);
        Assert.Equal(value, type.CoerceInputValue(JsonDocument.Parse($"\"{text}\"").RootElement, null!));
    }

    [Theory]
    [InlineData("2024-01-15T10:30:00Z")]
    [InlineData("2024-01-15T10:30:00.5Z")]
    [InlineData("2024-01-15T10:30:00+02:00")]
    [InlineData("2024-01-15T10:30:00-02:00")]
    [InlineData("2024-01-15")]
    [InlineData("10:30:00")]
    [InlineData("2024-01-15 10:30:00")]
    [InlineData("2024-01-15t10:30:00")]
    [InlineData("2024-01-15T10:30:60")]
    [InlineData("2024-01-15T24:00:00")]
    [InlineData("2024-02-30T10:30:00")]
    [InlineData("2024-01-15T10:30:00.12345678")]
    [InlineData("2024-01-15T10:30:00,5")]
    [InlineData(" 2024-01-15T10:30:00")]
    [InlineData("2024-1-5T1:3:0")]
    [InlineData("noon")]
    public void LocalDateTime_refuses_what_the_description_says_it_refuses(string text)
    {
        var type = new AthenaLocalDateTimeType();

        Assert.Throws<LeafCoercionException>(() => type.CoerceInputLiteral(new StringValueNode(text)));
        Assert.Throws<LeafCoercionException>(() => type.CoerceInputValue(JsonDocument.Parse($"\"{text}\"").RootElement, null!));
    }

    [Fact]
    public void LocalDateTime_does_not_convert_a_value_whatever_its_kind()
    {
        var type = new AthenaLocalDateTimeType();
        var at = new DateTime(2024, 1, 15, 10, 30, 0);

        foreach (var kind in new[] { DateTimeKind.Utc, DateTimeKind.Local, DateTimeKind.Unspecified })
        {
            Assert.Equal("2024-01-15T10:30:00", ((StringValueNode)type.ValueToLiteral(DateTime.SpecifyKind(at, kind))).Value);
        }
    }

    [Fact]
    public void LocalDateTime_reads_a_point_without_digits_as_no_fraction_which_is_a_leniency_of_the_parser()
        => Assert.Equal(
            new DateTime(2024, 1, 15, 10, 30, 0),
            new AthenaLocalDateTimeType().CoerceInputLiteral(new StringValueNode("2024-01-15T10:30:00.")));

    // ---- support

    // The definition of a scalar as the printer writes it (the description, `scalar X`, `@specifiedBy`), on one line.
    private static string ScalarBlock(string sdl, string name)
    {
        var block = sdl.Replace("\r\n", "\n").Split("\n\n")
            .Single(b => Regex.IsMatch(b, $@"(^|\n)scalar {name}(\s|$)"));

        return Regex.Replace(Regex.Replace(Regex.Replace(block.Trim(), @"\s+", " "), @"\(\s+", "("), @"\s+\)", ")");
    }

    private static Task<IRequestExecutor> CreateExecutorAsync()
        => TestGateway.BuildAsync(
            new ServiceCollection()
                .AddSingleton<IAthenaQueryRunner>(new FakeRunner())
                .AddAthenaGateway(o => o.RequirePartitionFilter = false)
                .AddGraphQLServer()
                .AddQueryType<Query>()
                .ModifyCostOptions(o => o.EnforceCostLimits = false)
                .AddAthenaFiltering()
                .AddSorting()
                .AddAthenaLongAsString()
                .AddAthenaLocalDateTime());

    public class Query
    {
        [UseFiltering]
        [UseSorting]
        public IExecutable<Row> GetRows(IResolverContext context) => context.AthenaQuery<Row>("rows");
    }

    public class Row
    {
        public string Id { get; set; } = string.Empty;

        public long Big { get; set; }

        public AthenaDecimal Money { get; set; }

        public decimal Small { get; set; }

        public DateTime Local { get; set; }

        public DateTimeOffset Moment { get; set; }

        public DateOnly Day { get; set; }

        public TimeOnly Clock { get; set; }

        public Guid Uid { get; set; }

        public TimeSpan Span { get; set; }

        public Uri? Link { get; set; }

        public System.Net.IPAddress? Address { get; set; }
    }
}
