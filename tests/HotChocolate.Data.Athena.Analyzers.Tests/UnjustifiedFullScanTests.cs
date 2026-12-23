namespace HotChocolate.Data.Athena.Analyzers.Tests;

/// <summary>ATHENA004: <c>AllowFullScan</c> needs a comment that says why.</summary>
public class UnjustifiedFullScanTests
{
    private const string Id = AthenaDiagnostics.UnjustifiedFullScanId;

    private const string Entities = """
        public class Event
        {
            public string Id { get; set; } = "";
            public DateOnly Day { get; set; }
        }

        """;

    private static Task Check(string members)
        => AnalyzerHarness.AssertAsync(Entities + "public class Query\n{\n" + members + "\n}\n", new UnjustifiedFullScanAnalyzer(), Id);

    [Fact]
    public Task A_call_without_a_comment_is_reported() => Check("""
        public AthenaPrestoExecutable<Event> Events(IResolverContext context)
        {
            return context.AthenaQuery<Event>("events").[|AllowFullScan|]();
        }
        """);

    [Fact]
    public Task An_expression_bodied_member_without_a_comment_is_reported() => Check("""
        public AthenaPrestoExecutable<Event> Events(IResolverContext context)
            => context.AthenaQuery<Event>("events").[|AllowFullScan|]();
        """);

    [Fact]
    public Task The_call_on_an_aggregation_is_reported() => Check("""
        public AthenaAggregationQuery<Event> Counts(IResolverContext context)
            => context.AthenaAggregation<Event>("events").[|AllowFullScan|]();
        """);

    [Fact]
    public Task The_call_in_the_middle_of_a_chain_is_reported() => Check("""
        public AthenaPrestoExecutable<Event> Events(IResolverContext context)
        {
            return context.AthenaQuery<Event>("events")
                .Distinct()
                .[|AllowFullScan|]()
                .Distinct();
        }
        """);

    [Fact]
    public Task A_comment_above_the_statement_is_a_reason() => Check("""
        public AthenaPrestoExecutable<Event> Events(IResolverContext context)
        {
            // The audit export reads the whole history on purpose.
            return context.AthenaQuery<Event>("events").AllowFullScan();
        }
        """);

    [Fact]
    public Task A_comment_above_a_declaration_is_a_reason() => Check("""
        public AthenaPrestoExecutable<Event> Events(IResolverContext context)
        {
            /* the table is small and not partitioned in the warehouse */
            var query = context.AthenaQuery<Event>("events").AllowFullScan();
            return query;
        }
        """);

    [Fact]
    public Task A_comment_at_the_end_of_the_line_is_a_reason() => Check("""
        public AthenaPrestoExecutable<Event> Events(IResolverContext context)
        {
            return context.AthenaQuery<Event>("events").AllowFullScan(); // nightly report reads everything
        }
        """);

    [Fact]
    public Task A_comment_between_the_lines_of_the_chain_is_a_reason() => Check("""
        public AthenaPrestoExecutable<Event> Events(IResolverContext context)
        {
            return context.AthenaQuery<Event>("events")
                // the monthly report needs every day
                .AllowFullScan();
        }
        """);

    [Fact]
    public Task A_comment_after_the_call_on_its_own_line_of_the_chain_is_a_reason() => Check("""
        public AthenaPrestoExecutable<Event> Events(IResolverContext context)
        {
            return context.AthenaQuery<Event>("events")
                .AllowFullScan() // the whole table: it is a dictionary of a few rows
                .Distinct();
        }
        """);

    [Fact]
    public Task A_comment_above_an_expression_bodied_member_is_a_reason() => Check("""
        // Reads the whole history: the audit needs it.
        public AthenaPrestoExecutable<Event> Events(IResolverContext context)
            => context.AthenaQuery<Event>("events").AllowFullScan();
        """);

    [Fact]
    public Task A_documentation_comment_above_attributes_of_an_expression_bodied_member_is_a_reason() => Check("""
        /// <summary>The whole history, for the audit.</summary>
        [UseFiltering]
        public AthenaPrestoExecutable<Event> Events(IResolverContext context)
            => context.AthenaQuery<Event>("events").AllowFullScan();
        """);

    [Fact]
    public Task A_block_comment_with_a_reason_is_a_reason() => Check("""
        public AthenaPrestoExecutable<Event> Events(IResolverContext context)
        {
            return context.AthenaQuery<Event>("events").AllowFullScan(); /* few rows, no partitions */
        }
        """);

    [Fact]
    public Task A_comment_before_the_call_on_its_own_line_is_a_reason() => Check("""
        public AthenaPrestoExecutable<Event> Events(IResolverContext context)
        {
            return /* the whole history is the point */ context.AthenaQuery<Event>("events").AllowFullScan();
        }
        """);

    [Fact]
    public Task A_block_documentation_comment_above_the_statement_is_a_reason() => Check("""
        public AthenaPrestoExecutable<Event> Events(IResolverContext context)
        {
            /** The audit export reads everything. */
            return context.AthenaQuery<Event>("events").AllowFullScan();
        }
        """);

    [Fact]
    public Task A_conditional_call_is_reported_at_its_name() => Check("""
        public AthenaPrestoExecutable<Event>? Events(AthenaPrestoExecutable<Event>? query)
            => query?.[|AllowFullScan|]();
        """);

    [Fact]
    public Task A_comment_of_one_word_is_not_a_reason() => Check("""
        public AthenaPrestoExecutable<Event> Events(IResolverContext context)
        {
            // ok
            return context.AthenaQuery<Event>("events").[|AllowFullScan|]();
        }
        """);

    [Theory]
    [InlineData("// TODO remove this")]
    [InlineData("// todo: decide later")]
    [InlineData("// FIXME this is slow and expensive")]
    [InlineData("// HACK around the check")]
    [InlineData("// XXX needs a decision here")]
    public Task A_comment_that_only_promises_work_is_not_a_reason(string comment) => Check($$"""
        public AthenaPrestoExecutable<Event> Events(IResolverContext context)
        {
            {{comment}}
            return context.AthenaQuery<Event>("events").[|AllowFullScan|]();
        }
        """);

    [Fact]
    public Task A_comment_separated_by_a_blank_line_is_not_a_reason() => Check("""
        public AthenaPrestoExecutable<Event> Events(IResolverContext context)
        {
            // This method reads events for the dashboard of the day.

            return context.AthenaQuery<Event>("events").[|AllowFullScan|]();
        }
        """);

    [Fact]
    public Task A_comment_at_the_end_of_the_previous_statement_is_not_a_reason() => Check("""
        public AthenaPrestoExecutable<Event> Events(IResolverContext context)
        {
            var table = "events"; // the name of the table here
            return context.AthenaQuery<Event>(table).[|AllowFullScan|]();
        }
        """);

    [Fact]
    public Task A_comment_below_the_statement_is_not_a_reason() => Check("""
        public AthenaPrestoExecutable<Event> Events(IResolverContext context)
        {
            return context.AthenaQuery<Event>("events").[|AllowFullScan|]();
            // this comment says something about the next thing
        }
        """);

    [Fact]
    public Task A_comment_above_a_block_bodied_member_is_not_a_reason() => Check("""
        // Events of the dashboard.
        public AthenaPrestoExecutable<Event> Events(IResolverContext context)
        {
            return context.AthenaQuery<Event>("events").[|AllowFullScan|]();
        }
        """);

    [Fact]
    public Task Two_calls_are_judged_one_by_one() => Check("""
        public AthenaPrestoExecutable<Event> Events(IResolverContext context, bool all)
        {
            if (all)
            {
                // the report of the year needs every day
                return context.AthenaQuery<Event>("events").AllowFullScan();
            }

            return context.AthenaQuery<Event>("events").[|AllowFullScan|]();
        }
        """);

    [Fact]
    public Task A_reason_may_run_over_several_comment_lines() => Check("""
        public AthenaPrestoExecutable<Event> Events(IResolverContext context)
        {
            // The audit export reads everything,
            // always.
            return context.AthenaQuery<Event>("events").AllowFullScan();
        }
        """);

    [Fact]
    public Task A_documentation_comment_with_nothing_but_tags_is_not_a_reason() => Check("""
        /// <summary> </summary>
        public AthenaPrestoExecutable<Event> Events(IResolverContext context)
            => context.AthenaQuery<Event>("events").[|AllowFullScan|]();
        """);

    [Fact]
    public Task A_comment_of_punctuation_is_not_a_reason() => Check("""
        public AthenaPrestoExecutable<Event> Events(IResolverContext context)
        {
            // -- --
            return context.AthenaQuery<Event>("events").[|AllowFullScan|]();
        }
        """);

    [Fact]
    public Task A_call_with_an_argument_is_not_reported_because_the_argument_is_the_reason() => AnalyzerHarness.AssertAsync(
        """
        namespace HotChocolate.Data.Athena.Future
        {
            public class Query
            {
                public Query AllowFullScan() => this;
                public Query AllowFullScan(string reason) => this;
            }

            public class Use
            {
                public Query Go(Query query) => query.AllowFullScan("the audit").[|AllowFullScan|]();
            }
        }
        """,
        new UnjustifiedFullScanAnalyzer(),
        Id);

    [Fact]
    public Task A_comment_above_the_first_attribute_of_a_relation_is_a_reason() => AnalyzerHarness.AssertAsync(
        Entities + """
        public class Zone
        {
            public string Id { get; set; } = "";

            // The events table has no partitions: it is a dictionary.
            [UseFiltering]
            [AthenaRelation("events", nameof(Id), nameof(Event.Id), AllowFullScan = true)]
            public List<Event> Events { get; set; } = [];
        }
        """,
        new UnjustifiedFullScanAnalyzer(),
        Id);

    [Fact]
    public Task A_comment_that_is_not_attached_to_the_attribute_is_not_a_reason() => AnalyzerHarness.AssertAsync(
        Entities + """
        public class Zone
        {
            public string Id { get; set; } = "";

            // The events of the zone.

            [AthenaRelation("events", nameof(Id), nameof(Event.Id), [|AllowFullScan = true|])]
            public List<Event> Events { get; set; } = [];
        }
        """,
        new UnjustifiedFullScanAnalyzer(),
        Id);

    [Fact]
    public Task A_namespace_that_only_starts_like_the_library_is_not_the_library() => AnalyzerHarness.AssertAsync(
        """
        namespace HotChocolate.Data.AthenaOther
        {
            public class Query
            {
                public Query AllowFullScan() => this;
            }

            public class Use
            {
                public Query Go(Query query) => query.AllowFullScan();
            }
        }
        """,
        new UnjustifiedFullScanAnalyzer(),
        Id);

    [Fact]
    public Task An_attribute_that_derives_from_the_relation_attribute_is_checked_too() => AnalyzerHarness.AssertAsync(
        Entities + """
        public sealed class MyRelationAttribute(string table, string parent, string child) : AthenaRelationAttribute(table, parent, child);

        public class Zone
        {
            public string Id { get; set; } = "";

            [MyRelation("events", nameof(Id), nameof(Event.Id), [|AllowFullScan = true|])]
            public List<Event> Events { get; set; } = [];
        }
        """,
        new UnjustifiedFullScanAnalyzer(),
        Id);

    [Fact]
    public Task A_call_of_another_method_with_that_name_is_not_reported() => AnalyzerHarness.AssertAsync(
        """
        public class Other
        {
            public Other AllowFullScan() => this;
            public Other AllowFullScan(string reason) => this;
        }

        public class Use
        {
            public Other Go(Other other) => other.AllowFullScan().AllowFullScan("x");
        }
        """,
        new UnjustifiedFullScanAnalyzer(),
        Id);

    [Fact]
    public Task The_settings_of_the_client_policy_are_not_reported() => AnalyzerHarness.AssertAsync(
        """
        [AthenaSettings(AllowFullScan = false)]
        public class Event
        {
            public string Id { get; set; } = "";
        }

        public class Query
        {
            [AthenaSettings(AllowFullScan = true)]
            public AthenaPrestoExecutable<Event> Events(IResolverContext context)
                => context.AthenaQuery<Event>("events");
        }
        """,
        new UnjustifiedFullScanAnalyzer(),
        Id);

    [Fact]
    public Task A_relation_that_allows_a_full_scan_without_a_comment_is_reported() => AnalyzerHarness.AssertAsync(
        Entities + """
        public class Zone
        {
            public string Id { get; set; } = "";

            [AthenaRelation("events", nameof(Id), nameof(Event.Id), [|AllowFullScan = true|])]
            public List<Event> Events { get; set; } = [];
        }
        """,
        new UnjustifiedFullScanAnalyzer(),
        Id);

    [Fact]
    public Task A_relation_with_a_comment_above_its_attribute_is_not_reported() => AnalyzerHarness.AssertAsync(
        Entities + """
        public class Zone
        {
            public string Id { get; set; } = "";

            // The events table has no partitions: it is a dictionary.
            [AthenaRelation("events", nameof(Id), nameof(Event.Id), AllowFullScan = true)]
            public List<Event> Events { get; set; } = [];
        }
        """,
        new UnjustifiedFullScanAnalyzer(),
        Id);

    [Fact]
    public Task A_relation_with_a_comment_at_the_end_of_its_line_is_not_reported() => AnalyzerHarness.AssertAsync(
        Entities + """
        public class Zone
        {
            public string Id { get; set; } = "";

            [AthenaRelation("events", nameof(Id), nameof(Event.Id), AllowFullScan = true)] // small dictionary table
            public List<Event> Events { get; set; } = [];
        }
        """,
        new UnjustifiedFullScanAnalyzer(),
        Id);

    [Fact]
    public Task A_relation_that_does_not_allow_a_full_scan_is_not_reported() => AnalyzerHarness.AssertAsync(
        Entities + """
        public class Zone
        {
            public string Id { get; set; } = "";

            [AthenaRelation("events", nameof(Id), nameof(Event.Id), AllowFullScan = false)]
            public List<Event> Events { get; set; } = [];

            [AthenaRelation("events", nameof(Id), nameof(Event.Id))]
            public List<Event> Others { get; set; } = [];
        }
        """,
        new UnjustifiedFullScanAnalyzer(),
        Id);
}
