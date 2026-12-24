using System.Linq.Expressions;
using System.Reflection;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Data.Projections.Context;
using HotChocolate.Execution.Processing;
using HotChocolate.Language;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;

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
    private readonly AthenaGroupPage? _page;

    internal AthenaAggregationQuery(
        AthenaQueryDefinition query,
        Func<AthenaQueryDefinition, AthenaPrestoExecutable<AthenaAggregateRow>> createExecutable,
        Action<AthenaSettings>? settings = null,
        AthenaGroupPage? page = null)
    {
        _query = query;
        _createExecutable = createExecutable;
        _settings = settings;
        _page = page;
    }

    /// <summary>
    /// Changes the settings of this query: the last layer, after the settings of the entity and of the field.
    /// </summary>
    public AthenaAggregationQuery<T> WithSettings(Action<AthenaSettings> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        return new AthenaAggregationQuery<T>(_query, _createExecutable, _settings + configure, _page);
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

        return AthenaAggregateRow.From(result, executable.Options.NonFiniteNumberHandling);
    }

    /// <summary>
    /// Reads the page of the groups that the arguments <c>first</c> and <c>after</c> of a connection field ask for (MIX-04): the
    /// groups in the order of the field, the cursor of each made of the values it is ordered by, and, when the selection set has
    /// it, the number of all the groups the filter leaves.
    /// </summary>
    /// <exception cref="InvalidOperationException">The field is not a connection: <see cref="AthenaAggregationSettings.Connection"/>.</exception>
    public Task<Connection<AthenaAggregateRow>> ToConnectionAsync(IResolverContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var page = _page ?? throw new InvalidOperationException(
            $"The field `{context.Selection.Field.Name}` is not a connection of groups: set Connection = true in its aggregation settings.");

        var selection = context.GetSelectedField();
        var executable = _createExecutable(_query);

        if (_settings is not null)
        {
            executable = executable.WithSettings(_settings);
        }

        return executable.ReadGroupPageAsync(
            page,
            selection.IsSelected("edges") || selection.IsSelected("nodes") || selection.IsSelected("pageInfo"),
            selection.IsSelected("totalCount"),
            cancellationToken);
    }

    private AthenaAggregationQuery<T> With(AthenaQueryDefinition query) => new(query, _createExecutable, _settings, _page);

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
        => Shape(context, query, guard, options, out _);

    /// <param name="page">What the cursors of a connection of groups are made of (MIX-04); <c>null</c> for a list.</param>
    internal static AthenaQueryDefinition Shape(
        IResolverContext context,
        AthenaQueryDefinition query,
        AthenaColumnGuard guard,
        AthenaOptions options,
        out AthenaGroupPage? page)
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
        var valueBuckets = Argument<IReadOnlyList<AthenaValueBucket>?>(context, "valueBuckets");
        var element = Argument<string?>(context, "groupByElement");
        var sets = Argument<IReadOnlyList<IReadOnlyList<string>>?>(context, "groupingSets");
        var mode = Argument<AthenaGroupingMode?>(context, "grouping") ?? AthenaGroupingMode.Default;

        if (sets is not null)
        {
            if (mode != AthenaGroupingMode.Default)
            {
                throw AthenaException.Create("`groupingSets` and `grouping` both set subtotals: use one of them.");
            }

            if (element is not null)
            {
                throw AthenaException.Create("`groupingSets` cannot be combined with `groupByElement`.");
            }

            if (model.MaxGroupingSets > 0 && sets.Count > model.MaxGroupingSets)
            {
                throw AthenaException.Create($"`groupingSets` has {sets.Count} sets, `{context.Selection.Field.Name}` allows {model.MaxGroupingSets}.");
            }
        }

        // An empty `groupBy` asks for the totals, only a request that names no keys at all gets the default ones.
        var plain = (groupBy is null && buckets is null && valueBuckets is null && element is null && sets is null ? model.DefaultKeys.Select(AthenaAggregateSchema.Id) : groupBy ?? [])
            .Concat((sets ?? []).SelectMany(set => set).Where(name => buckets?.Any(b => b.Field == name) != true && valueBuckets?.Any(b => b.Field == name) != true))
            .Select(name => byProperty[name])
            .Distinct()
            .ToArray();

        // The elements of an array are read as rows; the array is the one the current user sees.
        var elementColumn = element is null
            ? null
            : guard.Mask(AthenaAggregateSchema.ArrayColumns(typeof(T)).First(c => c.Property.Name == element));

        // The buckets come first: with ROLLUP the subtotals are then per bucket.
        var keys = GetBuckets(buckets ?? [], model, byProperty, plain)
            .Concat(GetValueBuckets(valueBuckets ?? [], model, byProperty, plain))
            .Concat(plain.Select(column => new Key(column, column.ValueSql)))
            .Concat(elementColumn is null ? [] : [new Key(elementColumn, AthenaQueryDefinition.ElementAlias)])
            .ToArray();

        if (model.MaxGroupKeys > 0 && keys.Length > model.MaxGroupKeys)
        {
            throw AthenaException.Create(
                $"The rows are grouped by {keys.Length} keys, `{context.Selection.Field.Name}` allows {model.MaxGroupKeys}.");
        }

        foreach (var key in keys)
        {
            guard.Demand(key.Column, AthenaColumnUsage.Group);
        }

        var items = keys.Select(k => $"{k.Sql} AS {Quote(k.Alias ?? AthenaAggregateSchema.KeyAlias(k.Column))}").ToList();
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
                throw AthenaException.Create($"`{selection.Field.Name}` takes no `where`: the conditions on the fields are not allowed here.");
            }

            if (model.MaxFieldFilters > 0 && ++filtered > model.MaxFieldFilters)
            {
                throw AthenaFilterLimits.TooComplex(
                    $"More than {model.MaxFieldFilters} fields have a `where`, `{context.Selection.Field.Name}` allows {model.MaxFieldFilters}.");
            }

            return (AthenaFieldFilters.Condition(context, selection, entityMap, guard, options), suffix);
        }

        // Only the aggregates of the selection set are computed; a connection has the groups in `nodes` and in `edges { node }`.
        foreach (var selected in GroupFields(context, model))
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
            else if (selected.Field.Name == "keys")
            {
                // The related rows are found by the key of the group: a key that is masked would find none or the wrong ones, and
                // the real one would be given away by the related row (SEC-10).
                foreach (var field in selected.GetFields())
                {
                    if ((field.Field as ObjectField)?.Member?.GetCustomAttribute<AthenaRelationAttribute>() is { } relation)
                    {
                        foreach (var name in relation.ParentKeys.Concat(relation.ParentPartition is null ? [] : [relation.ParentPartition]))
                        {
                            if (byProperty.TryGetValue(name, out var parentKey) && parentKey.IsMasked)
                            {
                                throw AthenaException.Create(ErrorBuilder.New()
                                    .SetMessage($"The field `{field.Field.Name}` cannot be read: `{name}`, which it is loaded by, is masked.")
                                    .SetCode(AthenaErrorCodes.ColumnForbidden)
                                    .Build());
                            }
                        }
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

                    if (AthenaAggregateSchema.IsPair(function))
                    {
                        var x = GetColumn(context, field.Selection, AthenaAggregateSchema.PairArgument, byEnum)
                            ?? throw AthenaException.Create($"`{field.Field.Name}` needs `{AthenaAggregateSchema.PairArgument}`: the second column of `{selected.Field.Name}`.");
                        guard.Demand(x, AthenaColumnUsage.Aggregate);
                        items.Add($"{AthenaFieldFilters.With(AthenaAggregateSchema.PairSql(function, column, x), condition)} AS {Quote(AthenaAggregateSchema.ByAlias(function, column, x) + suffix)}");
                    }
                    else if (AthenaAggregateSchema.NeedsBy(function))
                    {
                        var by = GetBy(context, field.Selection, byEnum) ?? throw AthenaException.Create($"`{field.Field.Name}` needs `by`: the field that picks the row.");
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
                    else if (function == AthenaAggregateFunction.Histogram)
                    {
                        items.Add(GetHistogram(context, field.Selection, column, model, condition, suffix));
                    }
                    else if (function == AthenaAggregateFunction.NumericHistogram)
                    {
                        items.Add(GetNumericHistogram(context, field.Selection, column, byEnum, model, guard, condition, suffix));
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

        var order = (Argument<IReadOnlyList<AthenaAggregateOrder>?>(context, "order") ?? [])
            .Select(item => GetOrder(item, byProperty, keys, guard))
            .ToArray();

        IReadOnlyList<string> orderBy = order.Select(item => item.Sql).ToArray();
        page = null;

        if (model.IsConnection)
        {
            // The groups follow one another by what the client orders them by, and then by every key: no two groups have all of them equal.
            var ordered = order
                .Concat(keys.Where(key => order.All(item => item.Expression != key.Sql)).Select(key => OrderItem.OfKey(key)))
                .Select((item, i) => item.InPage(i, options.NonFiniteNumberHandling))
                .ToArray();

            items.AddRange(ordered.Select(item => item.SelectSql));
            orderBy = ordered.Select(item => item.PageSql).ToArray();

            var binding = string.Join('|', keys.Select(k => k.Sql).Append("having").Concat(having).Append("order").Concat(orderBy).Concat(query.BoundPredicates));

            page = new AthenaGroupPage(
                ordered.Select(item => item.PageAlias).ToArray(),
                ordered.Select(item => item.Type).ToArray(),
                options.CursorKeys,
                binding,
                Argument<int?>(context, "first"),
                ordered.Select(item => item.CursorKey).ToArray(),
                Argument<string?>(context, "after"));
        }

        var shaped = query with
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
                    : throw AthenaException.Create("`groupByElement` cannot be used: the entity unnests an array already."),
            IsAggregate = true,
            Skip = Argument<int?>(context, "skip"),
            Take = Argument<int?>(context, "take")
        };

        // A list is a page when it has a `skip`, 0 included, as it is for the rows of an entity; a connection has its keys in the order already.
        return model.IsConnection || shaped.Skip is null ? shaped : shaped.WithGroupKeysInOrder();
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
            throw AthenaException.Create(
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
                throw AthenaException.Create($"`{name}` is both in `groupBy` and in `timeBuckets`.");
            }

            if (!seen.Add(column))
            {
                throw AthenaException.Create($"`timeBuckets` has `{name}` more than once.");
            }

            var value = column.ValueSql;

            if (AthenaAggregateSchema.IsDate(column))
            {
                if (bucket.Unit is AthenaTimeUnit.Minute or AthenaTimeUnit.Hour)
                {
                    throw AthenaException.Create(
                        $"`timeBuckets`: a date cannot be grouped by `{bucket.Unit.ToString().ToUpperInvariant()}`, `{name}` is a date.");
                }

                if (bucket.TimeZone is not null)
                {
                    throw AthenaException.Create($"`timeBuckets`: a date has no time zone, `{name}` is a date.");
                }
            }
            else if ((bucket.TimeZone ?? model.DefaultTimeZone) is { } zone)
            {
                if (model.TimeZones is { } allowed)
                {
                    if (!allowed.Contains(zone))
                    {
                        throw AthenaException.Create(
                            $"`timeBuckets`: the time zone is not allowed here. Use one of: {string.Join(", ", allowed)}.");
                    }
                }
                else if (!AthenaTimeZone.IsKnown(zone))
                {
                    throw AthenaException.Create(
                        "`timeBuckets`: the time zone is not known. Use a name like `Europe/Kyiv`, an offset like `+02:00` or `UTC`.");
                }

                value = $"{value} AT TIME ZONE {PrestoSqlFormatter.FormatValue(zone)}";
            }

            yield return new Key(column, $"date_trunc('{bucket.Unit.ToString().ToLowerInvariant()}', {value})");
        }
    }

    /// <summary>
    /// The keys of <c>valueBuckets</c> (AGG-14): the number of the bucket of equal width a value falls into. The bounds are checked
    /// here, the engine fails the statement for bounds that are equal or not finite and for a bucket count under 1.
    /// </summary>
    private static IEnumerable<Key> GetValueBuckets(
        IReadOnlyList<AthenaValueBucket> buckets,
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
                throw AthenaException.Create($"`{name}` is both in `groupBy` and in `valueBuckets`.");
            }

            if (!seen.Add(column))
            {
                throw AthenaException.Create($"`valueBuckets` has `{name}` more than once.");
            }

            // The Float of GraphQL has no NaN and no infinity, so the bounds are finite numbers here.
            if (bucket.Low >= bucket.High)
            {
                throw AthenaException.Create($"`valueBuckets`: `low` has to be smaller than `high` (`{name}`).");
            }

            if (bucket.Count < 1 || bucket.Count > model.MaxBuckets)
            {
                throw AthenaException.Create($"`valueBuckets`: `count` of `{name}` has to be within [1, {model.MaxBuckets}].");
            }

            yield return new Key(
                column,
                AthenaAggregateSchema.WidthBucketSql(column, bucket.Low, bucket.High, bucket.Count),
                AthenaAggregateSchema.BucketAlias(column),
                typeof(long?));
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
        => GetColumn(context, selection, "by", byEnum);

    /// <summary>The column that an argument of a selected field names, a literal or the value of a variable.</summary>
    private static AthenaColumn? GetColumn(IResolverContext context, Selection selection, string argument, Dictionary<string, AthenaColumn> byEnum)
        => GetArgument(context, selection, argument) is EnumValueNode name && byEnum.TryGetValue(name.Value, out var column) ? column : null;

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
            : throw AthenaException.Create($"`{selection.Field.Name}` needs `key`: the field whose values are the keys.");

        guard.Demand(key, AthenaColumnUsage.Aggregate);

        var limit = GetArgument(context, selection, "limit") is IntValueNode number ? number.ToInt32() : model.MaxCollected;

        if (limit < 1 || limit > model.MaxCollected)
        {
            throw AthenaException.Create($"`limit` of `{selection.Field.Name}` has to be within [1, {model.MaxCollected}].");
        }

        return $"{AthenaAggregateSchema.MapSql(column, key, limit, condition)} AS {Quote(AthenaAggregateSchema.MapAlias(column, key, limit) + suffix)}";
    }

    /// <summary>The select item of a field of <c>histogram</c>: how many rows of the group have each value of the column.</summary>
    private static string GetHistogram(
        IResolverContext context,
        Selection selection,
        AthenaColumn column,
        AthenaAggregationModel model,
        string? condition,
        string suffix)
    {
        var limit = GetArgument(context, selection, "limit") is IntValueNode number ? number.ToInt32() : model.MaxCollected;

        if (limit < 1 || limit > model.MaxCollected)
        {
            throw AthenaException.Create($"`limit` of `{selection.Field.Name}` has to be within [1, {model.MaxCollected}].");
        }

        return $"{AthenaAggregateSchema.HistogramSql(column, limit, condition)} AS {Quote(AthenaAggregateSchema.HistogramAlias(column, limit) + suffix)}";
    }

    /// <summary>The select item of a field of <c>numericHistogram</c>: the values of the column in <c>buckets</c> buckets.</summary>
    private static string GetNumericHistogram(
        IResolverContext context,
        Selection selection,
        AthenaColumn column,
        Dictionary<string, AthenaColumn> byEnum,
        AthenaAggregationModel model,
        AthenaColumnGuard guard,
        string? condition,
        string suffix)
    {
        var buckets = GetArgument(context, selection, "buckets") is IntValueNode number
            ? number.ToInt32()
            : throw AthenaException.Create($"`{selection.Field.Name}` needs `buckets`: the number of the buckets.");

        if (buckets < 2 || buckets > model.MaxBuckets)
        {
            throw AthenaException.Create($"`buckets` of `{selection.Field.Name}` has to be within [2, {model.MaxBuckets}].");
        }

        var weight = GetColumn(context, selection, "weight", byEnum);

        if (weight is not null)
        {
            guard.Demand(weight, AthenaColumnUsage.Aggregate);
        }

        return $"CAST({AthenaAggregateSchema.NumericHistogramSql(column, buckets, weight, condition)} AS JSON) AS {Quote(AthenaAggregateSchema.NumericHistogramAlias(column, buckets, weight) + suffix)}";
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
                throw AthenaException.Create($"`limit` of `{selection.Field.Name}` has to be within [1, {model.MaxCollected}].");
            }

            return $"{AthenaAggregateSchema.ArraySql(column, by, descending, limit, condition)} AS {Quote(AthenaAggregateSchema.ArrayAlias(column, by, descending, limit) + suffix)}";
        }

        var separator = GetArgument(context, selection, "separator") is StringValueNode text ? text.Value : ", ";

        if (separator.Length > AthenaAggregateSchema.MaxSeparator)
        {
            throw AthenaException.Create($"`separator` of `{selection.Field.Name}` is longer than {AthenaAggregateSchema.MaxSeparator} characters.");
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
            : throw AthenaException.Create($"`{argument}`: the percentile has to be within [0, 1].");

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

    private static OrderItem GetOrder(
        AthenaAggregateOrder order,
        Dictionary<string, AthenaColumn> byProperty,
        Key[] keys,
        AthenaColumnGuard guard)
    {
        string expression;
        Type type;
        bool nullable;

        if (order.Element is not null)
        {
            var array = keys.FirstOrDefault(k => AthenaAggregateSchema.ElementType(k.Column) is not null && k.Column.Property.Name == order.Element);

            expression = array?.Sql
                ?? throw AthenaException.Create($"`order` uses the element `{order.Element}`, which is not the `groupByElement`.");
            type = AthenaAggregateSchema.ElementKeyType(array.Column);
            nullable = true;
        }
        else if (order.Key is not null)
        {
            var column = byProperty[order.Key];

            if (keys.FirstOrDefault(k => k.Column == column) is not { } key)
            {
                throw AthenaException.Create(
                    $"`order` uses the key `{AthenaAggregateSchema.EnumName(column)}`, which is not part of `groupBy`, `timeBuckets` or `valueBuckets`.");
            }

            expression = key.Sql;
            type = key.Type ?? AthenaAggregateSchema.KeyType(column);
            nullable = column.IsNullable || key.Type is not null;
        }
        else if (order.Function is { } function)
        {
            expression = GetExpression(function, order.Field, order.Percentile, byProperty, "order", guard);
            type = function == AthenaAggregateFunction.Count
                ? typeof(long?)
                : AthenaAggregateSchema.ResultType(function, byProperty[order.Field!]);
            nullable = function != AthenaAggregateFunction.Count;
        }
        else
        {
            throw AthenaException.Create("An item of `order` needs `key` or `function`.");
        }

        var nulls = order.Nulls switch
        {
            AthenaNullOrder.First => " NULLS FIRST",
            AthenaNullOrder.Last => " NULLS LAST",
            _ => string.Empty
        };

        var descending = order.Direction == AthenaSortDirection.Desc;

        return new OrderItem(expression, $"{expression} {(descending ? "DESC" : "ASC")}{nulls}", descending, order.Nulls == AthenaNullOrder.First, type, nullable);
    }

    // The fields of the groups in the selection set: the groups themselves, or the nodes of a connection and the nodes of its edges.
    private static IEnumerable<ISelectedField> GroupFields(IResolverContext context, AthenaAggregationModel model)
    {
        var field = context.GetSelectedField();

        if (!model.IsConnection)
        {
            return field.GetFields();
        }

        return field.GetFields()
            .SelectMany(child => child.Field.Name switch
            {
                "nodes" => child.GetFields(),
                "edges" => child.GetFields().Where(edge => edge.Field.Name == "node").SelectMany(node => node.GetFields()),
                _ => []
            });
    }

    /// <summary>
    /// An item of the order of the groups: the expression, its direction and the type of the value a cursor holds. The groups of a
    /// page are ordered by the select items that carry them (MIX-04), so that the cursor reads them from the rows.
    /// </summary>
    private sealed record OrderItem(string Expression, string Sql, bool Descending, bool NullsFirst, Type Type, bool IsNullable)
    {
        public const string Prefix = "athena_o";

        // The index of the item in its page, with the select item that holds its value.
        public int Index { get; private init; }

        private bool IsFloat => (Nullable.GetUnderlyingType(Type) ?? Type) == typeof(double) || (Nullable.GetUnderlyingType(Type) ?? Type) == typeof(float);

        // A value the engine cannot compare is read as null unless the server keeps it: the cursor is made of what was read.
        private bool NonFiniteAsNull { get; init; }

        public string PageAlias => Quote(Prefix + Index);

        public string SelectSql
            => $"{(NonFiniteAsNull ? $"IF(is_finite({Expression}), {Expression})" : Expression)} AS {PageAlias}";

        public string PageSql
            => IsNullable && NullsFirst && MayBeNan
                ? $"{PageAlias} IS NULL DESC, {PageAlias} {Direction}"
                : $"{PageAlias} {Direction}{(NullsFirst && IsNullable ? " NULLS FIRST" : string.Empty)}";

        private string Direction => Descending ? "DESC" : "ASC";

        private bool MayBeNan => IsFloat && !NonFiniteAsNull;

        public AthenaCursorKey CursorKey => new(PageAlias, Descending, NullsFirst, IsNullable || NonFiniteAsNull, MayBeNan, value => value);

        public OrderItem InPage(int index, AthenaNonFiniteHandling handling)
            => this with { Index = index, NonFiniteAsNull = IsFloat && handling != AthenaNonFiniteHandling.Keep };

        // A key that is not in the order is read in ascending order.
        public static OrderItem OfKey(Key key)
        {
            var isElement = AthenaAggregateSchema.ElementType(key.Column) is not null;

            return new OrderItem(
                key.Sql,
                $"{key.Sql} ASC",
                Descending: false,
                NullsFirst: false,
                isElement ? AthenaAggregateSchema.ElementKeyType(key.Column) : key.Type ?? AthenaAggregateSchema.KeyType(key.Column),
                isElement || key.Column.IsNullable || key.Type is not null);
        }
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
            throw AthenaException.Create($"`{argument}`: `percentile` is only for `APPROX_PERCENTILE`.");
        }

        if (function == AthenaAggregateFunction.Count)
        {
            return AthenaAggregateSchema.Sql(function, null);
        }

        if (argument == "having" && AthenaAggregateSchema.IsBooleanResult(function))
        {
            throw AthenaException.Create($"`having`: the function `{function}` gives true or false, which has no number to compare with.");
        }

        if (field is null)
        {
            throw AthenaException.Create($"`{argument}` with the function `{function}` requires `field`.");
        }

        var column = byProperty[field];
        guard.Demand(column, AthenaColumnUsage.Aggregate);

        if (!AthenaAggregateSchema.Supports(function, column))
        {
            throw AthenaException.Create(
                $"`{argument}`: the function `{function}` needs a numeric field, `{AthenaAggregateSchema.EnumName(column)}` is not.");
        }

        return AthenaAggregateSchema.Sql(
            function,
            column,
            CheckPercentile(percentile ?? AthenaAggregateSchema.DefaultPercentile, argument));
    }

    /// <summary>
    /// A key of the grouping: a column, or the bucket of a column. The number of a bucket of <c>valueBuckets</c> (AGG-14) is read from
    /// an alias of its own and is a <c>long</c>, not a value of the column.
    /// </summary>
    private sealed record Key(AthenaColumn Column, string Sql, string? Alias = null, Type? Type = null);

    private static string Quote(string alias) => PrestoSqlFormatter.QuoteIdentifier(alias);
}

/// <summary>What the cursors of a connection of groups are made of (MIX-04).</summary>
/// <param name="Aliases">The select items that hold the values the groups are ordered by, in the order of the items.</param>
/// <param name="Types">The types of those values, as the cursor writes and reads them.</param>
/// <param name="Signing">Signs the cursors and hides their values, <c>null</c> without a signing key.</param>
/// <param name="Binding">What the signature is bound to besides the values: the keys, the conditions and the order.</param>
/// <param name="First">The size of the page the client asked for.</param>
/// <param name="Keys">What a cursor needs of each of those values to tell the groups that follow it.</param>
/// <param name="After">The cursor the page follows, <c>null</c> for the first page. It is read where the query runs: whether it holds a snapshot depends on the query (MIX-06).</param>
internal sealed record AthenaGroupPage(
    IReadOnlyList<string> Aliases,
    IReadOnlyList<Type> Types,
    AthenaCursorKeys? Signing,
    string Binding,
    int? First,
    IReadOnlyList<AthenaCursorKey> Keys,
    string? After);
