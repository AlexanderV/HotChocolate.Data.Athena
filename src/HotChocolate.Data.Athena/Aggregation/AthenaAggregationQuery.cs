using System.Linq.Expressions;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Data.Projections.Context;
using HotChocolate.Execution.Processing;
using HotChocolate.Language;
using HotChocolate.Resolvers;

namespace HotChocolate.Data.Athena;

/// <summary>
/// An aggregation that is shaped by the arguments and the selection set of a
/// <see cref="UseAthenaAggregationAttribute{T}"/> field.
/// </summary>
public sealed class AthenaAggregationQuery<T> where T : class
{
    private readonly Func<AthenaQueryDefinition, AthenaPrestoExecutable<AthenaAggregateRow>> _createExecutable;
    private readonly AthenaQueryDefinition _query;
    private readonly Action<AthenaSettings>? _settings;

    internal AthenaAggregationQuery(
        AthenaQueryDefinition query,
        Func<AthenaQueryDefinition, AthenaPrestoExecutable<AthenaAggregateRow>> createExecutable,
        Action<AthenaSettings>? settings = null)
    {
        _query = query;
        _createExecutable = createExecutable;
        _settings = settings;
    }

    /// <summary>
    /// Changes the settings of this query: the last layer, after the settings of the entity and of the field.
    /// </summary>
    public AthenaAggregationQuery<T> WithSettings(Action<AthenaSettings> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        return new AthenaAggregationQuery<T>(_query, _createExecutable, _settings + configure);
    }

    /// <summary>
    /// Restricts the source rows with <c>column = value</c>. The client cannot weaken this predicate.
    /// </summary>
    public AthenaAggregationQuery<T> Where<TValue>(Expression<Func<T, TValue>> property, TValue value)
        => With(_query.WhereEquals(AthenaEntityMap.For<T>().GetColumn(property), value));

    /// <summary>
    /// Restricts the source rows unless the <c>where</c> of the client names one of the columns the predicate reads (GQL-13).
    /// </summary>
    public AthenaAggregationQuery<T> WhereByDefault(Expression<Func<T, bool>> predicate) => With(_query.WhereByDefault(predicate));

    /// <summary>
    /// Restricts the source rows with <c>column IN (values)</c>. The client cannot weaken this predicate.
    /// </summary>
    public AthenaAggregationQuery<T> WhereIn<TValue>(Expression<Func<T, TValue>> property, IEnumerable<TValue> values)
        => With(_query.WhereIn(AthenaEntityMap.For<T>().GetColumn(property), values.Cast<object?>().ToArray()));

    /// <summary>
    /// Reads only the newest row of every <paramref name="key"/>: the current state of a table that stores each change of a
    /// record. The <c>where</c> of the client chooses the rows to pick from, see <see cref="AthenaAggregateBuilder{TSource, TResult}.LatestBy{TKey, TOrder}"/>.
    /// </summary>
    public AthenaAggregationQuery<T> LatestBy<TKey, TOrder>(
        Expression<Func<T, TKey>> key,
        Expression<Func<T, TOrder>> orderBy,
        bool descending = true)
    {
        var map = AthenaEntityMap.For<T>();

        return With(_query.LatestBy(map.GetColumn(key), map.GetColumn(orderBy), descending));
    }

    /// <summary>Adds a column to the key of <see cref="LatestBy{TKey, TOrder}"/>.</summary>
    public AthenaAggregationQuery<T> LatestKey<TKey>(Expression<Func<T, TKey>> key)
        => With(_query.LatestKey(AthenaEntityMap.For<T>().GetColumn(key)));

    /// <summary>Adds a column that orders the rows of one key when the ones before it are equal.</summary>
    public AthenaAggregationQuery<T> LatestThenBy<TOrder>(Expression<Func<T, TOrder>> orderBy, bool descending = true)
        => With(_query.LatestThenBy(AthenaEntityMap.For<T>().GetColumn(orderBy), descending));

    /// <summary>Keeps the picked rows that satisfy <paramref name="condition"/>, e.g. the ones that are not deleted.</summary>
    /// <exception cref="NotSupportedException">A part of the condition has no translation into SQL.</exception>
    public AthenaAggregationQuery<T> WhereLatest(Expression<Func<T, bool>> condition)
        => With(_query.WhereLatest(AthenaPredicateTranslator.ToSql(condition, AthenaEntityMap.For<T>())));

    /// <summary>Allows the query to run without a predicate on a partition column.</summary>
    public AthenaAggregationQuery<T> AllowFullScan() => With(_query with { AllowFullScan = true });

    /// <summary>Runs the query in <paramref name="workGroup"/> instead of the configured workgroup.</summary>
    public AthenaAggregationQuery<T> WithWorkGroup(string workGroup) => With(_query with { WorkGroup = workGroup });

    /// <summary>Limits the time the query may take altogether, see <see cref="AthenaOptions.TotalTimeout"/>.</summary>
    public AthenaAggregationQuery<T> WithTimeout(TimeSpan timeout)
        => timeout > TimeSpan.Zero
            ? With(_query with { Timeout = timeout })
            : throw new ArgumentOutOfRangeException(nameof(timeout), "The timeout has to be positive.");

    /// <summary>Sets the biggest <c>skip</c> instead of <see cref="AthenaOptions.MaxOffset"/>.</summary>
    public AthenaAggregationQuery<T> WithMaxOffset(int maxOffset)
        => maxOffset >= 0
            ? With(_query with { MaxOffset = maxOffset })
            : throw new ArgumentOutOfRangeException(nameof(maxOffset), "The limit must not be negative.");

    public Task<IReadOnlyList<AthenaAggregateRow>> ExecuteAsync(CancellationToken cancellationToken = default)
        => ExecuteAsync(null, cancellationToken);

    internal async Task<IReadOnlyList<AthenaAggregateRow>> ExecuteAsync(
        Func<AthenaPrestoExecutable<AthenaAggregateRow>, AthenaPrestoExecutable<AthenaAggregateRow>>? change,
        CancellationToken cancellationToken)
    {
        var executable = _createExecutable(_query);

        if (_settings is not null)
        {
            executable = executable.WithSettings(_settings);
        }

        if (change is not null)
        {
            executable = change(executable);
        }

        var result = await executable.ToResultSetAsync(cancellationToken);

        return result.Rows
            .Select(row => new AthenaAggregateRow(
                result.Columns
                    .Select((column, i) => (column, value: i < row.Count ? row[i] : null))
                    .ToDictionary(x => x.column, x => x.value, StringComparer.OrdinalIgnoreCase),
                executable.Options.NonFiniteNumberHandling))
            .ToArray();
    }

    private AthenaAggregationQuery<T> With(AthenaQueryDefinition query) => new(query, _createExecutable, _settings);

    /// <summary>Changes the statement before it runs.</summary>
    internal AthenaAggregationQuery<T> Revise(Func<AthenaQueryDefinition, AthenaQueryDefinition> change) => With(change(_query));

    /// <summary>Restricts the source rows with <c>column IN (values)</c>.</summary>
    internal AthenaAggregationQuery<T> WhereIn(AthenaColumn column, IReadOnlyCollection<object?> values) => With(_query.WhereIn(column, values));

    /// <summary>Restricts the source rows with <c>(a, b) IN ((1, 'x'), (2, 'y'))</c>.</summary>
    internal AthenaAggregationQuery<T> WhereInTuples(IReadOnlyList<AthenaColumn> columns, IReadOnlyCollection<AthenaKeyTuple> tuples)
        => With(_query.WhereInTuples(columns, tuples));

    /// <summary>
    /// Computes the aggregates of the rows of every value of <paramref name="columns"/> instead of those of all the rows: the
    /// values come first in the result, under <paramref name="aliases"/>, and the groups are told apart by them (MIX-03). The
    /// statement may be split by the values of a list it has, a group is in one part only.
    /// </summary>
    internal AthenaAggregationQuery<T> PerGroup(IReadOnlyList<AthenaColumn> columns, IReadOnlyList<string> aliases)
        => With(_query with
        {
            Columns = [.. columns.Select((column, i) => $"{column.ValueSql} AS {Quote(aliases[i])}"), .. _query.Columns],
            GroupBy = [.. columns.Select(column => column.ValueSql), .. _query.GroupBy],
            IsGroupedByInList = true
        });

    /// <summary>
    /// The aggregates of no rows, as a group: what the engine answers for an aggregation without keys over no rows. The counts
    /// are 0, the rest is null.
    /// </summary>
    internal AthenaAggregateRow EmptyRow()
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in _query.Columns)
        {
            var at = item.LastIndexOf(" AS ", StringComparison.Ordinal);
            var alias = item[(at + 4)..].Trim('"').Replace("\"\"", "\"", StringComparison.Ordinal);

            values[alias] = item.StartsWith("count(", StringComparison.Ordinal)
                || item.StartsWith("count_if(", StringComparison.Ordinal)
                || item.StartsWith("approx_distinct(", StringComparison.Ordinal)
                ? "0"
                : null;
        }

        return new AthenaAggregateRow(values);
    }

    /// <summary>
    /// Adds the select items, the grouping, <c>HAVING</c>, <c>ORDER BY</c> and paging the request asks for.
    /// </summary>
    internal static AthenaQueryDefinition Shape(
        IResolverContext context,
        AthenaQueryDefinition query,
        AthenaColumnGuard guard,
        AthenaOptions options)
    {
        // A masked column is grouped and aggregated by its masked value.
        var columns = AthenaAggregateSchema.Columns(typeof(T)).Select(guard.Mask).ToArray();
        var byProperty = columns.ToDictionary(AthenaAggregateSchema.Id);
        var byField = columns.ToDictionary(AthenaAggregateSchema.FieldName);
        var byEnum = columns.ToDictionary(AthenaAggregateSchema.EnumName);

        // What the server allows is in the schema of the field; the rest of its settings is applied here.
        var model = context.Selection.Field.Features.Get<AthenaAggregationModel>()
            ?? throw new InvalidOperationException(
                $"The field `{context.Selection.Field.Name}` is not an aggregation: it needs [UseAthenaAggregation<{typeof(T).Name}>].");

        var groupBy = Argument<IReadOnlyList<string>?>(context, "groupBy");
        var buckets = Argument<IReadOnlyList<AthenaTimeBucket>?>(context, "timeBuckets");
        var element = Argument<string?>(context, "groupByElement");
        var sets = Argument<IReadOnlyList<IReadOnlyList<string>>?>(context, "groupingSets");
        var mode = Argument<AthenaGroupingMode?>(context, "grouping") ?? AthenaGroupingMode.Default;

        if (sets is not null)
        {
            if (mode != AthenaGroupingMode.Default)
            {
                throw new GraphQLException("`groupingSets` and `grouping` both set subtotals: use one of them.");
            }

            if (element is not null)
            {
                throw new GraphQLException("`groupingSets` cannot be combined with `groupByElement`.");
            }

            if (model.MaxGroupingSets > 0 && sets.Count > model.MaxGroupingSets)
            {
                throw new GraphQLException($"`groupingSets` has {sets.Count} sets, `{context.Selection.Field.Name}` allows {model.MaxGroupingSets}.");
            }
        }

        // An empty `groupBy` asks for the totals, only a request that names no keys at all gets the default ones.
        var plain = (groupBy is null && buckets is null && element is null && sets is null ? model.DefaultKeys.Select(AthenaAggregateSchema.Id) : groupBy ?? [])
            .Concat((sets ?? []).SelectMany(set => set).Where(name => buckets?.Any(b => b.Field == name) != true))
            .Select(name => byProperty[name])
            .Distinct()
            .ToArray();

        // The elements of an array are read as rows; the array is the one the current user sees.
        var elementColumn = element is null
            ? null
            : guard.Mask(AthenaAggregateSchema.ArrayColumns(typeof(T)).First(c => c.Property.Name == element));

        // The buckets come first: with ROLLUP the subtotals are then per bucket.
        var keys = GetBuckets(buckets ?? [], model, byProperty, plain)
            .Concat(plain.Select(column => new Key(column, column.ValueSql)))
            .Concat(elementColumn is null ? [] : [new Key(elementColumn, AthenaQueryDefinition.ElementAlias)])
            .ToArray();

        if (model.MaxGroupKeys > 0 && keys.Length > model.MaxGroupKeys)
        {
            throw new GraphQLException(
                $"The rows are grouped by {keys.Length} keys, `{context.Selection.Field.Name}` allows {model.MaxGroupKeys}.");
        }

        foreach (var key in keys)
        {
            guard.Demand(key.Column, AthenaColumnUsage.Group);
        }

        var items = keys.Select(k => $"{k.Sql} AS {Quote(AthenaAggregateSchema.KeyAlias(k.Column))}").ToList();
        var entityMap = AthenaEntityMap.For<T>();
        var filtered = 0;

        // The condition on the field of a function: the rows the function sees, and the suffix of its column.
        (string? Condition, string Suffix) Where(Selection selection)
        {
            var suffix = AthenaFieldFilters.Suffix(selection, context);

            if (suffix.Length == 0)
            {
                return (null, suffix);
            }

            if (!model.HasFieldFilters)
            {
                throw new GraphQLException($"`{selection.Field.Name}` takes no `where`: the conditions on the fields are not allowed here.");
            }

            if (model.MaxFieldFilters > 0 && ++filtered > model.MaxFieldFilters)
            {
                throw AthenaFilterLimits.TooComplex(
                    $"More than {model.MaxFieldFilters} fields have a `where`, `{context.Selection.Field.Name}` allows {model.MaxFieldFilters}.");
            }

            return (AthenaFieldFilters.Condition(context, selection, entityMap, guard, options), suffix);
        }

        // Only the aggregates of the selection set are computed.
        foreach (var selected in context.GetSelectedField().GetFields())
        {
            if (selected.Field.Name == "rolledUp")
            {
                // A key is aggregated away in a row only when the rows are grouped into subtotals.
                var subtotals = mode != AthenaGroupingMode.Default || sets is not null;

                foreach (var field in selected.GetFields())
                {
                    if (byField.TryGetValue(field.Field.Name, out var column) && keys.FirstOrDefault(k => k.Column == column) is { } key)
                    {
                        items.Add($"{(subtotals ? $"grouping({key.Sql}) = 1" : "false")} AS {Quote(AthenaAggregateSchema.GroupingAlias(column))}");
                    }
                }
            }
            else if (selected.Field.Name == "count")
            {
                var (condition, suffix) = Where(selected.Selection);

                items.Add($"{AthenaFieldFilters.With("count(*)", condition)} AS {Quote("count" + suffix)}");
            }
            else if (AthenaAggregateSchema.FunctionOfField(selected.Field.Name) is { } function)
            {
                var percentile = function == AthenaAggregateFunction.ApproxPercentile
                    ? GetPercentile(context, selected.Selection)
                    : AthenaAggregateSchema.DefaultPercentile;

                foreach (var field in selected.GetFields())
                {
                    if (!byField.TryGetValue(field.Field.Name, out var column))
                    {
                        continue;
                    }

                    guard.Demand(column, AthenaColumnUsage.Aggregate);

                    var (condition, suffix) = Where(field.Selection);

                    if (AthenaAggregateSchema.NeedsBy(function))
                    {
                        var by = GetBy(context, field.Selection, byEnum) ?? throw new GraphQLException($"`{field.Field.Name}` needs `by`: the field that picks the row.");
                        guard.Demand(by, AthenaColumnUsage.Aggregate);
                        items.Add($"{AthenaFieldFilters.With(AthenaAggregateSchema.BySql(function, column, by), condition)} AS {Quote(AthenaAggregateSchema.ByAlias(function, column, by) + suffix)}");
                    }
                    else if (AthenaAggregateSchema.Collects(function))
                    {
                        items.Add(GetCollected(context, field.Selection, function, column, byEnum, model, guard, condition, suffix));
                    }
                    else if (function == AthenaAggregateFunction.MapAgg)
                    {
                        items.Add(GetMap(context, field.Selection, column, byEnum, model, guard, condition, suffix));
                    }
                    else
                    {
                        items.Add($"{AthenaFieldFilters.With(AthenaAggregateSchema.Sql(function, column, percentile), condition)} AS {Quote(AthenaAggregateSchema.Alias(function, column, percentile) + suffix)}");
                    }
                }
            }
        }

        if (items.Count == 0)
        {
            // Nothing but __typename was selected, the groups still have to be counted.
            items.Add($"count(*) AS {Quote("count")}");
        }

        var groupingSets = sets is null ? null : GetSets(sets, keys, byProperty);

        var having = (Argument<IReadOnlyList<AthenaAggregateCondition>?>(context, "having") ?? [])
            .SelectMany(condition => GetConditions(condition, byProperty, guard))
            .ToArray();

        if (AthenaFilterLimits.For(context, options).MaxPredicates is { } maxPredicates
            && having.Length > maxPredicates)
        {
            throw AthenaFilterLimits.TooComplex($"`having` has more than {maxPredicates} conditions.");
        }

        var orderBy = (Argument<IReadOnlyList<AthenaAggregateOrder>?>(context, "order") ?? [])
            .Select(order => GetOrder(order, byProperty, keys, guard))
            .ToArray();

        return query with
        {
            Columns = items.Distinct().ToArray(),
            GroupBy = keys.Select(k => k.Sql).ToArray(),
            GroupingMode = mode,
            GroupingSets = groupingSets,
            Having = having,
            OrderByExpressions = orderBy,
            Unnest = elementColumn is null
                ? query.Unnest
                : query.Unnest is null
                    ? new AthenaUnnest(elementColumn.Sql, false)
                    : throw new GraphQLException("`groupByElement` cannot be used: the entity unnests an array already."),
            IsAggregate = true,
            Skip = Argument<int?>(context, "skip"),
            Take = Argument<int?>(context, "take")
        };
    }

    // The key of every name in every set: the bucket of a column that has one, the column otherwise.
    private static IReadOnlyList<IReadOnlyList<string>> GetSets(
        IReadOnlyList<IReadOnlyList<string>> sets,
        Key[] keys,
        Dictionary<string, AthenaColumn> byProperty)
    {
        var result = sets
            .Select(set => (IReadOnlyList<string>)set
                .Select(name => keys.First(k => k.Column == byProperty[name]).Sql)
                .Distinct()
                .ToArray())
            .DistinctBy(set => string.Join('\0', set.Order(StringComparer.Ordinal)))
            .ToArray();

        foreach (var key in keys.Where(k => result.All(set => !set.Contains(k.Sql))))
        {
            throw new GraphQLException(
                $"`{AthenaAggregateSchema.EnumName(key.Column)}` is a key of the groups but is in none of the `groupingSets`.");
        }

        return result;
    }

    // An argument the server took away from the field is not there to be read.
    private static TValue? Argument<TValue>(IResolverContext context, string name)
        => context.Selection.Field.Arguments.ContainsField(name) ? context.ArgumentValue<TValue?>(name) : default;

    /// <summary>The keys of <c>timeBuckets</c>: the start of the bucket a value falls into.</summary>
    private static IEnumerable<Key> GetBuckets(
        IReadOnlyList<AthenaTimeBucket> buckets,
        AthenaAggregationModel model,
        Dictionary<string, AthenaColumn> byProperty,
        AthenaColumn[] plain)
    {
        var seen = new HashSet<AthenaColumn>();

        foreach (var bucket in buckets)
        {
            var column = byProperty[bucket.Field];
            var name = AthenaAggregateSchema.EnumName(column);

            if (plain.Contains(column))
            {
                throw new GraphQLException($"`{name}` is both in `groupBy` and in `timeBuckets`.");
            }

            if (!seen.Add(column))
            {
                throw new GraphQLException($"`timeBuckets` has `{name}` more than once.");
            }

            var value = column.ValueSql;

            if (AthenaAggregateSchema.IsDate(column))
            {
                if (bucket.Unit is AthenaTimeUnit.Minute or AthenaTimeUnit.Hour)
                {
                    throw new GraphQLException(
                        $"`timeBuckets`: a date cannot be grouped by `{bucket.Unit.ToString().ToUpperInvariant()}`, `{name}` is a date.");
                }

                if (bucket.TimeZone is not null)
                {
                    throw new GraphQLException($"`timeBuckets`: a date has no time zone, `{name}` is a date.");
                }
            }
            else if ((bucket.TimeZone ?? model.DefaultTimeZone) is { } zone)
            {
                if (model.TimeZones is { } allowed)
                {
                    if (!allowed.Contains(zone))
                    {
                        throw new GraphQLException(
                            $"`timeBuckets`: the time zone is not allowed here. Use one of: {string.Join(", ", allowed)}.");
                    }
                }
                else if (!AthenaTimeZone.IsKnown(zone))
                {
                    throw new GraphQLException(
                        "`timeBuckets`: the time zone is not known. Use a name like `Europe/Kyiv`, an offset like `+02:00` or `UTC`.");
                }

                value = $"{value} AT TIME ZONE {PrestoSqlFormatter.FormatValue(zone)}";
            }

            yield return new Key(column, $"date_trunc('{bucket.Unit.ToString().ToLowerInvariant()}', {value})");
        }
    }

    /// <summary>The argument of a selected field, a literal or the value of a variable; <c>null</c> when the field has none.</summary>
    private static IValueNode? GetArgument(IResolverContext context, Selection selection, string name)
    {
        foreach (var node in selection.SyntaxNodes)
        {
            if (node.Node.Arguments.FirstOrDefault(a => a.Name.Value == name) is { } argument)
            {
                return argument.Value is VariableNode variable
                    ? context.Variables.GetValue<IValueNode>(variable.Name.Value)
                    : argument.Value;
            }
        }

        return null;
    }

    /// <summary>The argument <c>by</c> of a field of <c>minBy</c> or <c>maxBy</c>: the column that picks the row.</summary>
    private static AthenaColumn? GetBy(IResolverContext context, Selection selection, Dictionary<string, AthenaColumn> byEnum)
        => GetArgument(context, selection, "by") is EnumValueNode name && byEnum.TryGetValue(name.Value, out var column) ? column : null;

    /// <summary>The select item of a field of <c>mapAgg</c>: the values of the column by the values of <c>key</c>.</summary>
    private static string GetMap(
        IResolverContext context,
        Selection selection,
        AthenaColumn column,
        Dictionary<string, AthenaColumn> byEnum,
        AthenaAggregationModel model,
        AthenaColumnGuard guard,
        string? condition,
        string suffix)
    {
        var key = GetArgument(context, selection, "key") is EnumValueNode name && byEnum.TryGetValue(name.Value, out var keyColumn)
            ? keyColumn
            : throw new GraphQLException($"`{selection.Field.Name}` needs `key`: the field whose values are the keys.");

        guard.Demand(key, AthenaColumnUsage.Aggregate);

        var limit = GetArgument(context, selection, "limit") is IntValueNode number ? number.ToInt32() : model.MaxCollected;

        if (limit < 1 || limit > model.MaxCollected)
        {
            throw new GraphQLException($"`limit` of `{selection.Field.Name}` has to be within [1, {model.MaxCollected}].");
        }

        return $"{AthenaAggregateSchema.MapSql(column, key, limit, condition)} AS {Quote(AthenaAggregateSchema.MapAlias(column, key, limit) + suffix)}";
    }

    /// <summary>The select item of a field of <c>arrayAgg</c> or <c>listAgg</c>.</summary>
    private static string GetCollected(
        IResolverContext context,
        Selection selection,
        AthenaAggregateFunction function,
        AthenaColumn column,
        Dictionary<string, AthenaColumn> byEnum,
        AthenaAggregationModel model,
        AthenaColumnGuard guard,
        string? condition,
        string suffix)
    {
        var by = GetArgument(context, selection, "orderBy") is EnumValueNode name && byEnum.TryGetValue(name.Value, out var ordered) ? ordered : null;

        if (by is not null)
        {
            guard.Demand(by, AthenaColumnUsage.Aggregate);
        }

        var descending = GetArgument(context, selection, "direction") is EnumValueNode { Value: "DESC" };

        if (function == AthenaAggregateFunction.ArrayAgg)
        {
            var limit = GetArgument(context, selection, "limit") is IntValueNode number ? number.ToInt32() : model.MaxCollected;

            if (limit < 1 || limit > model.MaxCollected)
            {
                throw new GraphQLException($"`limit` of `{selection.Field.Name}` has to be within [1, {model.MaxCollected}].");
            }

            return $"{AthenaAggregateSchema.ArraySql(column, by, descending, limit, condition)} AS {Quote(AthenaAggregateSchema.ArrayAlias(column, by, descending, limit) + suffix)}";
        }

        var separator = GetArgument(context, selection, "separator") is StringValueNode text ? text.Value : ", ";

        if (separator.Length > AthenaAggregateSchema.MaxSeparator)
        {
            throw new GraphQLException($"`separator` of `{selection.Field.Name}` is longer than {AthenaAggregateSchema.MaxSeparator} characters.");
        }

        return $"{AthenaFieldFilters.With(AthenaAggregateSchema.ListSql(column, by, descending, separator), condition)} AS {Quote(AthenaAggregateSchema.ListAlias(column, by, descending, separator) + suffix)}";
    }

    /// <summary>The argument of an <c>approxPercentile</c> selection: a literal or a variable.</summary>
    private static double GetPercentile(IResolverContext context, Selection selection)
    {
        var percentile = AthenaAggregateSchema.DefaultPercentile;

        foreach (var node in selection.SyntaxNodes)
        {
            if (node.Node.Arguments.FirstOrDefault(a => a.Name.Value == "percentile") is { } argument)
            {
                var value = argument.Value is VariableNode variable
                    ? context.Variables.GetValue<IValueNode>(variable.Name.Value)
                    : argument.Value;

                percentile = value switch
                {
                    FloatValueNode number => number.ToDouble(),
                    IntValueNode number => number.ToDouble(),
                    _ => percentile
                };
            }
        }

        return CheckPercentile(percentile, "approxPercentile");
    }

    private static double CheckPercentile(double percentile, string argument)
        => AthenaAggregateSchema.IsPercentile(percentile)
            ? percentile
            : throw new GraphQLException($"`{argument}`: the percentile has to be within [0, 1].");

    private static IEnumerable<string> GetConditions(
        AthenaAggregateCondition condition,
        Dictionary<string, AthenaColumn> byProperty,
        AthenaColumnGuard guard)
    {
        var expression = GetExpression(condition.Function, condition.Field, condition.Percentile, byProperty, "having", guard);

        (string Symbol, double? Value)[] comparisons =
        [
            ("=", condition.Eq), ("<>", condition.Neq), (">", condition.Gt),
            (">=", condition.Gte), ("<", condition.Lt), ("<=", condition.Lte)
        ];

        foreach (var (symbol, value) in comparisons)
        {
            if (value is not null)
            {
                yield return $"{expression} {symbol} {PrestoSqlFormatter.FormatValue(value)}";
            }
        }
    }

    private static string GetOrder(
        AthenaAggregateOrder order,
        Dictionary<string, AthenaColumn> byProperty,
        Key[] keys,
        AthenaColumnGuard guard)
    {
        string expression;

        if (order.Element is not null)
        {
            var array = keys.FirstOrDefault(k => AthenaAggregateSchema.ElementType(k.Column) is not null && k.Column.Property.Name == order.Element);

            expression = array?.Sql
                ?? throw new GraphQLException($"`order` uses the element `{order.Element}`, which is not the `groupByElement`.");
        }
        else if (order.Key is not null)
        {
            var column = byProperty[order.Key];

            if (keys.FirstOrDefault(k => k.Column == column) is not { } key)
            {
                throw new GraphQLException(
                    $"`order` uses the key `{AthenaAggregateSchema.EnumName(column)}`, which is not part of `groupBy` or `timeBuckets`.");
            }

            expression = key.Sql;
        }
        else if (order.Function is { } function)
        {
            expression = GetExpression(function, order.Field, order.Percentile, byProperty, "order", guard);
        }
        else
        {
            throw new GraphQLException("An item of `order` needs `key` or `function`.");
        }

        var nulls = order.Nulls switch
        {
            AthenaNullOrder.First => " NULLS FIRST",
            AthenaNullOrder.Last => " NULLS LAST",
            _ => string.Empty
        };

        return $"{expression} {(order.Direction == AthenaSortDirection.Desc ? "DESC" : "ASC")}{nulls}";
    }

    private static string GetExpression(
        AthenaAggregateFunction function,
        string? field,
        double? percentile,
        Dictionary<string, AthenaColumn> byProperty,
        string argument,
        AthenaColumnGuard guard)
    {
        if (percentile is not null && function != AthenaAggregateFunction.ApproxPercentile)
        {
            throw new GraphQLException($"`{argument}`: `percentile` is only for `APPROX_PERCENTILE`.");
        }

        if (function == AthenaAggregateFunction.Count)
        {
            return AthenaAggregateSchema.Sql(function, null);
        }

        if (argument == "having" && AthenaAggregateSchema.IsBooleanResult(function))
        {
            throw new GraphQLException($"`having`: the function `{function}` gives true or false, which has no number to compare with.");
        }

        if (field is null)
        {
            throw new GraphQLException($"`{argument}` with the function `{function}` requires `field`.");
        }

        var column = byProperty[field];
        guard.Demand(column, AthenaColumnUsage.Aggregate);

        if (!AthenaAggregateSchema.Supports(function, column))
        {
            throw new GraphQLException(
                $"`{argument}`: the function `{function}` needs a numeric field, `{AthenaAggregateSchema.EnumName(column)}` is not.");
        }

        return AthenaAggregateSchema.Sql(
            function,
            column,
            CheckPercentile(percentile ?? AthenaAggregateSchema.DefaultPercentile, argument));
    }

    /// <summary>A key of the grouping: a column, or the bucket of a column.</summary>
    private sealed record Key(AthenaColumn Column, string Sql);

    private static string Quote(string alias) => PrestoSqlFormatter.QuoteIdentifier(alias);
}
