using Antlr4.Runtime;
using Antlr4.Runtime.Tree;
using HotChocolate.Data.Athena.Grammar;

namespace HotChocolate.Data.Athena.Antlr;

/// <summary>
/// What a statement reads and calls: its tables and its functions.
/// </summary>
public sealed class AthenaSqlSources
{
    internal AthenaSqlSources(
        IReadOnlySet<string> tables,
        IReadOnlySet<string> functions,
        IReadOnlySet<string> tableFunctions,
        int tableReferences = 0,
        int versionedReferences = 0)
    {
        Tables = tables;
        Functions = functions;
        TableFunctions = tableFunctions;
        TableReferences = tableReferences;
        VersionedReferences = versionedReferences;
    }

    /// <summary>
    /// The tables the statement reads, as they are written, without quotes and in lower case:
    /// <c>zoo_db.analytics_logs</c>. The names of <c>WITH</c> queries are not tables.
    /// </summary>
    public IReadOnlySet<string> Tables { get; }

    /// <summary>
    /// The functions the statement calls, in lower case. Special forms count by their keyword:
    /// <c>cast</c>, <c>try_cast</c>, <c>extract</c>, <c>substring</c>, <c>current_user</c>, …
    /// </summary>
    public IReadOnlySet<string> Functions { get; }

    /// <summary>The table functions the statement reads from: <c>FROM TABLE(f(...))</c>.</summary>
    public IReadOnlySet<string> TableFunctions { get; }

    /// <summary>How many times the statement names a table or the name of a <c>WITH</c> query after <c>FROM</c> or <c>JOIN</c>.</summary>
    internal int TableReferences { get; }

    /// <summary>How many of <see cref="TableReferences"/> read a fixed snapshot: <c>FOR VERSION AS OF</c> (MIX-07).</summary>
    internal int VersionedReferences { get; }

    /// <summary>
    /// Every table of the statement is read at a snapshot that was named, and nothing else is read: the rows cannot change
    /// from one run to the next (MIX-07).
    /// </summary>
    internal bool ReadsFixedSnapshots => TableReferences > 0 && TableReferences == VersionedReferences && TableFunctions.Count == 0;

    /// <summary>
    /// The functions the library itself writes into its statements. They are always allowed, whatever
    /// <see cref="AthenaSqlSourceOptions.AllowedFunctions"/> says.
    /// </summary>
    public static IReadOnlySet<string> BuiltInFunctions { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        // Conversions and conditions.
        "cast", "try_cast", "if", "format", "date", "parse_datetime",

        // Filters.
        "lower", "rtrim", "regexp_like", "is_nan", "is_finite", "nan", "infinity", "contains",
        "cardinality", "any_match", "all_match", "none_match", "map_keys", "map_entries", "slice", "filter", "json_extract_scalar", "current_timestamp", "localtimestamp",
        "year", "quarter", "month", "day", "day_of_week", "hour",

        // Nested values read as JSON.
        "transform", "transform_values", "map_from_entries", "row", "to_hex",

        // Aggregations.
        "count", "sum", "avg", "min", "max", "approx_distinct", "approx_percentile", "grouping", "date_trunc",
        "count_if", "bool_and", "bool_or", "min_by", "max_by", "array_agg", "listagg", "map_agg",
        "stddev_samp", "stddev_pop", "var_samp", "var_pop", "skewness", "kurtosis", "geometric_mean",
        "corr", "covar_pop", "covar_samp", "regr_slope", "regr_intercept",
        "histogram", "numeric_histogram", "width_bucket",
        "array_sort", "unnest", "abs", "floor", "ceil", "sqrt", "round", "power", "greatest", "least", "nullif", "coalesce",

        // The rows of each parent of a relation.
        "row_number", "rank", "dense_rank", "percent_rank", "cume_dist", "ntile", "lag", "lead",

        // Masks.
        "sha256", "to_utf8", "concat", "regexp_replace"
    };

    /// <summary>Reads the tables and functions of <paramref name="sql"/>.</summary>
    /// <exception cref="GraphQLException">The SQL is not a single valid query.</exception>
    public static AthenaSqlSources Read(string sql)
    {
        AthenaSqlSources? sources = null;
        PrestoSqlAntlrProcessor.ValidateAndOptimize(sql, inspect: statement => sources = Read(statement));

        return sources!;
    }

    internal static AthenaSqlSources Read(IParseTree statement)
    {
        var collector = new Collector();
        collector.Visit(statement);

        // A name that a WITH clause defines refers to that query, not to a table.
        collector.Tables.ExceptWith(collector.NamedQueries);

        return new AthenaSqlSources(collector.Tables, collector.Functions, collector.TableFunctions, collector.TableReferences, collector.VersionedReferences);
    }

    /// <summary>The form a name is compared in: without quotes, in lower case, the parts joined with dots.</summary>
    internal static string Normalize(AthenaTable table)
        => string.Join('.', new[] { table.Catalog, table.Database, table.Name }.Where(part => part is not null))
            .ToLowerInvariant();

    private static string Normalize(TrinoParser.QualifiedNameContext name)
        => string.Join('.', name.identifier().Select(Normalize));

    internal static string Normalize(TrinoParser.IdentifierContext identifier)
    {
        var text = identifier.GetText();

        text = text.Length > 1 && text[0] == '"' ? text[1..^1].Replace("\"\"", "\"")
            : text.Length > 1 && text[0] == '`' ? text[1..^1].Replace("``", "`")
            : text;

        return text.ToLowerInvariant();
    }

    private sealed class Collector : TrinoParserBaseVisitor<object?>
    {
        public HashSet<string> Tables { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Functions { get; } = new(StringComparer.Ordinal);

        public HashSet<string> TableFunctions { get; } = new(StringComparer.Ordinal);

        public HashSet<string> NamedQueries { get; } = new(StringComparer.Ordinal);

        public int TableReferences { get; private set; }

        public int VersionedReferences { get; private set; }

        public override object? VisitTableName(TrinoParser.TableNameContext context)
        {
            Tables.Add(Normalize(context.qualifiedName()));
            TableReferences++;

            if (context.queryPeriod()?.rangeType().VERSION_() is not null)
            {
                VersionedReferences++;
            }

            return base.VisitTableName(context);
        }

        public override object? VisitTableArgumentTable(TrinoParser.TableArgumentTableContext context)
        {
            Tables.Add(Normalize(context.qualifiedName()));
            return base.VisitTableArgumentTable(context);
        }

        public override object? VisitNamedQuery(TrinoParser.NamedQueryContext context)
        {
            NamedQueries.Add(Normalize(context.name));
            return base.VisitNamedQuery(context);
        }

        public override object? VisitTableFunctionCall(TrinoParser.TableFunctionCallContext context)
        {
            TableFunctions.Add(Normalize(context.qualifiedName()));
            return base.VisitTableFunctionCall(context);
        }

        public override object? VisitFunctionCall(TrinoParser.FunctionCallContext context)
        {
            Functions.Add(Normalize(context.qualifiedName()));
            return base.VisitFunctionCall(context);
        }

        // The special forms are written with a keyword instead of a name.
        public override object? VisitCast(TrinoParser.CastContext context) => Form(context.Start, base.VisitCast(context));

        public override object? VisitListagg(TrinoParser.ListaggContext context) => Form(context.Start, base.VisitListagg(context));

        public override object? VisitPosition(TrinoParser.PositionContext context) => Form(context.Start, base.VisitPosition(context));

        public override object? VisitTrim(TrinoParser.TrimContext context) => Form(context.Start, base.VisitTrim(context));

        public override object? VisitSubstring(TrinoParser.SubstringContext context) => Form(context.Start, base.VisitSubstring(context));

        public override object? VisitNormalize(TrinoParser.NormalizeContext context) => Form(context.Start, base.VisitNormalize(context));

        public override object? VisitExtract(TrinoParser.ExtractContext context) => Form(context.Start, base.VisitExtract(context));

        public override object? VisitGroupingOperation(TrinoParser.GroupingOperationContext context)
            => Form(context.Start, base.VisitGroupingOperation(context));

        public override object? VisitRowConstructor(TrinoParser.RowConstructorContext context)
        {
            if (context.ROW_() is not null)
            {
                Functions.Add("row");
            }

            return base.VisitRowConstructor(context);
        }

        public override object? VisitJsonExists(TrinoParser.JsonExistsContext context) => Form(context.Start, base.VisitJsonExists(context));

        public override object? VisitJsonValue(TrinoParser.JsonValueContext context) => Form(context.Start, base.VisitJsonValue(context));

        public override object? VisitJsonQuery(TrinoParser.JsonQueryContext context) => Form(context.Start, base.VisitJsonQuery(context));

        public override object? VisitJsonObject(TrinoParser.JsonObjectContext context) => Form(context.Start, base.VisitJsonObject(context));

        public override object? VisitJsonArray(TrinoParser.JsonArrayContext context) => Form(context.Start, base.VisitJsonArray(context));

        public override object? VisitCurrentUser(TrinoParser.CurrentUserContext context) => Form(context.Start, null);

        public override object? VisitCurrentCatalog(TrinoParser.CurrentCatalogContext context) => Form(context.Start, null);

        public override object? VisitCurrentSchema(TrinoParser.CurrentSchemaContext context) => Form(context.Start, null);

        public override object? VisitCurrentPath(TrinoParser.CurrentPathContext context) => Form(context.Start, null);

        public override object? VisitSpecialDateTimeFunction(TrinoParser.SpecialDateTimeFunctionContext context)
            => Form(context.Start, null);

        private object? Form(IToken keyword, object? result)
        {
            Functions.Add(keyword.Text.ToLowerInvariant());
            return result;
        }
    }
}
