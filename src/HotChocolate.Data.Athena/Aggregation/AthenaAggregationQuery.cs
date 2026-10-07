using System.Linq.Expressions;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Data.Projections.Context;
using HotChocolate.Resolvers;

namespace HotChocolate.Data.Athena;

/// <summary>
/// An aggregation that is shaped by the arguments and the selection set of a
/// <see cref="UseAthenaAggregationAttribute{T}"/> field.
/// </summary>
public sealed class AthenaAggregationQuery<T> where T : class, new()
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
    /// Restricts the source rows with <c>column IN (values)</c>. The client cannot weaken this predicate.
    /// </summary>
    public AthenaAggregationQuery<T> WhereIn<TValue>(Expression<Func<T, TValue>> property, IEnumerable<TValue> values)
        => With(_query.WhereIn(AthenaEntityMap.For<T>().GetColumn(property), values.Cast<object?>().ToArray()));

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

    public async Task<IReadOnlyList<AthenaAggregateRow>> ExecuteAsync(CancellationToken cancellationToken = default)
    {
        var executable = _createExecutable(_query);

        if (_settings is not null)
        {
            executable = executable.WithSettings(_settings);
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
        var byProperty = columns.ToDictionary(c => c.Property.Name);
        var byField = columns.ToDictionary(AthenaAggregateSchema.FieldName);

        var keys = (context.ArgumentValue<IReadOnlyList<string>?>("groupBy") ?? [])
            .Select(name => byProperty[name])
            .Distinct()
            .ToArray();

        foreach (var key in keys)
        {
            guard.Demand(key, AthenaColumnUsage.Group);
        }

        var items = keys.Select(k => $"{k.ValueSql} AS {Quote(AthenaAggregateSchema.KeyAlias(k))}").ToList();

        // Only the aggregates of the selection set are computed.
        foreach (var selected in context.GetSelectedField().GetFields())
        {
            if (selected.Field.Name == "count")
            {
                items.Add($"count(*) AS {Quote("count")}");
            }
            else if (GetFunction(selected.Field.Name) is { } function)
            {
                foreach (var field in selected.GetFields())
                {
                    if (byField.TryGetValue(field.Field.Name, out var column))
                    {
                        guard.Demand(column, AthenaColumnUsage.Aggregate);
                        items.Add($"{AthenaAggregateSchema.Sql(function, column)} AS {Quote(AthenaAggregateSchema.Alias(function, column))}");
                    }
                }
            }
        }

        if (items.Count == 0)
        {
            // Nothing but __typename was selected, the groups still have to be counted.
            items.Add($"count(*) AS {Quote("count")}");
        }

        var having = (context.ArgumentValue<IReadOnlyList<AthenaAggregateCondition>?>("having") ?? [])
            .SelectMany(condition => GetConditions(condition, byProperty, guard))
            .ToArray();

        if (AthenaFilterLimits.For(context, options).MaxPredicates is { } maxPredicates
            && having.Length > maxPredicates)
        {
            throw AthenaFilterLimits.TooComplex($"`having` has more than {maxPredicates} conditions.");
        }

        var orderBy = (context.ArgumentValue<IReadOnlyList<AthenaAggregateOrder>?>("order") ?? [])
            .Select(order => GetOrder(order, byProperty, keys, guard))
            .ToArray();

        return query with
        {
            Columns = items.Distinct().ToArray(),
            GroupBy = keys.Select(k => k.ValueSql).ToArray(),
            GroupingMode = context.ArgumentValue<AthenaGroupingMode?>("grouping") ?? AthenaGroupingMode.Default,
            Having = having,
            OrderByExpressions = orderBy,
            IsAggregate = true,
            Skip = context.ArgumentValue<int?>("skip"),
            Take = context.ArgumentValue<int?>("take")
        };
    }

    private static AthenaAggregateFunction? GetFunction(string fieldName)
        => fieldName switch
        {
            "countDistinct" => AthenaAggregateFunction.CountDistinct,
            "approxDistinct" => AthenaAggregateFunction.ApproxDistinct,
            "sum" => AthenaAggregateFunction.Sum,
            "avg" => AthenaAggregateFunction.Avg,
            "min" => AthenaAggregateFunction.Min,
            "max" => AthenaAggregateFunction.Max,
            _ => null
        };

    private static IEnumerable<string> GetConditions(
        AthenaAggregateCondition condition,
        Dictionary<string, AthenaColumn> byProperty,
        AthenaColumnGuard guard)
    {
        var expression = GetExpression(condition.Function, condition.Field, byProperty, "having", guard);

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
        AthenaColumn[] keys,
        AthenaColumnGuard guard)
    {
        string expression;

        if (order.Key is not null)
        {
            var key = byProperty[order.Key];

            if (!keys.Contains(key))
            {
                throw new GraphQLException(
                    $"`order` uses the key `{AthenaAggregateSchema.EnumName(key)}`, which is not part of `groupBy`.");
            }

            expression = key.ValueSql;
        }
        else if (order.Function is { } function)
        {
            expression = GetExpression(function, order.Field, byProperty, "order", guard);
        }
        else
        {
            throw new GraphQLException("An item of `order` needs `key` or `function`.");
        }

        return $"{expression} {(order.Direction == AthenaSortDirection.Desc ? "DESC" : "ASC")}";
    }

    private static string GetExpression(
        AthenaAggregateFunction function,
        string? field,
        Dictionary<string, AthenaColumn> byProperty,
        string argument,
        AthenaColumnGuard guard)
    {
        if (function == AthenaAggregateFunction.Count)
        {
            return AthenaAggregateSchema.Sql(function, null);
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

        return AthenaAggregateSchema.Sql(function, column);
    }

    private static string Quote(string alias) => PrestoSqlFormatter.QuoteIdentifier(alias);
}
