using System.Collections;
using System.Reflection;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Filters;

namespace HotChocolate.Data.Athena.Sql;

/// <summary>
/// Walks the filter tree of a <c>where</c> argument and translates it into a Presto SQL predicate.
/// Any nesting depth of <c>and</c> / <c>or</c> ends up in properly parenthesized SQL.
/// </summary>
public class PrestoFilterVisitor
{
    public static readonly PrestoFilterVisitor Default = new();

    private static readonly AthenaFilterLimits s_unlimited = new()
    {
        MaxPredicates = null,
        MaxDepth = null,
        MaxListSize = null,
        MaxPatternLength = null
    };

    // What one filter has used up of its limits, and how its negations treat NULL.
    private sealed class Budget(
        AthenaFilterLimits limits,
        bool negationMatchesNull = false,
        IReadOnlyDictionary<string, bool>? operators = null,
        Func<AthenaRelationFilterRequest, string>? relations = null)
    {
        private int _predicates;
        private int _depth;

        /// <summary>Collects the columns of the entity the filter names.</summary>
        public ISet<string>? Mentioned { get; init; }

        // The subquery of a condition on a related table, if the filter may have one.
        public Func<AthenaRelationFilterRequest, string>? Relations { get; } = relations;

        // `neq` and `nin` behave like `neqOrNull` and `ninOrNull`.
        public bool NegationMatchesNull { get; } = negationMatchesNull;

        public void Enter()
        {
            if (++_depth > limits.MaxDepth)
            {
                throw AthenaFilterLimits.TooComplex(
                    $"The filter is nested deeper than {limits.MaxDepth} level{(limits.MaxDepth == 1 ? "" : "s")} "
                    + "of `and` / `or` / `some` / `all` / `none`.");
            }
        }

        public void Leave() => _depth--;

        // The server switched the operator off.
        public void Check(IFilterOperationInfo operation)
        {
            if (operators is not null && operators.TryGetValue(operation.Field.Name, out var on) && !on)
            {
                throw AthenaException.Create(ErrorBuilder.New()
                    .SetMessage($"The operator `{operation.Field.Name}` is not available here.")
                    .SetCode(AthenaErrorCodes.FilterOperatorDisabled)
                    .Build());
            }
        }

        public void Add(IFilterOperationInfo operation)
        {
            Check(operation);

            if (++_predicates > limits.MaxPredicates)
            {
                throw AthenaFilterLimits.TooComplex($"The filter has more than {limits.MaxPredicates} conditions.");
            }

            var value = (operation.Value as IFilterValue)?.Value;

            if (value is string text)
            {
                if (IsPattern(operation.Field.Id) && text.Length > limits.MaxPatternLength)
                {
                    throw AthenaFilterLimits.TooComplex(
                        $"The value of `{operation.Field.Name}` is {text.Length} characters long, "
                        + $"at most {limits.MaxPatternLength} are allowed.");
                }
            }
            else if (value is IEnumerable items && limits.MaxListSize is { } max)
            {
                var count = items is ICollection collection ? collection.Count : items.Cast<object?>().Count();

                if (count > max)
                {
                    throw AthenaFilterLimits.TooComplex(
                        $"The list of `{operation.Field.Name}` has {count} values, at most {max} are allowed.");
                }
            }
        }

        // These compare with a plain value. Everything else that takes text is a pattern, and a custom
        // operator may do anything with its text.
        private static bool IsPattern(int id)
            => id is not (DefaultFilterOperations.Equals or DefaultFilterOperations.NotEquals
                or DefaultFilterOperations.In or DefaultFilterOperations.NotIn or AthenaFilterOperations.IEquals
                or AthenaFilterOperations.NotEqualsOrNull or AthenaFilterOperations.NotInOrNull);
    }

    /// <summary>
    /// Appends the predicate of <paramref name="filter"/> to <paramref name="context"/>.
    /// Nothing is appended when the filter has no conditions.
    /// </summary>
    public void Visit(IFilterInfo filter, AthenaEntityMap map, PrestoSqlContext context)
    {
        var predicates = VisitObject(
            filter,
            map,
            new AthenaPartitionRestrictions(context.RestrictedColumns, context.EqualityColumns, context.RangeBounds, context.EqualityValueCounts),
            new Budget(context.Limits ?? s_unlimited, context.NegationMatchesNull, context.FilterOperators, context.RelationFilter)
            {
                Mentioned = context.MentionedColumns
            },
            columnUsed: column =>
            {
                context.ColumnUsed?.Invoke(column);
                return context.ColumnMapper?.Invoke(column) ?? column;
            });

        if (predicates.Count > 0)
        {
            context.Append(string.Join(" AND ", predicates));
        }
    }

    // restricted collects the columns that are narrowed for the whole query. The branches of an OR collect their own,
    // and what all of them narrow is added when the OR is done; below a nested value it is null.
    // prefix is the expression the fields of filter belong to: a row or a lambda argument.
    private List<string> VisitObject(
        IFilterInfo filter,
        AthenaEntityMap map,
        AthenaPartitionRestrictions? restricted,
        Budget budget,
        string? prefix = null,
        int depth = 0,
        Func<AthenaColumn, AthenaColumn>? columnUsed = null)
    {
        var predicates = new List<string>();

        foreach (var field in filter.GetFields())
        {
            if (field.Value is not IFilterInfo operations)
            {
                continue;
            }

            // The related rows of another table: a subquery, not a column.
            if (field.Field.Member is PropertyInfo relationProperty
                && relationProperty.GetCustomAttribute<AthenaRelationAttribute>() is { } relation)
            {
                predicates.AddRange(VisitRelation(field.Field.Name, relationProperty, relation, operations, map, budget, columnUsed, prefix));
                continue;
            }

            var column = map.FindByMember(field.Field.Member)
                ?? throw AthenaException.Create($"The field `{field.Field.Name}` is not mapped to an Athena column.");

            // What the client says something about, for the defaults of the server (GQL-13).
            if (prefix is null)
            {
                budget.Mentioned?.Add(column.Name);
            }

            // Nested fields belong to their root column, which was reported on the way down.
            // The caller may hand back another form of the column: the masked one.
            column = columnUsed?.Invoke(column) ?? column;

            var expression = prefix is null ? column.Sql : map.FieldSql(prefix, column);

            // The column holds another type than the property: the values are turned into what it holds (TYPE-05).
            if (column.Converter is not null)
            {
                if (prefix is not null)
                {
                    throw AthenaException.Create($"`{field.Field.Name}` has a converter, which does not work on the field of a row.");
                }

                foreach (var operation in operations.GetOperations())
                {
                    budget.Add(operation);
                    predicates.Add(Translate(Operand(expression, operation, column.IsFixedLength), ToStoredOperation(column, field.Field.Name, operation), budget));
                }

                continue;
            }

            var elementType = GetElementType(column.Property.PropertyType);

            // A value inside of a JSON text: the server declared the path, the client names the field.
            if (JsonField(column, field.Field.Name) is { } json)
            {
                var value = $"json_extract_scalar({expression}, {PrestoSqlFormatter.FormatString(json.Path)})";
                var typed = json.CastType is { } cast ? $"TRY_CAST({value} AS {cast})" : value;

                foreach (var operation in operations.GetOperations())
                {
                    budget.Add(operation);
                    predicates.Add(Translate(typed, operation, budget));
                }

                continue;
            }

            // A map is filtered as the array of its entries.
            if (AthenaMapFilters.GetValueType(column.Property.PropertyType) is { } mapValueType)
            {
                foreach (var operation in operations.GetOperations())
                {
                    predicates.Add(VisitMapOperation(expression, mapValueType, operation, depth, budget));
                }

                continue;
            }

            if (column.Kind == AthenaColumnKind.Json && elementType is null)
            {
                // A row: its fields are dereferenced.
                var rowType = Nullable.GetUnderlyingType(column.Property.PropertyType) ?? column.Property.PropertyType;
                predicates.AddRange(VisitObject(operations, AthenaEntityMap.For(rowType), null, budget, expression, depth));
                continue;
            }

            foreach (var operation in operations.GetOperations())
            {
                if (elementType is not null)
                {
                    predicates.Add(VisitListOperation(expression, elementType, operation, depth, column.IsFixedLength, budget));
                    continue;
                }

                budget.Add(operation);

                if (AthenaDateParts.Find(operation.Field.Id) is { } datePart)
                {
                    predicates.Add(DatePart(expression, column.Property.PropertyType, datePart, operation));
                    continue;
                }

                if (operation.Field.Id is AthenaFilterOperations.InLast or AthenaFilterOperations.InNext)
                {
                    if (column.Encoding is not null)
                    {
                        throw AthenaException.Create(
                            $"`{operation.Field.Name}` does not work on `{field.Field.Name}`: the partition stores it in another form.");
                    }

                    predicates.Add(RelativeRange(expression, column.Property.PropertyType, operation, prefix is null && !column.IsMasked ? restricted : null, column.Name));
                    continue;
                }

                var adapted = Adapt(operation, column.Property.PropertyType);

                // A date that the partition stores in another form is compared in that form: only then
                // does the engine prune partitions.
                var stored = prefix is null && column.Encoding is { } encoding ? CompareStored(encoding, adapted) : null;

                if (stored is not null && IsNullSafe(operation, budget) && MatchesNull(operation))
                {
                    stored = OrNull(expression, stored);
                }

                predicates.Add(stored ?? Translate(Operand(expression, operation, column.IsFixedLength), adapted, budget));

                // A masked value is computed from the column: comparing it prunes nothing.
                if (prefix is null && !column.IsMasked && (column.Encoding is null || stored is not null) && IsNarrowing(operation))
                {
                    restricted?.Columns.Add(column.Name);

                    if (IsEquality(operation))
                    {
                        restricted?.AddEquality(column.Name, operation);
                    }

                    restricted?.AddBound(column.Name, operation);
                }
            }
        }

        foreach (var operation in filter.GetOperations())
        {
            budget.Check(operation);

            var combinator = operation.Field.Id switch
            {
                DefaultFilterOperations.And or AthenaFilterOperations.BranchAnd => " AND ",
                DefaultFilterOperations.Or or AthenaFilterOperations.BranchOr => " OR ",
                _ => throw NotSupported(operation)
            };

            var isAnd = operation.Field.Id is DefaultFilterOperations.And or AthenaFilterOperations.BranchAnd;

            if (VisitCombinator(operation.Value, map, combinator, isAnd, restricted, budget, prefix, depth, columnUsed) is { } predicate)
            {
                predicates.Add(predicate);
            }
        }

        return predicates;
    }

    // year(x) IN (2024), or date_trunc('month', x) = date_trunc('month', value). A part is no narrowing of a partition.
    private static string DatePart(string expression, Type type, AthenaDateParts.DatePart part, IFilterOperationInfo operation)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        if (part.Id is AthenaFilterOperations.Hour or AthenaFilterOperations.SameHourAs && type == typeof(DateOnly))
        {
            throw AthenaException.Create($"A date has no hour: `{operation.Field.Name}` needs a moment.");
        }

        var value = (operation.Value as IFilterValue)?.Value
            ?? throw AthenaException.Create($"The operator `{operation.Field.Name}` does not accept null.");

        if (part.Highest == 0)
        {
            var moment = Format(((IFilterValue)Adapt(operation, type).Value!).Value);

            return $"date_trunc('{part.Sql}', {expression}) = date_trunc('{part.Sql}', {moment})";
        }

        var numbers = (value as IEnumerable ?? throw AthenaException.Create($"The operator `{operation.Field.Name}` expects a list.")).Cast<object?>().ToArray();

        foreach (var number in numbers)
        {
            if (number is not int n || n < part.Lowest || n > part.Highest)
            {
                throw AthenaException.Create($"`{operation.Field.Name}` is a number from {part.Lowest} to {part.Highest}.");
            }
        }

        return In($"{part.Sql}({expression})", numbers, operation, negate: false);
    }

    // The range up to now, or from now, that the engine computes. The span is made of numbers only.
    private static string RelativeRange(string expression, Type type, IFilterOperationInfo operation, AthenaPartitionRestrictions? restricted, string? column)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        var span = (operation.Value as IFilterValue)?.Value as AthenaRelativeTimeSpan
            ?? throw AthenaException.Create($"The operator `{operation.Field.Name}` does not accept null.");

        var now = type == typeof(DateOnly) ? "current_date" : type == typeof(DateTime) ? "localtimestamp" : "current_timestamp";
        var parts = span.Parts(timeOfDay: type != typeof(DateOnly)).ToArray();

        if (parts.Length == 0)
        {
            throw AthenaException.Create($"The span of `{operation.Field.Name}` needs at least one part above zero.");
        }

        var last = operation.Field.Id == AthenaFilterOperations.InLast;
        var shifted = $"{now} {(last ? "-" : "+")} {string.Join($" {(last ? "-" : "+")} ", parts.Select(p => $"INTERVAL '{p.Count}' {p.Unit}"))}";

        // For the check of the partition: the width of the range, measured now.
        if (restricted is not null && column is not null)
        {
            restricted.Columns.Add(column);

            var moment = DateTime.UtcNow;
            var edge = Shift(moment, parts, last ? -1 : 1);
            var (from, to) = last ? (edge, moment) : (moment, edge);

            restricted.AddBound(column, Convert(from, type), lower: true);
            restricted.AddBound(column, Convert(to, type), lower: false);
        }

        return last
            ? $"({expression} >= {shifted} AND {expression} <= {now})"
            : $"({expression} >= {now} AND {expression} <= {shifted})";

        static object Convert(DateTime value, Type type)
            => type == typeof(DateOnly) ? DateOnly.FromDateTime(value)
                : type == typeof(DateTimeOffset) ? new DateTimeOffset(value, TimeSpan.Zero)
                : value;

        static DateTime Shift(DateTime value, (string Unit, int Count)[] parts, int sign)
        {
            foreach (var (unit, count) in parts)
            {
                value = unit switch
                {
                    "YEAR" => value.AddYears(sign * count),
                    "MONTH" => value.AddMonths(sign * count),
                    "DAY" => value.AddDays(sign * count),
                    "HOUR" => value.AddHours(sign * count),
                    "MINUTE" => value.AddMinutes(sign * count),
                    _ => value.AddSeconds(sign * count)
                };
            }

            return value;
        }
    }

    // The declaration of the field of the filter that stands for a path inside of the column, if it is one.
    private static AthenaJsonFieldAttribute? JsonField(AthenaColumn column, string name)
        => column.Property.GetCustomAttributes(typeof(AthenaJsonFieldAttribute), inherit: true)
            .Cast<AthenaJsonFieldAttribute>()
            .FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The condition on one element of an array that a client put on a field (<c>tags(where: { eq: "a" })</c>):
    /// the translation of the operations, joined with <c>AND</c>, with the limits of a filter.
    /// </summary>
    internal string ElementPredicate(
        string argument,
        Type elementType,
        IReadOnlyList<IFilterOperationInfo> operations,
        AthenaFilterLimits? limits,
        bool negationMatchesNull,
        IReadOnlyDictionary<string, bool>? operators)
    {
        var budget = new Budget(limits ?? s_unlimited, negationMatchesNull, operators);

        return string.Join(
            " AND ",
            operations.Select(operation =>
            {
                budget.Add(operation);

                return Translate(argument, Adapt(operation, elementType), budget);
            }));
    }

    // contains(map_keys(map), key), or any_match(map_entries(map), x -> x[1] = key AND x[2] = value)
    private string VisitMapOperation(string expression, Type valueType, IFilterOperationInfo operation, int depth, Budget budget)
    {
        if (operation.Field.Id == AthenaFilterOperations.HasKey)
        {
            budget.Add(operation);

            var key = (operation.Value as IFilterValue)?.Value as string
                ?? throw AthenaException.Create($"The operator `{operation.Field.Name}` expects a key.");

            return $"contains(map_keys({expression}), {Format(key)})";
        }

        // The entries of a map are rows without field names: x[1] is the key, x[2] the value.
        return VisitListOperation(
            operation.Field.Id == DefaultFilterOperations.Any ? expression : $"map_entries({expression})",
            typeof(AthenaMapEntry<>).MakeGenericType(valueType),
            operation,
            depth,
            fixedLength: false,
            budget);
    }

    // zones(where: { logs: { some: { … } }, keeper: { … } }): the conditions on the related rows become subqueries.
    private static List<string> VisitRelation(
        string name,
        PropertyInfo property,
        AthenaRelationAttribute relation,
        IFilterInfo operations,
        AthenaEntityMap map,
        Budget budget,
        Func<AthenaColumn, AthenaColumn>? columnUsed,
        string? prefix)
    {
        if (prefix is not null || budget.Relations is not { } build)
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage($"The filter by the relation `{name}` is not available here.")
                .SetCode(AthenaErrorCodes.FilterOperatorDisabled)
                .Build());
        }

        var parentKeys = relation.ParentKeys.Select(key => RelationColumn(map, property, key, name, columnUsed)).ToArray();
        var parentPartition = relation.ParentPartition is null ? null : RelationColumn(map, property, relation.ParentPartition, name, columnUsed);
        var predicates = new List<string>();

        // A to-one relation is filtered by the fields of the related row itself.
        if (AthenaRelationAttribute.GetElementType(property.PropertyType) is null)
        {
            budget.Enter();
            predicates.Add(build(new AthenaRelationFilterRequest(name, property, relation, AthenaRelationMatch.Some, operations, parentKeys, parentPartition)));
            budget.Leave();

            return predicates;
        }

        foreach (var operation in operations.GetOperations())
        {
            budget.Check(operation);

            // `any: true` asks for a related row, `any: false` for none.
            var (match, condition) = operation.Field.Id switch
            {
                DefaultFilterOperations.Any => ((operation.Value as IFilterValue)?.Value is false ? AthenaRelationMatch.None : AthenaRelationMatch.Some, (IFilterInfo?)null),
                DefaultFilterOperations.Some => (AthenaRelationMatch.Some, RelationCondition(operation)),
                DefaultFilterOperations.None => (AthenaRelationMatch.None, RelationCondition(operation)),
                DefaultFilterOperations.All => (AthenaRelationMatch.All, RelationCondition(operation)),
                _ => throw NotSupported(operation)
            };

            budget.Enter();
            predicates.Add(build(new AthenaRelationFilterRequest(name, property, relation, match, condition, parentKeys, parentPartition)));
            budget.Leave();
        }

        return predicates;
    }

    private static IFilterInfo RelationCondition(IFilterOperationInfo operation)
        => operation.Value as IFilterInfo
            ?? throw AthenaException.Create($"The operator `{operation.Field.Name}` does not accept null.");

    // The related rows are found by this column of the parent: it has to be one the user may use and see as it is.
    private static AthenaColumn RelationColumn(AthenaEntityMap map, PropertyInfo relationProperty, string property, string relation, Func<AthenaColumn, AthenaColumn>? columnUsed)
    {
        var column = map.Columns.FirstOrDefault(c => c.Property.Name == property)
            ?? throw new InvalidOperationException($"`{relationProperty.DeclaringType?.Name}` has no mapped property `{property}`.");

        var used = columnUsed?.Invoke(column) ?? column;

        if (used.IsMasked)
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage($"The filter by `{relation}` is not available: `{column.Property.Name}`, which it is joined by, is masked.")
                .SetCode(AthenaErrorCodes.ColumnForbidden)
                .Build());
        }

        // The subquery names the column of the parent: a computed one has no name to refer to.
        return column.Expression is null
            ? used
            : throw AthenaException.Create($"The filter by `{relation}` is not available: `{column.Property.Name}`, which it is joined by, is a computed column.");
    }

    // any_match(array, x -> predicate)
    private string VisitListOperation(
        string expression,
        Type elementType,
        IFilterOperationInfo operation,
        int depth,
        bool fixedLength,
        Budget budget)
    {
        if (operation.Field.Id == DefaultFilterOperations.Any)
        {
            budget.Add(operation);

            return (operation.Value as IFilterValue)?.Value is false
                ? $"cardinality({expression}) = 0"
                : $"cardinality({expression}) > 0";
        }

        budget.Check(operation);

        var function = operation.Field.Id switch
        {
            DefaultFilterOperations.Some => "any_match",
            DefaultFilterOperations.All => "all_match",
            DefaultFilterOperations.None => "none_match",
            _ => throw NotSupported(operation)
        };

        if (operation.Value is not IFilterInfo element)
        {
            throw AthenaException.Create($"The operator `{operation.Field.Name}` does not accept null.");
        }

        var argument = depth switch { 0 => "x", 1 => "y", 2 => "z", _ => $"v{depth}" };

        budget.Enter();

        var predicates = AthenaRowMapper.GetKind(elementType) == AthenaColumnKind.Scalar
            ? element.GetOperations()
                .Select(o =>
                {
                    budget.Add(o);

                    return AthenaDateParts.Find(o.Field.Id) is { } part ? DatePart(argument, elementType, part, o)
                        : o.Field.Id is AthenaFilterOperations.InLast or AthenaFilterOperations.InNext
                            ? RelativeRange(argument, elementType, o, null, null)
                            : Translate(Operand(argument, o, fixedLength), Adapt(o, elementType), budget);
                })
                .ToList()
            : VisitObject(element, AthenaEntityMap.For(elementType), null, budget, argument, depth + 1);

        budget.Leave();

        var body = predicates.Count == 0 ? "true" : string.Join(" AND ", predicates);

        return $"{function}({expression}, {argument} -> {body})";
    }

    // char(n) is padded with spaces: equality ignores the padding, patterns and functions do not.
    private static string Operand(string expression, IFilterOperationInfo operation, bool fixedLength)
        => fixedLength && operation.Field.Id
            is DefaultFilterOperations.Contains or DefaultFilterOperations.NotContains
            or DefaultFilterOperations.StartsWith or DefaultFilterOperations.NotStartsWith
            or DefaultFilterOperations.EndsWith or DefaultFilterOperations.NotEndsWith
            or AthenaFilterOperations.Matches or AthenaFilterOperations.IEquals
            or AthenaFilterOperations.IContains or AthenaFilterOperations.IStartsWith
            or AthenaFilterOperations.IEndsWith
            or AthenaFilterOperations.Like or AthenaFilterOperations.NotLike
            or AthenaFilterOperations.ILike or AthenaFilterOperations.NotILike
            ? $"rtrim({expression})"
            : expression;

    // Hot Chocolate hands over a DateTimeOffset for every DateTime scalar. A DateTime property stands for
    // a timestamp without a zone, and its literal has to be of that type.
    private static IFilterOperationInfo Adapt(IFilterOperationInfo operation, Type type)
    {
        if ((Nullable.GetUnderlyingType(type) ?? type) != typeof(DateTime)
            || operation.Value is not IFilterValue { Value: { } value })
        {
            return operation;
        }

        object converted = value switch
        {
            DateTimeOffset moment => moment.UtcDateTime,
            IEnumerable items and not string
                => items.Cast<object?>().Select(item => item is DateTimeOffset moment ? moment.UtcDateTime : item).ToArray(),
            _ => value
        };

        return new AdaptedOperation(operation, converted);
    }

    // A condition on a column that holds what its converter stores compares it with that: the value of the property
    // is turned into the value of the column. The other operators work on the form of the value, not on the value.
    private static IFilterOperationInfo ToStoredOperation(AthenaColumn column, string field, IFilterOperationInfo operation)
    {
        if (operation.Field.Id is not (DefaultFilterOperations.Equals or DefaultFilterOperations.NotEquals
            or DefaultFilterOperations.In or DefaultFilterOperations.NotIn
            or DefaultFilterOperations.GreaterThan or DefaultFilterOperations.GreaterThanOrEquals
            or DefaultFilterOperations.LowerThan or DefaultFilterOperations.LowerThanOrEquals
            or DefaultFilterOperations.NotGreaterThan or DefaultFilterOperations.NotGreaterThanOrEquals
            or DefaultFilterOperations.NotLowerThan or DefaultFilterOperations.NotLowerThanOrEquals
            or AthenaFilterOperations.NotEqualsOrNull or AthenaFilterOperations.NotInOrNull))
        {
            throw AthenaException.Create(
                $"`{operation.Field.Name}` does not work on `{field}`: the column holds {column.StoredType.Name}, and the property is converted from it. "
                + "Compare it with eq, neq, in, nin, gt, gte, lt, lte, ngt, ngte, nlt or nlte.");
        }

        if (operation.Value is not IFilterValue { Value: { } value })
        {
            return operation;
        }

        object converted = value is IEnumerable items and not string
            ? items.Cast<object?>().Select(column.ToStored).ToArray()
            : column.ToStored(value)!;

        return new AdaptedOperation(operation, converted);
    }

    private sealed class AdaptedOperation(IFilterOperationInfo operation, object value) : IFilterOperationInfo
    {
        public IFilterOperationField Field => operation.Field;

        public IFilterValueNode Value { get; } = new AdaptedValue(operation.Value!, value);
    }

    private sealed class AdaptedValue(IFilterValueNode node, object value) : IFilterValueNode, IFilterValue
    {
        public HotChocolate.Types.IType Type => node.Type;

        public HotChocolate.Language.IValueNode ValueNode => node.ValueNode;

        public object Value => value;
    }

    private static Type? GetElementType(Type type)
    {
        if (type == typeof(string) || type == typeof(byte[]))
        {
            return null;
        }

        if (type.IsArray)
        {
            return type.GetElementType();
        }

        var enumerable = type.GetInterfaces()
            .Append(type)
            .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>));

        // A dictionary is a map, not an array.
        return enumerable is null || typeof(System.Collections.IDictionary).IsAssignableFrom(type)
            ? null
            : enumerable.GetGenericArguments()[0];
    }

    private static string? CompareStored(AthenaPartitionEncoding encoding, IFilterOperationInfo operation)
    {
        if ((operation.Value as IFilterValue)?.Value is not { } value)
        {
            return null;
        }

        return operation.Field.Id switch
        {
            DefaultFilterOperations.Equals => encoding.Compare("=", value),
            DefaultFilterOperations.NotEquals or AthenaFilterOperations.NotEqualsOrNull
                => encoding.Compare("=", value) is { } equal ? $"NOT {Group(equal)}" : null,
            DefaultFilterOperations.In => value is IEnumerable items ? encoding.In([.. items.Cast<object?>()]) : null,
            DefaultFilterOperations.NotIn or AthenaFilterOperations.NotInOrNull
                => value is IEnumerable items && encoding.In([.. items.Cast<object?>()]) is { } any ? $"NOT {Group(any)}" : null,
            DefaultFilterOperations.GreaterThan => encoding.Compare(">", value),
            DefaultFilterOperations.GreaterThanOrEquals => encoding.Compare(">=", value),
            DefaultFilterOperations.LowerThan => encoding.Compare("<", value),
            DefaultFilterOperations.LowerThanOrEquals => encoding.Compare("<=", value),
            _ => null
        };

        static string Group(string predicate) => predicate.StartsWith('(') ? predicate : $"({predicate})";
    }

    // A list with a missing value also matches the rows without a value.
    private static bool IsEquality(IFilterOperationInfo operation)
        => operation.Field.Id switch
        {
            DefaultFilterOperations.Equals => true,
            DefaultFilterOperations.In => operation.Value is IFilterValue { Value: IEnumerable values }
                && values.Cast<object?>().ToArray() is { Length: > 0 } items
                && items.All(item => item is not null),
            _ => false
        };

    private static bool IsNarrowing(IFilterOperationInfo operation)
        => (operation.Field.Id is DefaultFilterOperations.Equals
                or DefaultFilterOperations.In
                or DefaultFilterOperations.GreaterThan
                or DefaultFilterOperations.GreaterThanOrEquals
                or DefaultFilterOperations.LowerThan
                or DefaultFilterOperations.LowerThanOrEquals
                or DefaultFilterOperations.StartsWith
            && operation.Value is IFilterValue { Value: not null })
            // A pattern that starts with a character that must be there narrows like startsWith (FLT-13).
            || (operation.Field.Id == AthenaFilterOperations.Like
            && operation.Value is IFilterValue { Value: string pattern }
            && AthenaLikePattern.HasLiteralPrefix(pattern));

    private string? VisitCombinator(
        IFilterValueNode? value,
        AthenaEntityMap map,
        string combinator,
        bool isAnd,
        AthenaPartitionRestrictions? restricted,
        Budget budget,
        string? prefix,
        int depth,
        Func<AthenaColumn, AthenaColumn>? columnUsed)
    {
        if (value is not IFilterValueCollection items)
        {
            return null;
        }

        budget.Enter();

        var operands = new List<string>();

        // What narrows the query is what every branch of an OR narrows (COST-19): each branch collects its own.
        var branches = isAnd || restricted is null ? null : new List<AthenaPartitionRestrictions>();

        foreach (var item in items.OfType<IFilterInfo>())
        {
            var branch = branches is null ? restricted : new AthenaPartitionRestrictions();

            branches?.Add(branch!);

            var predicates = VisitObject(item, map, branch, budget, prefix, depth, columnUsed);

            if (predicates.Count == 1)
            {
                operands.Add(predicates[0]);
            }
            else if (predicates.Count > 1)
            {
                operands.Add($"({string.Join(" AND ", predicates)})");
            }
        }

        budget.Leave();

        if (branches is not null)
        {
            restricted!.And(AthenaPartitionRestrictions.AnyOf(branches));
        }

        return operands.Count == 0 ? null : $"({string.Join(combinator, operands)})";
    }

    // `neq` and `nin` are null-safe when the server says so; a visitor of its own still sees them as they are.
    private string Translate(string column, IFilterOperationInfo operation, Budget budget)
    {
        var predicate = VisitOperation(column, operation);

        // Nothing is in an empty list: every row is already there.
        return operation.Field.Id is DefaultFilterOperations.NotEquals or DefaultFilterOperations.NotIn
            && budget.NegationMatchesNull
            && MatchesNull(operation)
            && predicate != "true"
                ? OrNull(column, predicate)
                : predicate;
    }

    // `NOT IN` and `<>` are never true for NULL: a null-safe negation adds the rows without a value.
    private static bool IsNullSafe(IFilterOperationInfo operation, Budget budget)
        => operation.Field.Id is AthenaFilterOperations.NotEqualsOrNull or AthenaFilterOperations.NotInOrNull
            || (budget.NegationMatchesNull && operation.Field.Id is DefaultFilterOperations.NotEquals or DefaultFilterOperations.NotIn);

    // A negation of null, or of a list with null, asks for the rows with a value: they are not added.
    private static bool MatchesNull(IFilterOperationInfo operation)
        => (operation.Value as IFilterValue)?.Value switch
        {
            null => false,
            string => true,
            IEnumerable items => items.Cast<object?>().All(item => item is not null),
            _ => true
        };

    private static string OrNull(string column, string predicate) => $"({column} IS NULL OR {predicate})";

    protected virtual string VisitOperation(string column, IFilterOperationInfo operation)
    {
        var value = (operation.Value as IFilterValue)?.Value;

        switch (operation.Field.Id)
        {
            case DefaultFilterOperations.Equals:
                return value is null ? $"{column} IS NULL" : $"{column} = {Format(value)}";
            case DefaultFilterOperations.NotEquals:
                return value is null ? $"{column} IS NOT NULL" : $"{column} <> {Format(value)}";
            case AthenaFilterOperations.NotEqualsOrNull:
                return value is null ? $"{column} IS NOT NULL" : OrNull(column, $"{column} <> {Format(value)}");

            case DefaultFilterOperations.GreaterThan:
                return $"{column} > {Format(NotNull(value, operation))}";
            case DefaultFilterOperations.NotGreaterThan:
                return $"NOT ({column} > {Format(NotNull(value, operation))})";
            case DefaultFilterOperations.GreaterThanOrEquals:
                return $"{column} >= {Format(NotNull(value, operation))}";
            case DefaultFilterOperations.NotGreaterThanOrEquals:
                return $"NOT ({column} >= {Format(NotNull(value, operation))})";
            case DefaultFilterOperations.LowerThan:
                return $"{column} < {Format(NotNull(value, operation))}";
            case DefaultFilterOperations.NotLowerThan:
                return $"NOT ({column} < {Format(NotNull(value, operation))})";
            case DefaultFilterOperations.LowerThanOrEquals:
                return $"{column} <= {Format(NotNull(value, operation))}";
            case DefaultFilterOperations.NotLowerThanOrEquals:
                return $"NOT ({column} <= {Format(NotNull(value, operation))})";

            case DefaultFilterOperations.In:
                return In(column, value, operation, negate: false);
            case DefaultFilterOperations.NotIn:
                return In(column, value, operation, negate: true);
            case AthenaFilterOperations.NotInOrNull:
                var notIn = In(column, value, operation, negate: true);

                // Nothing is in an empty list: every row is already there.
                return notIn != "true" && MatchesNull(operation) ? OrNull(column, notIn) : notIn;

            case DefaultFilterOperations.Contains:
                return Like(column, value, operation, anyPrefix: true, anySuffix: true, negate: false);
            case DefaultFilterOperations.NotContains:
                return Like(column, value, operation, anyPrefix: true, anySuffix: true, negate: true);
            case DefaultFilterOperations.StartsWith:
                return Like(column, value, operation, anyPrefix: false, anySuffix: true, negate: false);
            case DefaultFilterOperations.NotStartsWith:
                return Like(column, value, operation, anyPrefix: false, anySuffix: true, negate: true);
            case DefaultFilterOperations.EndsWith:
                return Like(column, value, operation, anyPrefix: true, anySuffix: false, negate: false);
            case DefaultFilterOperations.NotEndsWith:
                return Like(column, value, operation, anyPrefix: true, anySuffix: false, negate: true);

            case AthenaFilterOperations.Matches:
                return $"regexp_like({column}, {Format(Text(value, operation))})";
            case AthenaFilterOperations.IEquals:
                return $"lower({column}) = lower({Format(Text(value, operation))})";
            case AthenaFilterOperations.IContains:
                return Like(column, value, operation, anyPrefix: true, anySuffix: true, negate: false, ignoreCase: true);
            case AthenaFilterOperations.IStartsWith:
                return Like(column, value, operation, anyPrefix: false, anySuffix: true, negate: false, ignoreCase: true);
            case AthenaFilterOperations.IEndsWith:
                return Like(column, value, operation, anyPrefix: true, anySuffix: false, negate: false, ignoreCase: true);

            case AthenaFilterOperations.Like:
                return ClientLike(column, value, operation, negate: false, ignoreCase: false);
            case AthenaFilterOperations.NotLike:
                return ClientLike(column, value, operation, negate: true, ignoreCase: false);
            case AthenaFilterOperations.ILike:
                return ClientLike(column, value, operation, negate: false, ignoreCase: true);
            case AthenaFilterOperations.NotILike:
                return ClientLike(column, value, operation, negate: true, ignoreCase: true);

            case AthenaFilterOperations.IsNaN:
                return Flag(value, operation) ? $"is_nan({column})" : $"NOT is_nan({column})";
            case AthenaFilterOperations.IsFinite:
                return Flag(value, operation) ? $"is_finite({column})" : $"NOT is_finite({column})";

            default:
                throw NotSupported(operation);
        }
    }

    private static bool Flag(object? value, IFilterOperationInfo operation)
        => NotNull(value, operation) as bool?
            ?? throw AthenaException.Create($"The operator `{operation.Field.Name}` expects true or false.");

    private static string Text(object? value, IFilterOperationInfo operation)
        => NotNull(value, operation) as string
            ?? throw AthenaException.Create($"The operator `{operation.Field.Name}` expects a string.");

    private static string In(string column, object? value, IFilterOperationInfo operation, bool negate)
    {
        if (NotNull(value, operation) is not IEnumerable values || value is string)
        {
            throw AthenaException.Create($"The operator `{operation.Field.Name}` expects a list.");
        }

        try
        {
            return PrestoSqlFormatter.FormatIn(column, values, negate);
        }
        catch (NotSupportedException ex)
        {
            throw AthenaException.Create(ex.Message);
        }
    }

    private static string Like(
        string column,
        object? value,
        IFilterOperationInfo operation,
        bool anyPrefix,
        bool anySuffix,
        bool negate,
        bool ignoreCase = false)
    {
        return LikeSql(column, PrestoSqlFormatter.FormatLikePattern(Text(value, operation), anyPrefix, anySuffix), negate, ignoreCase);
    }

    // The pattern of the client (FLT-13): its % and _ are wildcards and a backslash takes the next character literally,
    // which is what ESCAPE '\' says. It is a literal of the statement like every other value, so a quote in it is doubled
    // and, where the server uses execution parameters, it travels as one.
    private static string ClientLike(string column, object? value, IFilterOperationInfo operation, bool negate, bool ignoreCase)
    {
        var text = Text(value, operation);

        AthenaLikePattern.Check(text, operation.Field.Name);

        return LikeSql(column, PrestoSqlFormatter.FormatString(text), negate, ignoreCase);
    }

    private static string LikeSql(string column, string pattern, bool negate, bool ignoreCase)
    {
        var escape = PrestoSqlFormatter.FormatString(PrestoSqlFormatter.LikeEscape);

        if (ignoreCase)
        {
            column = $"lower({column})";
            pattern = $"lower({pattern})";
        }

        return $"{column} {(negate ? "NOT LIKE" : "LIKE")} {pattern} ESCAPE {escape}";
    }

    private static string Format(object? value)
    {
        try
        {
            return PrestoSqlFormatter.FormatValue(value);
        }
        catch (NotSupportedException ex)
        {
            throw AthenaException.Create(ex.Message);
        }
    }

    private static object NotNull(object? value, IFilterOperationInfo operation)
        => value ?? throw AthenaException.Create($"The operator `{operation.Field.Name}` does not accept null.");

    private static AthenaException NotSupported(IFilterOperationInfo operation)
        => AthenaException.Create($"The operator `{operation.Field.Name}` is not supported for Athena.");
}
