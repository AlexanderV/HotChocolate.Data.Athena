namespace HotChocolate.Data.Athena.Analyzers.Tests;

/// <summary>
/// ATHENA001: a property named like a partition column in an entity that declares no partition. A static analyzer cannot see
/// the table, so it goes by names; these tests pin what it reports and, as much, what it must keep quiet about.
/// </summary>
public class UndeclaredPartitionTests
{
    private const string Id = AthenaDiagnostics.UndeclaredPartitionId;

    private const string Query = """

        public class Query
        {
            public AthenaPrestoExecutable<Event> Events(IResolverContext context) => context.AthenaQuery<Event>("events");
        }
        """;

    // The entity is read by a query of the library in the same compilation.
    private static Task Check(string entity, IReadOnlyDictionary<string, string>? options = null)
        => AnalyzerHarness.AssertAsync(entity + Query, new UndeclaredPartitionAnalyzer(), Id, options);

    // No query of the library reads the entity here: it is an entity only when the code says so.
    private static Task CheckAlone(string entity, IReadOnlyDictionary<string, string>? options = null)
        => AnalyzerHarness.AssertAsync(entity, new UndeclaredPartitionAnalyzer(), Id, options);

    [Fact]
    public Task A_property_named_dt_is_reported() => Check("""
        public class Event
        {
            public string Id { get; set; } = "";
            public string [|Dt|] { get; set; } = "";
        }
        """);

    [Theory]
    [InlineData("Dt")]
    [InlineData("DT")]
    [InlineData("Ds")]
    [InlineData("PartitionDate")]
    [InlineData("Partition_Dt")]
    [InlineData("partition_date")]
    public Task The_names_of_partitions_are_matched_without_case_and_underscores(string name) => Check($$"""
        public class Event
        {
            public string Id { get; set; } = "";
            public string [|{{name}}|] { get; set; } = "";
        }
        """);

    [Fact]
    public Task A_property_of_a_date_type_is_reported() => Check("""
        public class Event
        {
            public string Id { get; set; } = "";
            public DateOnly? [|Dt|] { get; set; }
        }
        """);

    [Fact]
    public Task A_property_mapped_to_a_column_named_dt_is_reported() => Check("""
        public class Event
        {
            public string Id { get; set; } = "";

            [AthenaColumn("dt")]
            public string [|Day|] { get; set; } = "";
        }
        """);

    [Fact]
    public Task The_column_name_decides_over_the_property_name() => Check("""
        public class Event
        {
            public string Id { get; set; } = "";

            [AthenaColumn("created")]
            public string Dt { get; set; } = "";
        }
        """);

    [Fact]
    public Task Year_month_and_day_together_are_reported() => Check("""
        public class Event
        {
            public string Id { get; set; } = "";
            public int [|Year|] { get; set; }
            public int [|Month|] { get; set; }
            public int [|Day|] { get; set; }
        }
        """);

    [Fact]
    public Task Year_and_month_without_day_are_not_reported() => Check("""
        public class Event
        {
            public string Id { get; set; } = "";
            public int Year { get; set; }
            public int Month { get; set; }
        }
        """);

    [Fact]
    public Task A_day_alone_is_not_reported() => Check("""
        public class Event
        {
            public string Id { get; set; } = "";
            public DateOnly Day { get; set; }
        }
        """);

    [Fact]
    public Task An_entity_that_is_known_by_its_attributes_is_reported_without_a_query() => CheckAlone("""
        public class Event
        {
            [AthenaKey]
            public string Id { get; set; } = "";
            public string [|Dt|] { get; set; } = "";
        }
        """);

    [Fact]
    public Task An_entity_that_is_known_by_the_attribute_of_its_table_is_reported_without_a_query() => CheckAlone("""
        [AthenaTable("events")]
        public class Event
        {
            public string Id { get; set; } = "";
            public string [|Dt|] { get; set; } = "";
        }
        """);

    [Fact]
    public Task An_entity_that_is_read_by_an_aggregation_is_reported() => AnalyzerHarness.AssertAsync(
        """
        public class Event
        {
            public string Id { get; set; } = "";
            public string [|Dt|] { get; set; } = "";
        }

        public class Query
        {
            public AthenaAggregationQuery<Event> Counts(IResolverContext context) => context.AthenaAggregation<Event>("events");
        }
        """,
        new UndeclaredPartitionAnalyzer(),
        Id);

    [Fact]
    public Task An_entity_that_is_an_argument_of_a_generic_attribute_is_reported() => AnalyzerHarness.AssertAsync(
        """
        public class Event
        {
            public string Id { get; set; } = "";
            public string [|Dt|] { get; set; } = "";
        }

        public class Query
        {
            [UseAthenaAggregation<Event>]
            public Task<IReadOnlyList<AthenaAggregateRow>> Counts(IResolverContext context, CancellationToken ct)
                => throw new NotImplementedException();
        }
        """,
        new UndeclaredPartitionAnalyzer(),
        Id);

    [Fact]
    public Task A_property_that_a_base_class_declares_is_reported_in_the_base() => AnalyzerHarness.AssertAsync(
        """
        public class Base
        {
            public string Id { get; set; } = "";
            public string [|Dt|] { get; set; } = "";
        }

        public class Event : Base
        {
            public string Name { get; set; } = "";
        }

        public class Query
        {
            public AthenaPrestoExecutable<Event> Events(IResolverContext context) => context.AthenaQuery<Event>("events");
            public AthenaPrestoExecutable<Event> More(IResolverContext context) => context.AthenaQuery<Event>("more");
        }
        """,
        new UndeclaredPartitionAnalyzer(),
        Id);

    [Fact]
    public Task A_parameter_of_a_record_is_reported() => AnalyzerHarness.AssertAsync(
        """
        public record Event(string Id, string [|Dt|]);

        public class Query
        {
            public AthenaPrestoExecutable<Event> Events(IResolverContext context) => context.AthenaQuery<Event>("events");
        }
        """,
        new UndeclaredPartitionAnalyzer(),
        Id);

    [Fact]
    public Task The_names_of_the_project_replace_the_conventional_ones() => Check(
        """
        public class Event
        {
            public string Id { get; set; } = "";
            public string Dt { get; set; } = "";
            public string [|Region|] { get; set; } = "";
            public string Tenant { get; set; } = "";
        }
        """,
        new Dictionary<string, string> { ["athena_partition_column_names"] = "region" });

    [Fact]
    public Task The_names_of_the_project_may_hold_a_group() => Check(
        """
        public class Event
        {
            public string Id { get; set; } = "";
            public string [|Region|] { get; set; } = "";
            public string [|Tenant|] { get; set; } = "";
        }
        """,
        new Dictionary<string, string> { ["athena_partition_column_names"] = "dt, region + tenant" });

    [Fact]
    public Task A_name_that_is_left_empty_in_the_list_is_ignored() => Check(
        """
        public class Event
        {
            public string Id { get; set; } = "";
            public string [|Region|] { get; set; } = "";
            public string Tenant { get; set; } = "";
        }
        """,
        new Dictionary<string, string> { ["athena_partition_column_names"] = "region + " });

    [Fact]
    public Task A_group_of_names_needs_all_of_them() => Check(
        """
        public class Event
        {
            public string Id { get; set; } = "";
            public string Region { get; set; } = "";
        }
        """,
        new Dictionary<string, string> { ["athena_partition_column_names"] = "region + tenant" });

    [Fact]
    public Task An_empty_list_of_names_turns_the_rule_off() => Check(
        """
        public class Event
        {
            public string Id { get; set; } = "";
            public string Dt { get; set; } = "";
        }
        """,
        new Dictionary<string, string> { ["athena_partition_column_names"] = "" });

    [Fact]
    public Task An_entity_that_declares_a_partition_is_not_reported() => Check("""
        public class Event
        {
            public string Id { get; set; } = "";

            [AthenaPartition]
            public string Dt { get; set; } = "";
        }
        """);

    [Fact]
    public Task An_entity_that_declares_another_partition_is_not_reported() => Check("""
        public class Event
        {
            public string Id { get; set; } = "";

            [AthenaPartition(Required = true)]
            public DateOnly Day { get; set; }

            public string Dt { get; set; } = "";
        }
        """);

    [Fact]
    public Task A_partition_that_is_split_into_columns_is_a_declared_partition() => Check("""
        public class Event
        {
            public string Id { get; set; } = "";

            [AthenaPartition(Year = "year", Month = "month", Day = "day")]
            public DateOnly Date { get; set; }

            public int Year { get; set; }
            public int Month { get; set; }
            public int Day { get; set; }
        }
        """);

    [Fact]
    public Task A_partition_that_a_base_class_declares_counts() => Check("""
        public class Base
        {
            [AthenaPartition]
            public string Dt { get; set; } = "";
        }

        public class Event : Base
        {
            public string Id { get; set; } = "";
            public string Ds { get; set; } = "";
        }
        """);

    [Fact]
    public Task A_class_that_the_library_does_not_read_is_not_reported() => CheckAlone("""
        public class Row
        {
            public string Id { get; set; } = "";
            public string Dt { get; set; } = "";
        }
        """);

    [Fact]
    public Task A_class_that_other_code_reads_is_not_reported() => Check("""
        public class Event
        {
            public string Id { get; set; } = "";
        }

        public class Row
        {
            public string Dt { get; set; } = "";
        }
        """);

    [Fact]
    public Task A_property_that_is_not_a_column_is_not_reported() => Check("""
        public class Event
        {
            public string Id { get; set; } = "";

            [AthenaIgnore]
            public string Dt { get; set; } = "";

            [AthenaExpression("substr(\"id\", 1, 4)")]
            public string? Ds { get; set; }

            [AthenaRelation("others", nameof(Id), nameof(Event.Id))]
            public List<Event> PartitionDate { get; set; } = [];
        }
        """);

    [Fact]
    public Task A_property_of_a_type_that_a_partition_cannot_have_is_not_reported() => Check("""
        public class Event
        {
            public string Id { get; set; } = "";
            public List<string> Dt { get; set; } = [];
            public Dictionary<string, string> Ds { get; set; } = [];
            public Event? PartitionDt { get; set; }
        }
        """);

    [Fact]
    public Task A_property_that_is_not_public_or_not_an_instance_is_not_reported() => Check("""
        public class Event
        {
            public string Id { get; set; } = "";
            internal string Dt { get; set; } = "";
            private string Ds { get; set; } = "";
            public static string PartitionDate { get; set; } = "";
            public string this[int index] => "";
        }
        """);

    [Theory]
    [InlineData("string")]
    [InlineData("int")]
    [InlineData("long")]
    [InlineData("short")]
    [InlineData("uint")]
    [InlineData("ulong")]
    [InlineData("ushort")]
    [InlineData("byte")]
    [InlineData("sbyte")]
    [InlineData("DateOnly")]
    [InlineData("DateTime")]
    [InlineData("DateTimeOffset")]
    [InlineData("DateOnly?")]
    [InlineData("int?")]
    public Task A_property_of_a_type_a_partition_can_have_is_reported(string type) => Check($$"""
        public class Event
        {
            public string Id { get; set; } = "";
            public {{type}} [|Dt|] { get; set; }
        }
        """);

    [Theory]
    [InlineData("double")]
    [InlineData("decimal")]
    [InlineData("bool")]
    [InlineData("Guid")]
    [InlineData("byte[]")]
    public Task A_property_of_a_type_a_partition_cannot_have_is_not_reported(string type) => Check($$"""
        public class Event
        {
            public string Id { get; set; } = "";
            public {{type}} Dt { get; set; } = default!;
        }
        """);

    [Fact]
    public Task A_type_named_like_a_date_type_of_another_namespace_is_not_reported() => Check("""
        namespace Elsewhere
        {
            public class DateOnly;
        }

        public class Event
        {
            public string Id { get; set; } = "";
            public Elsewhere.DateOnly Dt { get; set; } = new();
        }
        """);

    [Fact]
    public Task A_type_named_like_a_date_type_in_a_namespace_called_System_is_not_reported() => Check("""
        namespace Elsewhere.System
        {
            public class DateOnly;
        }

        public class Event
        {
            public string Id { get; set; } = "";
            public Elsewhere.System.DateOnly Dt { get; set; } = new();
        }
        """);

    [Fact]
    public Task A_type_argument_of_a_method_of_the_application_does_not_make_an_entity() => CheckAlone("""
        public static class Helpers
        {
            public static void Touch<T>()
            {
            }
        }

        public class Event
        {
            public string Id { get; set; } = "";
            public string Dt { get; set; } = "";
        }

        public class Use
        {
            public void Go() => Helpers.Touch<Event>();
        }
        """);

    [Fact]
    public Task A_type_argument_of_an_attribute_of_the_application_does_not_make_an_entity() => CheckAlone("""
        [AttributeUsage(AttributeTargets.Class)]
        public sealed class MarkerAttribute<T> : Attribute;

        public class Event
        {
            public string Id { get; set; } = "";
            public string Dt { get; set; } = "";
        }

        [Marker<Event>]
        public class Holder;
        """);

    [Fact]
    public Task An_interface_is_not_an_entity() => CheckAlone("""
        public interface IEvent
        {
            [AthenaColumn("dt")]
            string Dt { get; }
        }
        """);

    [Fact]
    public Task An_overridden_property_is_reported_once() => AnalyzerHarness.AssertAsync(
        """
        public class Base
        {
            public string Id { get; set; } = "";
            public virtual string Dt { get; set; } = "";
        }

        public class Event : Base
        {
            public override string [|Dt|] { get; set; } = "";
        }

        public class Query
        {
            public AthenaPrestoExecutable<Event> Events(IResolverContext context) => context.AthenaQuery<Event>("events");
        }
        """,
        new UndeclaredPartitionAnalyzer(),
        Id);

    [Fact]
    public Task Two_entities_with_a_base_that_has_the_property_get_one_report() => AnalyzerHarness.AssertAsync(
        """
        public class Base
        {
            public string Id { get; set; } = "";
            public string [|Dt|] { get; set; } = "";
        }

        public class First : Base;

        public class Second : Base;

        public class Query
        {
            public AthenaPrestoExecutable<First> Firsts(IResolverContext context) => context.AthenaQuery<First>("firsts");
            public AthenaPrestoExecutable<Second> Seconds(IResolverContext context) => context.AthenaQuery<Second>("seconds");
        }
        """,
        new UndeclaredPartitionAnalyzer(),
        Id);

    [Fact]
    public Task An_entity_that_is_only_named_by_the_type_of_a_parameter_is_reported() => AnalyzerHarness.AssertAsync(
        """
        public class Event
        {
            public string Id { get; set; } = "";
            public string [|Dt|] { get; set; } = "";
        }

        public class Use
        {
            public AthenaPrestoExecutable<Event> Go(AthenaPrestoExecutable<Event> query) => query.Distinct();
        }
        """,
        new UndeclaredPartitionAnalyzer(),
        Id);

    [Fact]
    public Task A_property_with_another_name_is_not_reported() => Check("""
        public class Event
        {
            public string Id { get; set; } = "";
            public string Date { get; set; } = "";
            public string Created { get; set; } = "";
            public string Region { get; set; } = "";
        }
        """);
}
