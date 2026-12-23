namespace HotChocolate.Data.Athena.Analyzers.Tests;

/// <summary>ATHENA002: SQL text that the library takes as written by the developer is not built from values.</summary>
public class BuiltSqlTests
{
    private const string Id = AthenaDiagnostics.BuiltSqlId;

    private const string Spend = """
        public class Spend
        {
            public string? Customer { get; set; }
            public decimal Total { get; set; }
        }

        """;

    private static Task Check(string members)
        => AnalyzerHarness.AssertAsync(Spend + "public class Query\n{\n" + members + "\n}\n", new BuiltSqlAnalyzer(), Id);

    private static Task CheckEntity(string entity)
        => AnalyzerHarness.AssertAsync(entity, new BuiltSqlAnalyzer(), Id);

    [Fact]
    public Task An_interpolated_value_in_the_sql_of_a_resolver_is_reported() => Check("""
        public AthenaPrestoExecutable<Spend> Report(IResolverContext context, decimal min)
            => context.AthenaSql<Spend>([|$"SELECT customer, total FROM spend WHERE total > {min}"|]);
        """);

    [Fact]
    public Task An_interpolated_raw_string_is_reported() => Check(""""
        public AthenaPrestoExecutable<Spend> Report(IResolverContext context, string customer)
            => context.AthenaSql<Spend>([|$"""
                SELECT customer, total
                FROM spend
                WHERE customer = '{customer}'
                """|]);
        """");

    [Fact]
    public Task A_concatenated_value_is_reported() => Check("""
        public AthenaPrestoExecutable<Spend> Report(IResolverContext context, string customer)
            => context.AthenaSql<Spend>([|"SELECT customer, total FROM spend WHERE customer = '" + customer + "'"|]);
        """);

    [Fact]
    public Task A_formatted_value_is_reported() => Check("""
        public AthenaPrestoExecutable<Spend> Report(IResolverContext context, string customer)
            => context.AthenaSql<Spend>([|string.Format("SELECT customer, total FROM spend WHERE customer = '{0}'", customer)|]);
        """);

    [Fact]
    public Task A_concatenation_by_string_concat_is_reported() => Check("""
        public AthenaPrestoExecutable<Spend> Report(IResolverContext context, string customer)
            => context.AthenaSql<Spend>([|string.Concat("SELECT customer, total FROM spend WHERE customer = ", customer)|]);
        """);

    [Fact]
    public Task A_property_or_a_call_in_a_hole_is_reported() => Check("""
        public string Name => "x";

        public AthenaPrestoExecutable<Spend> Report(IResolverContext context)
            => context.AthenaSql<Spend>([|$"SELECT customer, total FROM spend WHERE customer = '{Name}' AND total > {Math.Abs(1)}"|]);
        """);

    [Fact]
    public Task The_query_factory_is_checked_too() => AnalyzerHarness.AssertAsync(
        Spend + """
        public class Report(IAthenaQueryFactory factory)
        {
            public AthenaPrestoExecutable<Spend> Get(decimal min)
                => factory.Sql<Spend>([|$"SELECT customer, total FROM spend WHERE total > {min}"|]);
        }
        """,
        new BuiltSqlAnalyzer(),
        Id);

    [Fact]
    public Task A_variable_that_holds_an_interpolation_is_reported_where_it_is_passed() => Check("""
        public AthenaPrestoExecutable<Spend> Report(IResolverContext context, decimal min)
        {
            var sql = $"SELECT customer, total FROM spend WHERE total > {min}";
            return context.AthenaSql<Spend>([|sql|]);
        }
        """);

    [Fact]
    public Task A_variable_that_holds_a_concatenation_is_reported_where_it_is_passed() => Check("""
        public AthenaPrestoExecutable<Spend> Report(IResolverContext context, string customer)
        {
            string sql = "SELECT customer, total FROM spend WHERE customer = '" + customer + "'";
            return context.AthenaSql<Spend>([|sql|]);
        }
        """);

    [Fact]
    public Task Places_and_values_are_not_reported() => Check("""
        public AthenaPrestoExecutable<Spend> Report(IResolverContext context, decimal min, string customer)
            => context.AthenaSql<Spend>("SELECT customer, total FROM spend WHERE total > {0} AND customer = {1}", min, customer);
        """);

    [Fact]
    public Task An_interpolation_among_the_values_is_not_reported() => Check("""
        public AthenaPrestoExecutable<Spend> Report(IResolverContext context, int min)
            => context.AthenaSql<Spend>("SELECT customer, total FROM spend WHERE customer = {0}", $"{min}-x");
        """);

    [Fact]
    public Task An_interpolation_without_holes_is_not_reported() => Check("""
        public AthenaPrestoExecutable<Spend> Report(IResolverContext context)
            => context.AthenaSql<Spend>($"SELECT customer, total FROM spend WHERE total > {{0}}", 5);
        """);

    [Fact]
    public Task Holes_that_are_constants_are_not_reported() => Check("""
        private const string Table = "spend";

        public AthenaPrestoExecutable<Spend> Report(IResolverContext context)
            => context.AthenaSql<Spend>($"SELECT customer, total FROM {Table} WHERE total > 5 -- {nameof(Spend)}");
        """);

    [Fact]
    public Task A_static_readonly_text_in_a_hole_is_not_reported() => Check("""
        private static readonly string s_columns = "customer, total";

        public AthenaPrestoExecutable<Spend> Report(IResolverContext context)
            => context.AthenaSql<Spend>("SELECT " + s_columns + " FROM spend");
        """);

    [Fact]
    public Task A_static_readonly_text_in_an_interpolation_that_is_joined_is_not_reported() => Check("""
        private static readonly string s_columns = "customer, total";

        public AthenaPrestoExecutable<Spend> Report(IResolverContext context)
            => context.AthenaSql<Spend>("SELECT " + $"{s_columns}" + " FROM spend");
        """);

    [Fact]
    public Task A_concatenation_of_constants_is_not_reported() => Check("""
        private const string Select = "SELECT customer, total ";

        public AthenaPrestoExecutable<Spend> Report(IResolverContext context)
            => context.AthenaSql<Spend>(Select + "FROM spend " + "WHERE total > 5");
        """);

    [Fact]
    public Task A_format_of_constants_is_not_reported() => Check("""
        public AthenaPrestoExecutable<Spend> Report(IResolverContext context)
            => context.AthenaSql<Spend>(string.Format("SELECT customer, total FROM {0}", "spend"));
        """);

    [Fact]
    public Task A_plain_raw_string_is_not_reported() => Check(""""
        public AthenaPrestoExecutable<Spend> Report(IResolverContext context)
            => context.AthenaSql<Spend>("""
                SELECT customer, total
                FROM spend
                WHERE total > {0}
                """, 5);
        """");

    [Fact]
    public Task A_variable_that_holds_a_literal_is_not_reported() => Check("""
        public AthenaPrestoExecutable<Spend> Report(IResolverContext context)
        {
            var sql = "SELECT customer, total FROM spend";
            return context.AthenaSql<Spend>(sql);
        }
        """);

    [Fact]
    public Task A_join_of_values_is_reported() => Check("""
        public AthenaPrestoExecutable<Spend> Report(IResolverContext context, string[] names)
            => context.AthenaSql<Spend>([|"SELECT customer, total FROM spend WHERE customer IN (" + string.Join(", ", names) + ")"|]);
        """);

    [Fact]
    public Task A_join_as_the_whole_text_is_reported() => Check("""
        public AthenaPrestoExecutable<Spend> Report(IResolverContext context, string[] parts)
            => context.AthenaSql<Spend>([|string.Join(" ", parts)|]);
        """);

    [Fact]
    public Task A_method_of_the_application_that_is_called_Format_is_not_followed() => Check("""
        public static class Text
        {
            public static string Format(string sql, string value) => sql;
        }

        public AthenaPrestoExecutable<Spend> Report(IResolverContext context, string customer)
            => context.AthenaSql<Spend>(Text.Format("SELECT customer, total FROM spend WHERE customer = {0}", customer));
        """);

    [Fact]
    public Task A_static_readonly_field_of_another_class_is_not_reported() => Check("""
        public static class Columns
        {
            public static readonly string List = "customer, total";
        }

        public AthenaPrestoExecutable<Spend> Report(IResolverContext context)
            => context.AthenaSql<Spend>("SELECT " + Columns.List + " FROM spend");
        """);

    [Fact]
    public Task A_changing_hole_inside_a_joined_interpolation_is_reported() => Check("""
        private static readonly string s_columns = "customer, total";

        public AthenaPrestoExecutable<Spend> Report(IResolverContext context, string order)
            => context.AthenaSql<Spend>([|"SELECT " + $"{s_columns}, {order}" + " FROM spend"|]);
        """);

    [Fact]
    public Task A_static_readonly_text_in_parentheses_is_not_reported() => Check("""
        private static readonly string s_columns = "customer, total";

        public AthenaPrestoExecutable<Spend> Report(IResolverContext context)
            => context.AthenaSql<Spend>($"SELECT {(s_columns)} FROM spend");
        """);

    [Fact]
    public Task A_variable_that_holds_a_parenthesized_interpolation_is_reported() => Check("""
        public AthenaPrestoExecutable<Spend> Report(IResolverContext context, decimal min)
        {
            var sql = ($"SELECT customer, total FROM spend WHERE total > {min}");
            return context.AthenaSql<Spend>([|sql|]);
        }
        """);

    [Fact]
    public Task A_variable_that_holds_a_doubly_parenthesized_concatenation_is_reported() => Check("""
        public AthenaPrestoExecutable<Spend> Report(IResolverContext context, string customer)
        {
            var sql = (("SELECT customer, total FROM spend WHERE customer = '" + customer + "'"));
            return context.AthenaSql<Spend>([|sql|]);
        }
        """);

    [Fact]
    public Task A_parenthesized_interpolation_is_reported() => Check("""
        public AthenaPrestoExecutable<Spend> Report(IResolverContext context, decimal min)
            => context.AthenaSql<Spend>(([|$"SELECT customer, total FROM spend WHERE total > {min}"|]));
        """);

    [Fact]
    public Task A_variable_that_is_copied_from_another_is_not_followed() => Check("""
        public AthenaPrestoExecutable<Spend> Report(IResolverContext context, decimal min)
        {
            var built = $"SELECT customer, total FROM spend WHERE total > {min}";
            var sql = built;
            return context.AthenaSql<Spend>(sql);
        }
        """);

    [Fact]
    public Task A_static_field_that_is_not_readonly_is_not_fixed() => Check("""
        private static string s_table = "spend";

        public AthenaPrestoExecutable<Spend> Report(IResolverContext context)
            => context.AthenaSql<Spend>([|$"SELECT customer, total FROM {s_table}"|]);
        """);

    [Fact]
    public Task An_instance_field_that_is_readonly_is_not_fixed() => Check("""
        private readonly string _table = "spend";

        public AthenaPrestoExecutable<Spend> Report(IResolverContext context)
            => context.AthenaSql<Spend>([|$"SELECT customer, total FROM {_table}"|]);
        """);

    [Fact]
    public Task A_named_argument_is_checked_too() => Check("""
        public AthenaPrestoExecutable<Spend> Report(IResolverContext context, decimal min)
            => context.AthenaSql<Spend>(parameters: [], sql: [|$"SELECT customer, total FROM spend WHERE total > {min}"|]);
        """);

    [Fact]
    public Task An_attribute_that_names_its_argument_is_checked() => CheckEntity("""
        public class Event
        {
            private const string Column = "name";

            public string Id { get; set; } = "";
            public string? Name { get; set; }

            [AthenaExpression(sql: [|$"upper(\"{Column}\")"|])]
            public string? Upper { get; set; }
        }
        """);

    [Fact]
    public Task An_interpolation_without_holes_in_an_attribute_is_not_reported() => CheckEntity("""
        public class Event
        {
            public string Id { get; set; } = "";
            public string? Name { get; set; }

            [AthenaExpression($"upper(\"name\")")]
            public string? Upper { get; set; }
        }
        """);

    [Fact]
    public Task A_name_and_a_constant_in_one_expression_are_reported() => CheckEntity("""
        public class Event
        {
            private const string Suffix = "x";

            public string Id { get; set; } = "";
            public string? Name { get; set; }

            [AthenaExpression([|$"concat(\"{nameof(Name)}\", '{Suffix}')"|])]
            public string? Label { get; set; }
        }
        """);

    [Fact]
    public Task A_method_of_another_type_with_that_name_is_not_reported() => AnalyzerHarness.AssertAsync(
        """
        public class Other
        {
            public string Sql<T>(string sql) => sql;
            public string Go(int x) => Sql<int>($"SELECT {x}");
        }
        """,
        new BuiltSqlAnalyzer(),
        Id);

    [Fact]
    public Task The_name_of_a_table_is_not_checked_here() => Check("""
        public AthenaPrestoExecutable<Spend> Report(IResolverContext context, string table)
            => context.AthenaQuery<Spend>($"db.{table}");
        """);

    [Fact]
    public Task An_interpolation_with_constant_holes_in_an_expression_is_reported() => CheckEntity("""
        public class Event
        {
            private const string Column = "name";

            public string Id { get; set; } = "";
            public string? Name { get; set; }

            [AthenaExpression([|$"upper(\"{Column}\")"|])]
            public string? Upper { get; set; }
        }
        """);

    [Fact]
    public Task A_plain_expression_is_not_reported() => CheckEntity("""
        public class Event
        {
            public string Id { get; set; } = "";
            public string? Name { get; set; }

            [AthenaExpression("upper(\"name\")")]
            public string? Upper { get; set; }

            [AthenaExpression("round(\"price\" * {rate}, 2)")]
            [AthenaArgument("rate", typeof(decimal), Min = 0.01, Max = 100)]
            public decimal? PriceIn { get; set; }

            public decimal Price { get; set; }

            [AthenaExpression("lower(\"name\") " + "|| 'x'")]
            public string? Lower { get; set; }
        }
        """);

    [Fact]
    public Task An_expression_that_takes_names_from_nameof_is_not_reported() => CheckEntity("""
        public class Event
        {
            public string Id { get; set; } = "";
            public string? Name { get; set; }

            [AthenaExpression($"upper(\"{nameof(Name)}\")")]
            public string? Upper { get; set; }
        }
        """);

    [Fact]
    public Task An_interpolated_predicate_of_a_relation_is_reported() => CheckEntity("""
        public class Event
        {
            public string Id { get; set; } = "";
            public string? Kind { get; set; }
        }

        public class Zone
        {
            private const string Deleted = "true";

            public string Id { get; set; } = "";

            [AthenaRelation("events", nameof(Id), nameof(Event.Id), Predicate = [|$"\"deleted\" = {Deleted}"|])]
            public List<Event> Events { get; set; } = [];
        }
        """);

    [Fact]
    public Task A_plain_predicate_of_a_relation_is_not_reported() => CheckEntity("""
        public class Event
        {
            public string Id { get; set; } = "";
        }

        public class Zone
        {
            public string Id { get; set; } = "";

            [AthenaRelation("events", nameof(Id), nameof(Event.Id), Predicate = "\"deleted\" = false")]
            public List<Event> Events { get; set; } = [];
        }
        """);
}
