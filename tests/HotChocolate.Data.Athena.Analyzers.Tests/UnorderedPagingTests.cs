namespace HotChocolate.Data.Athena.Analyzers.Tests;

/// <summary>
/// ATHENA003: a paged field needs an order for its pages. The library puts the key of the entity at the end of every cursor
/// page and of an offset page without another order, so only an entity without a key and a field without a visible order is reported.
/// </summary>
public class UnorderedPagingTests
{
    private const string Id = AthenaDiagnostics.UnorderedPagingId;

    private const string Entities = """
        public class Keyless
        {
            public string? Name { get; set; }
            public decimal Amount { get; set; }
        }

        public class WithId
        {
            public string Id { get; set; } = "";
            public decimal Amount { get; set; }
        }

        public class WithKey
        {
            [AthenaKey]
            public string Code { get; set; } = "";
            public decimal Amount { get; set; }
        }

        public class WithTwoKeys
        {
            [AthenaKey(Order = 1)]
            public string Region { get; set; } = "";
            [AthenaKey(Order = 2)]
            public int Number { get; set; }
        }

        public class Base
        {
            public string Id { get; set; } = "";
        }

        public class Derived : Base
        {
            public decimal Amount { get; set; }
        }

        public class IgnoredId
        {
            [AthenaIgnore]
            public string Id { get; set; } = "";
            public decimal Amount { get; set; }
        }

        public class WrongCaseId
        {
            public string ID { get; set; } = "";
            public decimal Amount { get; set; }
        }

        [AthenaSettings(DefaultOrder = "Amount DESC")]
        public class OrderedKeyless
        {
            public decimal Amount { get; set; }
        }

        public class Plain
        {
            public string? Name { get; set; }
        }

        """;

    private static Task Check(string members)
        => AnalyzerHarness.AssertAsync(Entities + "public class Query\n{\n" + members + "\n}\n", new UnorderedPagingAnalyzer(), Id);

    [Fact]
    public Task An_offset_page_over_an_entity_without_a_key_is_reported() => Check("""
        [[|UseOffsetPaging|]]
        public Task<CollectionSegment<Keyless>> Items(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Keyless>("items").ToCollectionSegmentAsync(context, ct);
        """);

    [Fact]
    public Task A_connection_over_an_entity_without_a_key_is_reported() => Check("""
        [[|UsePaging|]]
        public Task<Connection<Keyless>> Items(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Keyless>("items").ToConnectionAsync(context, ct);
        """);

    [Fact]
    public Task Sorting_does_not_make_the_pages_stable() => Check("""
        [[|UsePaging|]]
        [UseFiltering]
        [UseSorting]
        public Task<Connection<Keyless>> Items(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Keyless>("items").ToConnectionAsync(context, ct);
        """);

    [Fact]
    public Task An_executable_that_is_paged_by_hot_chocolate_is_reported() => Check("""
        [[|UseOffsetPaging|]]
        public AthenaPrestoExecutable<Keyless> Items(IResolverContext context)
            => context.AthenaQuery<Keyless>("items");
        """);

    [Fact]
    public Task An_id_that_is_ignored_is_not_a_key() => Check("""
        [[|UseOffsetPaging|]]
        public Task<CollectionSegment<IgnoredId>> Items(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<IgnoredId>("items").ToCollectionSegmentAsync(context, ct);
        """);

    [Fact]
    public Task The_name_of_the_key_is_Id_with_that_case() => Check("""
        [[|UseOffsetPaging|]]
        public Task<CollectionSegment<WrongCaseId>> Items(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<WrongCaseId>("items").ToCollectionSegmentAsync(context, ct);
        """);

    [Fact]
    public Task An_entity_with_an_Id_is_not_reported() => Check("""
        [UseOffsetPaging]
        public Task<CollectionSegment<WithId>> Items(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<WithId>("items").ToCollectionSegmentAsync(context, ct);
        """);

    [Fact]
    public Task An_entity_with_a_marked_key_is_not_reported() => Check("""
        [UsePaging]
        public Task<Connection<WithKey>> Items(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<WithKey>("items").ToConnectionAsync(context, ct);
        """);

    [Fact]
    public Task An_entity_with_a_composite_key_is_not_reported() => Check("""
        [UsePaging]
        public Task<Connection<WithTwoKeys>> Items(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<WithTwoKeys>("items").ToConnectionAsync(context, ct);
        """);

    [Fact]
    public Task A_key_inherited_from_a_base_class_is_a_key() => Check("""
        [UseOffsetPaging]
        public Task<CollectionSegment<Derived>> Items(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Derived>("items").ToCollectionSegmentAsync(context, ct);
        """);

    [Fact]
    public Task A_page_without_sorting_over_an_entity_with_a_key_is_not_reported() => Check("""
        [UsePaging]
        [UseFiltering]
        public Task<Connection<WithId>> Items(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<WithId>("items").ToConnectionAsync(context, ct);
        """);

    [Theory]
    [InlineData(".OrderBy(e => e.Amount)")]
    [InlineData(".OrderBy(e => e.Amount, descending: true)")]
    [InlineData(".OrderByDefault(e => e.Amount)")]
    [InlineData(".ThenBy(e => e.Name)")]
    [InlineData(".ThenByDefault(e => e.Name)")]
    [InlineData(".OrderBy(e => e.Amount).ThenBy(e => e.Name)")]
    [InlineData(".WithSettings(s => s.DefaultOrder = \"Amount\")")]
    public Task An_order_in_the_body_is_an_order(string order) => Check($$"""
        [UseOffsetPaging]
        public Task<CollectionSegment<Keyless>> Items(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Keyless>("items"){{order}}.ToCollectionSegmentAsync(context, ct);
        """);

    [Fact]
    public Task An_order_in_a_block_body_is_an_order() => Check("""
        [UseOffsetPaging]
        public Task<CollectionSegment<Keyless>> Items(IResolverContext context, CancellationToken ct)
        {
            var query = context.AthenaQuery<Keyless>("items");
            query = query.OrderBy(e => e.Amount);
            return query.ToCollectionSegmentAsync(context, ct);
        }
        """);

    [Fact]
    public Task A_key_named_in_the_call_is_an_order() => Check("""
        [UsePaging]
        public Task<Connection<Keyless>> Items(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Keyless>("items").ToConnectionAsync(context, e => e.Name, ct);
        """);

    [Fact]
    public Task A_default_order_in_the_settings_of_the_field_is_an_order() => Check("""
        [UseOffsetPaging]
        [AthenaSettings(DefaultOrder = "Amount DESC, Name")]
        public Task<CollectionSegment<Keyless>> Items(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Keyless>("items").ToCollectionSegmentAsync(context, ct);
        """);

    [Fact]
    public Task A_forced_order_in_the_settings_of_the_field_is_an_order() => Check("""
        [UseOffsetPaging]
        [AthenaSettings(ForcedOrder = "Amount")]
        public Task<CollectionSegment<Keyless>> Items(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Keyless>("items").ToCollectionSegmentAsync(context, ct);
        """);

    [Fact]
    public Task A_default_order_in_the_settings_of_the_entity_is_an_order() => Check("""
        [UseOffsetPaging]
        public Task<CollectionSegment<OrderedKeyless>> Items(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<OrderedKeyless>("items").ToCollectionSegmentAsync(context, ct);
        """);

    [Fact]
    public Task Settings_without_an_order_are_not_an_order() => Check("""
        [[|UseOffsetPaging|]]
        [AthenaSettings(MaxLimit = 50)]
        public Task<CollectionSegment<Keyless>> Items(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Keyless>("items").ToCollectionSegmentAsync(context, ct);
        """);

    [Fact]
    public Task A_page_of_an_array_is_judged_by_its_element() => Check("""
        [[|UseOffsetPaging|]]
        public Keyless[] Items(IResolverContext context)
        {
            context.AthenaQuery<Keyless>("items");
            return [];
        }
        """);

    [Fact]
    public Task A_page_of_an_aggregation_is_not_judged_here() => AnalyzerHarness.AssertAsync(
        """
        public class Log
        {
            public string Id { get; set; } = "";
            public string Zone { get; set; } = "";
        }

        public class ZoneStats
        {
            public string? Zone { get; set; }
            public long Count { get; set; }
        }

        public class Query
        {
            [UseOffsetPaging]
            public Task<CollectionSegment<ZoneStats>> Pages(IResolverContext context, CancellationToken ct)
                => context.AthenaAggregate<Log, ZoneStats>("logs", g => g.Key(s => s.Zone, l => l.Zone).Count(s => s.Count))
                    .ToCollectionSegmentAsync(context, ct);
        }
        """,
        new UnorderedPagingAnalyzer(),
        Id);

    [Fact]
    public Task An_order_attribute_of_another_kind_is_not_an_order() => Check("""
        [AttributeUsage(AttributeTargets.Class)]
        public sealed class OrderedAttribute : Attribute
        {
            public string? DefaultOrder { get; set; }
        }

        [Ordered(DefaultOrder = "Amount")]
        public class Marked
        {
            public decimal Amount { get; set; }
        }

        [[|UseOffsetPaging|]]
        public Task<CollectionSegment<Marked>> Items(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Marked>("items").ToCollectionSegmentAsync(context, ct);
        """);

    [Fact]
    public Task Settings_that_set_no_order_are_not_an_order() => Check("""
        [AthenaSettings(Priority = "report")]
        public class Prioritized
        {
            public decimal Amount { get; set; }
        }

        [[|UseOffsetPaging|]]
        public Task<CollectionSegment<Prioritized>> Items(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Prioritized>("items").ToCollectionSegmentAsync(context, ct);
        """);

    [Fact]
    public Task A_key_attribute_of_another_library_is_not_a_key() => AnalyzerHarness.AssertAsync(
        """
        namespace Elsewhere
        {
            [AttributeUsage(AttributeTargets.Property)]
            public sealed class AthenaKeyAttribute : Attribute;
        }

        public class Marked
        {
            [Elsewhere.AthenaKey]
            public string Code { get; set; } = "";
        }

        public class Query
        {
            [[|UseOffsetPaging|]]
            public Task<CollectionSegment<Marked>> Items(IResolverContext context, CancellationToken ct)
                => context.AthenaQuery<Marked>("items").ToCollectionSegmentAsync(context, ct);
        }
        """,
        new UnorderedPagingAnalyzer(),
        Id);

    [Fact]
    public Task A_call_with_a_key_parameter_of_another_method_is_not_a_key_of_the_pages() => AnalyzerHarness.AssertAsync(
        Entities + """
        namespace HotChocolate.Data.Athena.Probe
        {
            public static class Lookup
            {
                public static AthenaPrestoExecutable<T> Of<T>(IResolverContext context, string key) where T : class
                    => context.AthenaQuery<T>(key);
            }
        }

        public class Query
        {
            [[|UseOffsetPaging|]]
            public AthenaPrestoExecutable<Keyless> Items(IResolverContext context)
                => HotChocolate.Data.Athena.Probe.Lookup.Of<Keyless>(context, key: "items");
        }
        """,
        new UnorderedPagingAnalyzer(),
        Id);

    [Fact]
    public Task A_generic_result_of_several_type_arguments_is_not_unwrapped() => Check("""
        [UsePaging]
        public Dictionary<Keyless, int> Items(IResolverContext context)
        {
            context.AthenaQuery<Keyless>("items");
            return [];
        }
        """);

    [Fact]
    public Task A_result_of_a_special_type_has_no_entity() => Check("""
        [UsePaging]
        public IReadOnlyList<string> Names(IResolverContext context)
        {
            context.AthenaQuery<Keyless>("items");
            return [];
        }
        """);

    [Fact]
    public Task A_result_of_an_interface_has_no_entity() => Check("""
        public interface IItem
        {
            string? Name { get; }
        }

        [UsePaging]
        public IReadOnlyList<IItem> Items(IResolverContext context)
        {
            context.AthenaQuery<Keyless>("items");
            return [];
        }
        """);

    [Fact]
    public Task A_page_of_an_aggregation_query_is_not_judged_here() => AnalyzerHarness.AssertAsync(
        """
        public class Log
        {
            public string Id { get; set; } = "";
            public string Zone { get; set; } = "";
        }

        public class Query
        {
            [UsePaging]
            public Task<Connection<AthenaAggregateRow>> Pages(IResolverContext context, CancellationToken ct)
                => context.AthenaAggregation<Log>("logs").ToConnectionAsync(context, ct);
        }
        """,
        new UnorderedPagingAnalyzer(),
        Id);

    [Fact]
    public Task An_attribute_with_the_name_of_paging_from_another_library_is_not_reported() => AnalyzerHarness.AssertAsync(
        """
        namespace Other
        {
            [AttributeUsage(AttributeTargets.Method)]
            public sealed class UsePagingAttribute : Attribute;

            public class Keyless
            {
                public string? Name { get; set; }
            }

            public class Query
            {
                [UsePaging]
                public AthenaPrestoExecutable<Keyless> Items(IResolverContext context)
                    => context.AthenaQuery<Keyless>("items");
            }
        }
        """,
        new UnorderedPagingAnalyzer(),
        Id);

    [Fact]
    public Task An_executable_that_is_returned_as_it_came_is_reported() => Check("""
        [[|UseOffsetPaging|]]
        public AthenaPrestoExecutable<Keyless> Items(AthenaPrestoExecutable<Keyless> query) => query;
        """);

    [Fact]
    public Task An_entity_with_an_attribute_of_the_library_is_the_librarys_to_judge() => AnalyzerHarness.AssertAsync(
        """
        public class Marked
        {
            [AthenaColumn("n")]
            public string? Name { get; set; }
        }

        public class Query
        {
            [[|UseOffsetPaging|]]
            public IQueryable<Marked> Items() => new List<Marked>().AsQueryable();
        }
        """,
        new UnorderedPagingAnalyzer(),
        Id);

    [Fact]
    public Task An_Id_that_is_a_relation_is_not_a_key() => AnalyzerHarness.AssertAsync(
        """
        public class Other
        {
            public string Code { get; set; } = "";
        }

        public class Node
        {
            [AthenaRelation("others", nameof(Name), nameof(Other.Code))]
            public List<Other> Id { get; set; } = [];

            public string Name { get; set; } = "";
        }

        public class Query
        {
            [[|UseOffsetPaging|]]
            public Task<CollectionSegment<Node>> Items(IResolverContext context, CancellationToken ct)
                => context.AthenaQuery<Node>("nodes").ToCollectionSegmentAsync(context, ct);
        }
        """,
        new UnorderedPagingAnalyzer(),
        Id);

    [Fact]
    public Task An_empty_order_in_the_settings_is_not_an_order() => Check("""
        [[|UseOffsetPaging|]]
        [AthenaSettings(DefaultOrder = "")]
        public Task<CollectionSegment<Keyless>> Items(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Keyless>("items").ToCollectionSegmentAsync(context, ct);
        """);

    [Fact]
    public Task The_settings_of_a_base_class_of_the_entity_are_an_order() => AnalyzerHarness.AssertAsync(
        """
        [AthenaSettings(DefaultOrder = "Amount")]
        public class OrderedBase
        {
            public decimal Amount { get; set; }
        }

        public class Child : OrderedBase
        {
            public string? Name { get; set; }
        }

        public class Query
        {
            [UseOffsetPaging]
            public Task<CollectionSegment<Child>> Items(IResolverContext context, CancellationToken ct)
                => context.AthenaQuery<Child>("items").ToCollectionSegmentAsync(context, ct);
        }
        """,
        new UnorderedPagingAnalyzer(),
        Id);

    [Fact]
    public Task A_field_without_paging_is_not_reported() => Check("""
        public AthenaPrestoExecutable<Keyless> Items(IResolverContext context)
            => context.AthenaQuery<Keyless>("items");
        """);

    [Fact]
    public Task A_paged_field_that_does_not_read_athena_is_not_reported() => Check("""
        [UseOffsetPaging]
        public IQueryable<Plain> Items() => new List<Plain>().AsQueryable();
        """);

    [Fact]
    public Task A_field_whose_entity_is_not_known_is_not_reported() => Check("""
        [UseOffsetPaging]
        public Task<CollectionSegment<object>> Items(IResolverContext context, CancellationToken ct)
            => throw new NotImplementedException();
        """);

    [Fact]
    public Task Two_paged_fields_are_judged_one_by_one() => Check("""
        [UseOffsetPaging]
        public Task<CollectionSegment<WithId>> Fine(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<WithId>("items").ToCollectionSegmentAsync(context, ct);

        [[|UseOffsetPaging|]]
        public Task<CollectionSegment<Keyless>> Bad(IResolverContext context, CancellationToken ct)
            => context.AthenaQuery<Keyless>("items").ToCollectionSegmentAsync(context, ct);
        """);
}
