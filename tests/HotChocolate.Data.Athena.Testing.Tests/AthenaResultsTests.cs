using System.Runtime.Serialization;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Testing;

namespace HotChocolate.Data.Athena.Testing.Tests;

// The results the tests write: the text of the values is the text Athena returns, and the mapper of the library reads it back.
public class AthenaResultsTests
{
    [Fact]
    public void Rows_are_written_as_the_text_athena_returns()
    {
        var result = AthenaResults.Of(
            ["s", "i", "l", "b", "d", "f", "n"],
            ["x", 7, 8_000_000_000L, true, 1.5m, 2.5, null]);

        Assert.Equal(["s", "i", "l", "b", "d", "f", "n"], result.Columns);
        Assert.Equal<string?>(["x", "7", "8000000000", "true", "1.5", "2.5", null], result.Rows.Single());
    }

    [Fact]
    public void Dates_moments_and_ids_are_written_the_way_athena_prints_them()
    {
        var result = AthenaResults.Of(
            ["day", "at", "tz", "time", "id"],
            [
                new DateOnly(2024, 1, 15),
                new DateTime(2024, 1, 15, 10, 30, 0, DateTimeKind.Utc),
                new DateTimeOffset(2024, 1, 15, 10, 30, 0, TimeSpan.FromHours(2)),
                new TimeOnly(10, 30, 15),
                Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e")
            ]);

        Assert.Equal<string?>(
            ["2024-01-15", "2024-01-15 10:30:00.000", "2024-01-15 10:30:00.000 +02:00", "10:30:15.000", "0f8fad5b-d9cb-469f-a165-70867728950e"],
            result.Rows.Single());
    }

    [Fact]
    public void A_local_time_is_written_as_the_moment_in_utc()
    {
        var local = new DateTime(2024, 1, 15, 10, 30, 0, DateTimeKind.Local);

        var text = (string)AthenaResults.Of(["at"], [local]).Rows.Single()[0]!;

        Assert.Equal(local.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture), text);
    }

    [Fact]
    public void Time_finer_than_a_millisecond_is_not_lost()
    {
        var stamp = new DateTime(2024, 1, 15, 10, 30, 0, DateTimeKind.Utc).AddTicks(1234567);
        var clock = new TimeOnly(10, 30, 15).Add(TimeSpan.FromTicks(1234567));
        var result = AthenaResults.Of(["stamp", "clock"], [stamp, clock]);

        Assert.Equal("2024-01-15 10:30:00.1234567", result.Rows.Single()[0]);
        Assert.Equal("10:30:15.1234567", result.Rows.Single()[1]);
    }

    [Fact]
    public void A_negative_offset_is_written_with_its_sign()
    {
        var result = AthenaResults.Of(["tz"], [new DateTimeOffset(2024, 1, 15, 10, 30, 0, TimeSpan.FromHours(-5))]);

        Assert.Equal("2024-01-15 10:30:00.000 -05:00", result.Rows.Single()[0]);
    }

    [Fact]
    public void A_value_with_no_text_is_refused()
    {
        var exception = Assert.Throws<ArgumentException>(() => AthenaResults.Of(["x"], [new object()]));

        Assert.Contains("Object", exception.Message);
    }

    [Fact]
    public void The_arguments_of_a_result_are_checked()
    {
        Assert.Throws<ArgumentNullException>(() => AthenaResults.Of(null!, []));
        Assert.Throws<ArgumentNullException>(() => AthenaResults.Of(["a"], null!));
        Assert.Throws<ArgumentNullException>(() => AthenaResults.Of(["a"], (object?[])null!));
        Assert.Throws<ArgumentNullException>(() => AthenaResults.WithScannedBytes(null!, 1));
    }

    [Fact]
    public void A_moment_in_utc_has_the_zone_utc()
    {
        var result = AthenaResults.Of(["tz"], [new DateTimeOffset(2024, 1, 15, 10, 30, 0, TimeSpan.Zero)]);

        Assert.Equal("2024-01-15 10:30:00.000 UTC", result.Rows.Single()[0]);
    }

    [Fact]
    public void Numbers_are_written_without_the_culture_of_the_machine()
    {
        var previous = Thread.CurrentThread.CurrentCulture;

        try
        {
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("uk-UA");

            var result = AthenaResults.Of(["f", "d", "nan", "inf", "ninf"], [1.5, 2.25m, double.NaN, double.PositiveInfinity, double.NegativeInfinity]);

            Assert.Equal<string?>(["1.5", "2.25", "NaN", "Infinity", "-Infinity"], result.Rows.Single());
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Binary_values_are_written_as_hex_bytes_with_spaces()
    {
        Assert.Equal("01 ab ff", AthenaResults.Of(["b"], [new byte[] { 1, 0xab, 0xff }]).Rows.Single()[0]);
    }

    [Fact]
    public void A_row_has_a_value_for_every_column()
    {
        var exception = Assert.Throws<ArgumentException>(() => AthenaResults.Of(["a", "b"], ["only one"]));

        Assert.Contains("2", exception.Message);
    }

    [Fact]
    public void A_count_is_a_result_of_one_row_and_one_column()
    {
        var result = AthenaResults.Count(42);

        Assert.Equal(["count"], result.Columns);
        Assert.Equal([["42"]], result.Rows);
        Assert.Equal(["total"], AthenaResults.Count(1, "total").Columns);
    }

    [Fact]
    public void An_empty_result_has_no_columns_and_no_rows()
    {
        Assert.Empty(AthenaResults.Empty.Columns);
        Assert.Empty(AthenaResults.Empty.Rows);
    }

    [Fact]
    public void Statistics_can_be_added_to_a_result()
    {
        var result = AthenaResults.Of(["n"], [1]).WithScannedBytes(4_096);

        Assert.Equal(4_096, result.Statistics!.DataScannedInBytes);
        Assert.False(string.IsNullOrEmpty(result.Statistics.QueryExecutionId));
        Assert.Equal([["1"]], result.Rows);
    }

    [Fact]
    public void Statistics_are_not_added_twice_by_the_name_of_another_query()
    {
        var result = AthenaResults.Of(["n"], [1]).WithScannedBytes(10, "q-7").WithScannedBytes(20);

        Assert.Equal("q-7", result.Statistics!.QueryExecutionId);
        Assert.Equal(20, result.Statistics.DataScannedInBytes);
    }

    // ---- typed rows

    [Fact]
    public void Typed_rows_have_the_columns_of_the_entity_with_the_names_the_library_gives_them()
    {
        var result = AthenaResults.From([new AnimalLog { Id = "a-1", Species = "lion", Zone = "A", Age = 7 }]);

        Assert.Equal(["id", "species", "zone", "age", "logged_at"], result.Columns);
        Assert.Equal<string?>(["a-1", "lion", "A", "7", null], result.Rows.Single());
    }

    [Fact]
    public void Typed_rows_are_read_back_by_the_mapper_of_the_library()
    {
        var moment = new DateTimeOffset(2024, 1, 15, 10, 30, 0, 500, TimeSpan.Zero);
        var entities = new[]
        {
            new Everything
            {
                Text = "hello, \"world\"", Flag = true, Small = 5, Number = -7, Big = long.MaxValue, Real = 1.25f, Double = 1e-7, Money = 12345.6789m,
                Id = Guid.NewGuid(), Day = new DateOnly(2024, 2, 29), Clock = new TimeOnly(23, 59, 58, 120), Instant = moment,
                Stamp = new DateTime(2024, 1, 15, 10, 30, 0, 500, DateTimeKind.Utc), Kind = Sort.Second, Data = [0, 1, 254, 255], Large = AthenaDecimal.Parse("123456789012345678901234567890.12345")
            },
            new Everything { Text = null, Flag = false, Kind = Sort.First, Data = null }
        };

        var read = AthenaRowMapper.Map<Everything>(AthenaResults.From(entities));

        Assert.Equal(2, read.Count);
        foreach (var (expected, actual) in entities.Zip(read))
        {
            Assert.Equal(expected.Text, actual.Text);
            Assert.Equal(expected.Flag, actual.Flag);
            Assert.Equal(expected.Small, actual.Small);
            Assert.Equal(expected.Number, actual.Number);
            Assert.Equal(expected.Big, actual.Big);
            Assert.Equal(expected.Real, actual.Real);
            Assert.Equal(expected.Double, actual.Double);
            Assert.Equal(expected.Money, actual.Money);
            Assert.Equal(expected.Id, actual.Id);
            Assert.Equal(expected.Day, actual.Day);
            Assert.Equal(expected.Clock, actual.Clock);
            Assert.Equal(expected.Instant, actual.Instant);
            Assert.Equal(expected.Stamp, actual.Stamp);
            Assert.Equal(expected.Kind, actual.Kind);
            Assert.Equal(expected.Data, actual.Data);
            Assert.Equal(expected.Large, actual.Large);
        }
    }

    [Fact]
    public void An_enum_is_written_by_its_name_or_by_the_name_the_enum_gives_it()
    {
        var result = AthenaResults.From([new Everything { Kind = Sort.Second, Mark = Marked.Special }]);

        var kind = result.Rows.Single()[result.Columns.ToList().IndexOf("kind")];
        var mark = result.Rows.Single()[result.Columns.ToList().IndexOf("mark")];

        Assert.Equal("Second", kind);
        Assert.Equal("special-one", mark);
        Assert.Equal(Marked.Special, AthenaRowMapper.Map<Everything>(result).Single().Mark);
    }

    [Fact]
    public void An_enum_stored_as_a_number_is_written_as_the_number()
    {
        var result = AthenaResults.From([new Everything { Rank = Numbered.Third }]);

        Assert.Equal("3", result.Rows.Single()[result.Columns.ToList().IndexOf("rank")]);
        Assert.Equal(Numbered.Third, AthenaRowMapper.Map<Everything>(result).Single().Rank);
    }

    [Fact]
    public void A_column_with_its_own_name_has_that_name()
    {
        var result = AthenaResults.From([new AnimalLog { Id = "a-1", LoggedAt = new DateTimeOffset(2024, 1, 15, 10, 30, 0, TimeSpan.Zero) }]);

        Assert.Contains("logged_at", result.Columns);
        Assert.Equal("2024-01-15 10:30:00.000 UTC", result.Rows.Single()[result.Columns.ToList().IndexOf("logged_at")]);
    }

    [Fact]
    public void Arrays_and_nested_rows_are_written_as_json_the_way_the_library_selects_them()
    {
        var entities = new[]
        {
            new Nested
            {
                Tags = ["a", "b"],
                Scores = [1, 2, 3],
                Origin = new Place { City = "Kyiv", Latitude = 50.45, Secret = "hidden" }
            },
            new Nested { Tags = null, Scores = [], Origin = null }
        };

        var result = AthenaResults.From(entities);
        var origin = (string)result.Rows[0][result.Columns.ToList().IndexOf("origin")]!;

        // The names are those of the columns of the nested type, and what the library ignores is not written.
        Assert.Contains("\"lat\":50.45", origin);
        Assert.DoesNotContain("hidden", origin);

        var read = AthenaRowMapper.Map<Nested>(result);

        Assert.Equal(["a", "b"], read[0].Tags);
        Assert.Equal([1, 2, 3], read[0].Scores);
        Assert.Equal("Kyiv", read[0].Origin!.City);
        Assert.Equal(50.45, read[0].Origin!.Latitude);
        Assert.Null(read[1].Tags);
        Assert.Empty(read[1].Scores!);
        Assert.Null(read[1].Origin);
    }

    [Fact]
    public void Typed_rows_may_be_none()
    {
        var result = AthenaResults.From(Array.Empty<AnimalLog>());

        Assert.Equal(["id", "species", "zone", "age", "logged_at"], result.Columns);
        Assert.Empty(result.Rows);
    }

    [Fact]
    public void A_property_the_library_ignores_is_not_a_column()
    {
        var result = AthenaResults.From([new Ignoring { Id = "x", Skipped = "no" }]);

        Assert.Equal(["id"], result.Columns);
    }

    [Fact]
    public void A_column_with_a_converter_is_written_the_way_the_column_stores_it()
    {
        var moment = new DateTimeOffset(2023, 11, 14, 22, 13, 20, TimeSpan.Zero);

        var result = AthenaResults.From([new Converted { Id = "x", At = moment, Flag = true, Later = null }]);

        Assert.Equal<string?>(["x", "1700000000000", "Y", null], result.Rows.Single());
        var read = AthenaRowMapper.Map<Converted>(result).Single();
        Assert.Equal(moment, read.At);
        Assert.True(read.Flag);
        Assert.Null(read.Later);
    }

    [Fact]
    public void A_null_row_is_refused()
    {
        Assert.Throws<ArgumentNullException>(() => AthenaResults.From<AnimalLog>(null!));
        Assert.Throws<ArgumentException>(() => AthenaResults.From(new AnimalLog?[] { null }!));
    }

    public enum Sort
    {
        First,
        Second
    }

    public enum Marked
    {
        Plain,

        [EnumMember(Value = "special-one")]
        Special
    }

    [AthenaEnum(AthenaEnumStorage.Number)]
    public enum Numbered
    {
        First = 1,
        Second = 2,
        Third = 3
    }

    public class Everything
    {
        public string? Text { get; set; }

        public bool Flag { get; set; }

        public short Small { get; set; }

        public int Number { get; set; }

        public long Big { get; set; }

        public float Real { get; set; }

        public double Double { get; set; }

        public decimal Money { get; set; }

        public Guid Id { get; set; }

        public DateOnly Day { get; set; }

        public TimeOnly Clock { get; set; }

        public DateTimeOffset Instant { get; set; }

        public DateTime Stamp { get; set; }

        public Sort Kind { get; set; }

        public Marked Mark { get; set; }

        public Numbered Rank { get; set; } = Numbered.First;

        public byte[]? Data { get; set; }

        public AthenaDecimal Large { get; set; }
    }

    public class Place
    {
        public string City { get; set; } = string.Empty;

        [AthenaColumn("lat")]
        public double Latitude { get; set; }

        [AthenaIgnore]
        public string? Secret { get; set; }
    }

    public class Nested
    {
        public List<string>? Tags { get; set; }

        public int[]? Scores { get; set; }

        public Place? Origin { get; set; }
    }

    public class Ignoring
    {
        public string Id { get; set; } = string.Empty;

        [AthenaIgnore]
        public string? Skipped { get; set; }
    }

    public class Converted
    {
        public string Id { get; set; } = string.Empty;

        [AthenaConverter(typeof(AthenaEpochMillisecondsConverter))]
        public DateTimeOffset At { get; set; }

        [AthenaConverter(typeof(AthenaYesNoConverter))]
        public bool Flag { get; set; }

        [AthenaConverter(typeof(AthenaEpochMillisecondsConverter))]
        public DateTimeOffset? Later { get; set; }
    }
}
