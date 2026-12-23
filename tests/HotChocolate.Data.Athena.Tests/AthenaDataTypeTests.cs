namespace HotChocolate.Data.Athena.Tests;

// HC-10: the types of the columns as the catalog and the engine write them
public class AthenaDataTypeTests
{
    [Theory]
    [InlineData("boolean", AthenaTypeKind.Boolean)]
    [InlineData("tinyint", AthenaTypeKind.TinyInt)]
    [InlineData("smallint", AthenaTypeKind.SmallInt)]
    [InlineData("int", AthenaTypeKind.Integer)]
    [InlineData("integer", AthenaTypeKind.Integer)]
    [InlineData("bigint", AthenaTypeKind.BigInt)]
    [InlineData("float", AthenaTypeKind.Real)]
    [InlineData("real", AthenaTypeKind.Real)]
    [InlineData("double", AthenaTypeKind.Double)]
    [InlineData("double precision", AthenaTypeKind.Double)]
    [InlineData("string", AthenaTypeKind.Varchar)]
    [InlineData("varchar", AthenaTypeKind.Varchar)]
    [InlineData("binary", AthenaTypeKind.Binary)]
    [InlineData("varbinary", AthenaTypeKind.Binary)]
    [InlineData("date", AthenaTypeKind.Date)]
    [InlineData("time", AthenaTypeKind.Time)]
    [InlineData("time(3)", AthenaTypeKind.Time)]
    [InlineData("timestamp", AthenaTypeKind.Timestamp)]
    [InlineData("timestamp(3)", AthenaTypeKind.Timestamp)]
    [InlineData("timestamp without time zone", AthenaTypeKind.Timestamp)]
    [InlineData("timestamp with time zone", AthenaTypeKind.TimestampWithTimeZone)]
    [InlineData("timestamp(6) with time zone", AthenaTypeKind.TimestampWithTimeZone)]
    [InlineData("json", AthenaTypeKind.Json)]
    [InlineData("uuid", AthenaTypeKind.Uuid)]
    // TYPE-12: the interval that counts in days to milliseconds is a TimeSpan
    [InlineData("interval day to second", AthenaTypeKind.IntervalDayToSecond)]
    [InlineData("INTERVAL  DAY  TO  SECOND", AthenaTypeKind.IntervalDayToSecond)]
    [InlineData("BIGINT", AthenaTypeKind.BigInt)]
    [InlineData("  bigint  ", AthenaTypeKind.BigInt)]
    public void A_simple_type_is_read_by_its_name_in_either_way_of_writing(string text, AthenaTypeKind kind)
    {
        Assert.Equal(kind, AthenaDataType.Parse(text).Kind);
    }

    [Theory]
    [InlineData("decimal", 10, 0)]
    [InlineData("decimal(18)", 18, 0)]
    [InlineData("decimal(10,2)", 10, 2)]
    [InlineData("decimal(38, 10)", 38, 10)]
    [InlineData("numeric(5,1)", 5, 1)]
    public void A_decimal_has_a_precision_and_a_scale(string text, int precision, int scale)
    {
        var type = AthenaDataType.Parse(text);

        Assert.Equal(AthenaTypeKind.Decimal, type.Kind);
        Assert.Equal(precision, type.Precision);
        Assert.Equal(scale, type.Scale);
    }

    [Fact]
    public void A_text_has_a_length_when_it_says_so()
    {
        Assert.Equal(3, AthenaDataType.Parse("char(3)").Length);
        Assert.Equal(1, AthenaDataType.Parse("char").Length);
        Assert.Equal(AthenaTypeKind.Char, AthenaDataType.Parse("char(3)").Kind);
        Assert.Equal(20, AthenaDataType.Parse("varchar(20)").Length);
        Assert.Null(AthenaDataType.Parse("varchar").Length);
        Assert.Null(AthenaDataType.Parse("string").Length);
    }

    [Theory]
    [InlineData("array<string>")]
    [InlineData("array(varchar)")]
    [InlineData("ARRAY < STRING >")]
    public void An_array_has_an_element_in_either_way_of_writing(string text)
    {
        var type = AthenaDataType.Parse(text);

        Assert.Equal(AthenaTypeKind.Array, type.Kind);
        Assert.Equal(AthenaTypeKind.Varchar, type.Element!.Kind);
    }

    [Theory]
    [InlineData("map<string,bigint>")]
    [InlineData("map(varchar, bigint)")]
    public void A_map_has_a_key_and_a_value_in_either_way_of_writing(string text)
    {
        var type = AthenaDataType.Parse(text);

        Assert.Equal(AthenaTypeKind.Map, type.Kind);
        Assert.Equal(AthenaTypeKind.Varchar, type.Key!.Kind);
        Assert.Equal(AthenaTypeKind.BigInt, type.Value!.Kind);
    }

    [Theory]
    [InlineData("struct<city:string,zip:int>")]
    [InlineData("row(city varchar, zip integer)")]
    [InlineData("struct<city : string, zip : int>")]
    [InlineData("row(\"city\" varchar, \"zip\" integer)")]
    [InlineData("struct<`city`:string,`zip`:int>")]
    public void A_row_has_named_fields_in_either_way_of_writing(string text)
    {
        var type = AthenaDataType.Parse(text);

        Assert.Equal(AthenaTypeKind.Row, type.Kind);
        Assert.Equal(["city", "zip"], type.Fields.Select(f => f.Name));
        Assert.Equal([AthenaTypeKind.Varchar, AthenaTypeKind.Integer], type.Fields.Select(f => f.Type.Kind));
    }

    [Fact]
    public void A_row_without_names_has_fields_without_names()
    {
        var type = AthenaDataType.Parse("row(double, double)");

        Assert.Equal([null, null], type.Fields.Select(f => f.Name));
        Assert.Equal([AthenaTypeKind.Double, AthenaTypeKind.Double], type.Fields.Select(f => f.Type.Kind));
    }

    [Theory]
    [InlineData("row(timestamp with time zone)", AthenaTypeKind.TimestampWithTimeZone)]
    [InlineData("row(double precision)", AthenaTypeKind.Double)]
    [InlineData("row(decimal(10, 2))", AthenaTypeKind.Decimal)]
    [InlineData("row(array(integer))", AthenaTypeKind.Array)]
    [InlineData("row(map(varchar, integer))", AthenaTypeKind.Map)]
    public void A_field_that_is_a_type_with_more_than_a_word_is_not_taken_for_a_name(string text, AthenaTypeKind kind)
    {
        var field = Assert.Single(AthenaDataType.Parse(text).Fields);

        Assert.Null(field.Name);
        Assert.Equal(kind, field.Type.Kind);
    }

    [Fact]
    public void A_field_may_be_named_as_a_type()
    {
        var type = AthenaDataType.Parse("row(time time, date timestamp with time zone, array array(integer))");

        Assert.Equal(["time", "date", "array"], type.Fields.Select(f => f.Name));
        Assert.Equal([AthenaTypeKind.Time, AthenaTypeKind.TimestampWithTimeZone, AthenaTypeKind.Array], type.Fields.Select(f => f.Type.Kind));
    }

    [Fact]
    public void Types_nest()
    {
        var type = AthenaDataType.Parse("array<struct<sku:string,tags:array<string>,attrs:map<string,array<int>>>>");

        var row = type.Element!;
        Assert.Equal(AthenaTypeKind.Row, row.Kind);
        Assert.Equal(["sku", "tags", "attrs"], row.Fields.Select(f => f.Name));
        Assert.Equal(AthenaTypeKind.Array, row.Fields[2].Type.Value!.Kind);
    }

    [Theory]
    [InlineData("bigint", "bigint")]
    [InlineData("int", "integer")]
    [InlineData("string", "varchar")]
    [InlineData("varchar(10)", "varchar(10)")]
    [InlineData("decimal(10,2)", "decimal(10, 2)")]
    [InlineData("float", "real")]
    [InlineData("binary", "varbinary")]
    [InlineData("timestamp(3) with time zone", "timestamp with time zone")]
    [InlineData("array<string>", "array(varchar)")]
    [InlineData("map<string,int>", "map(varchar, integer)")]
    [InlineData("struct<a:int,b:array<string>>", "row(a integer, b array(varchar))")]
    [InlineData("row(double, double)", "row(double, double)")]
    public void A_type_is_written_as_the_engine_writes_it_and_read_again_as_itself(string text, string written)
    {
        var type = AthenaDataType.Parse(text);

        Assert.Equal(written, type.ToString());
        Assert.Equal(type, AthenaDataType.Parse(written));
        Assert.Equal(type.GetHashCode(), AthenaDataType.Parse(written).GetHashCode());
    }

    [Fact]
    public void Types_that_differ_are_not_equal()
    {
        Assert.NotEqual(AthenaDataType.Parse("decimal(10,2)"), AthenaDataType.Parse("decimal(10,3)"));
        Assert.NotEqual(AthenaDataType.Parse("array<int>"), AthenaDataType.Parse("array<bigint>"));
        Assert.NotEqual(AthenaDataType.Parse("struct<a:int>"), AthenaDataType.Parse("struct<b:int>"));
        Assert.False(AthenaDataType.Parse("int").Equals(null));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    // TYPE-12: the interval of months has no length of a TimeSpan, and the others are not intervals of the engine
    [InlineData("interval year to month")]
    [InlineData("interval")]
    [InlineData("interval day")]
    [InlineData("interval day to hour")]
    [InlineData("interval hour to second")]
    [InlineData("interval day to second extra")]
    [InlineData("array<interval year to month>")]
    [InlineData("row(a interval year to month)")]
    [InlineData("row(interval year to month)")]
    [InlineData("hyperloglog")]
    [InlineData("array<")]
    [InlineData("array<string")]
    [InlineData("array<string>>")]
    [InlineData("array<string> extra")]
    [InlineData("map<string>")]
    [InlineData("decimal(a)")]
    [InlineData("decimal(10,2,3)")]
    [InlineData("decimal(40,2)")]
    [InlineData("decimal(5,6)")]
    [InlineData("varchar(0)")]
    [InlineData("char(1,2)")]
    [InlineData("struct<>")]
    [InlineData("struct<a:int,int>")]
    [InlineData("row(a int, a int)")]
    [InlineData("row(int, a int)")]
    [InlineData("bigint$")]
    [InlineData("\"unclosed")]
    public void A_text_that_is_no_type_of_the_library_is_refused(string text)
    {
        Assert.Throws<FormatException>(() => AthenaDataType.Parse(text));
        Assert.False(AthenaDataType.TryParse(text, out var type));
        Assert.Null(type);
    }

    [Fact]
    public void A_missing_text_is_not_a_type()
    {
        Assert.False(AthenaDataType.TryParse(null, out _));
        Assert.Throws<ArgumentNullException>(() => AthenaDataType.Parse(null!));
    }

    [Fact]
    public void The_messages_name_the_text_and_the_reason()
    {
        var ex = Assert.Throws<FormatException>(() => AthenaDataType.Parse("interval year to month"));

        Assert.Contains("`interval year to month`", ex.Message);
        Assert.Contains("months", ex.Message);
        Assert.Contains("only `interval day to second` is read", ex.Message);

        // A field without a name says the same, and a field named after the word does not hide the type.
        var unnamed = Assert.Throws<FormatException>(() => AthenaDataType.Parse("row(interval year to month)"));

        Assert.Contains("months", unnamed.Message);
        Assert.Contains("months", Assert.Throws<FormatException>(() => AthenaDataType.Parse("row(a interval year to month)")).Message);
        Assert.Contains("months", Assert.Throws<FormatException>(() => AthenaDataType.Parse("array<interval year to month>")).Message);
    }

    // TYPE-12
    [Fact]
    public void An_interval_is_written_as_the_engine_writes_it_and_nests_like_any_type()
    {
        Assert.Equal("interval day to second", AthenaDataType.Parse("interval day to second").ToString());
        Assert.Equal(AthenaDataType.Parse("interval day to second"), AthenaDataType.Of(AthenaTypeKind.IntervalDayToSecond));
        Assert.Equal("array(interval day to second)", AthenaDataType.Parse("array<interval day to second>").ToString());
        Assert.Equal("map(varchar, interval day to second)", AthenaDataType.Parse("map(varchar, interval day to second)").ToString());

        // A field may be named as the word the interval begins with.
        var row = AthenaDataType.Parse("row(span interval day to second, \"day\" interval day to second, interval interval day to second)");

        Assert.Equal(["span", "day", "interval"], row.Fields.Select(f => f.Name));
        Assert.All(row.Fields, f => Assert.Equal(AthenaTypeKind.IntervalDayToSecond, f.Type.Kind));

        var hive = AthenaDataType.Parse("struct<span:interval day to second>");

        Assert.Equal("span", hive.Fields[0].Name);
        Assert.Equal(AthenaTypeKind.IntervalDayToSecond, hive.Fields[0].Type.Kind);
    }

    [Fact]
    public void A_row_without_names_may_hold_an_interval()
    {
        var type = AthenaDataType.Parse("row(interval day to second, double)");

        Assert.Equal([null, null], type.Fields.Select(f => f.Name));
        Assert.Equal([AthenaTypeKind.IntervalDayToSecond, AthenaTypeKind.Double], type.Fields.Select(f => f.Type.Kind));
    }

    [Fact]
    public void Types_are_made_in_code_with_the_same_rules()
    {
        Assert.Equal(AthenaDataType.Parse("decimal(12,3)"), AthenaDataType.Decimal(12, 3));
        Assert.Equal(AthenaDataType.Parse("char(4)"), AthenaDataType.Char(4));
        Assert.Equal(AthenaDataType.Parse("array<varchar(5)>"), AthenaDataType.ArrayOf(AthenaDataType.Varchar(5)));
        Assert.Equal(
            AthenaDataType.Parse("map<string,bigint>"),
            AthenaDataType.MapOf(AthenaDataType.Of(AthenaTypeKind.Varchar), AthenaDataType.Of(AthenaTypeKind.BigInt)));

        Assert.Throws<ArgumentException>(() => AthenaDataType.Of(AthenaTypeKind.Decimal));
        Assert.Throws<ArgumentException>(() => AthenaDataType.Of(AthenaTypeKind.Array));
        Assert.Throws<ArgumentOutOfRangeException>(() => AthenaDataType.Decimal(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => AthenaDataType.Decimal(5, 6));
        Assert.Throws<ArgumentOutOfRangeException>(() => AthenaDataType.Char(0));
        Assert.Throws<ArgumentException>(() => AthenaDataType.RowOf([]));
        Assert.Throws<ArgumentException>(() => AthenaDataType.RowOf(
            [new AthenaRowField("a", AthenaDataType.Of(AthenaTypeKind.Integer)), new AthenaRowField(null, AthenaDataType.Of(AthenaTypeKind.Integer))]));
        Assert.Throws<ArgumentNullException>(() => AthenaDataType.ArrayOf(null!));
    }
}
