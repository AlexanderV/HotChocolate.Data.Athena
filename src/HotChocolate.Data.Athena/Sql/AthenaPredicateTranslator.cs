using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using HotChocolate.Data.Athena.Metadata;

namespace HotChocolate.Data.Athena.Sql;

/// <summary>
/// Translates a server-side predicate, <c>e => e.Day >= from &amp;&amp; e.Region != "x"</c>, into SQL.
/// Whatever does not read a column of the entity is computed in the gateway and becomes a literal.
/// </summary>
internal sealed class AthenaPredicateTranslator
{
    private readonly AthenaEntityMap _map;
    private readonly ParameterExpression _row;
    private readonly Func<AthenaColumn, AthenaColumn>? _use;

    private AthenaPredicateTranslator(AthenaEntityMap map, ParameterExpression row, Func<AthenaColumn, AthenaColumn>? use = null)
    {
        _map = map;
        _row = row;
        _use = use;
    }

    /// <summary>
    /// Adds <paramref name="predicate"/> to <paramref name="query"/>. The conditions that are joined with
    /// <c>&amp;&amp;</c> at the top become predicates of their own: each of them holds for every row, so it
    /// may restrict a partition column. A condition joined with <c>||</c> restricts the columns that every one of
    /// its branches restricts (COST-19).
    /// </summary>
    /// <param name="query">The query.</param>
    /// <param name="predicate">The condition.</param>
    /// <param name="map">The entity the condition is about.</param>
    /// <param name="use">
    /// Gives the column a condition of the client reads (HC-05): it asks whether the user may filter by it and returns what the
    /// user sees, masked or not. A condition of the server reads the columns as they are.
    /// </param>
    /// <exception cref="NotSupportedException">A part of the predicate has no translation.</exception>
    public static AthenaQueryDefinition Apply(
        AthenaQueryDefinition query,
        LambdaExpression predicate,
        AthenaEntityMap map,
        Func<AthenaColumn, AthenaColumn>? use = null)
    {
        ArgumentNullException.ThrowIfNull(predicate);

        var term = new AthenaPredicateTranslator(map, predicate.Parameters[0], use).Translate(predicate.Body);

        foreach (var conjunct in term is And all ? all.Terms : [term])
        {
            query = conjunct switch
            {
                Constant { Value: true } => query,
                Leaf { List: { } list } => query.WhereIn(list.Column, list.Values),
                Leaf leaf => query.AddPredicate(leaf.Sql, leaf.Restricted, leaf.Equality, leaf.Bounds),
                Or { Restrictions: var narrowed }
                    => query.AddPredicate(conjunct.Sql, narrowed.Columns, narrowed.Equalities, narrowed.Bounds, narrowed.ValueCounts),
                _ => query.AddPredicate(conjunct.Sql)
            };
        }

        return query;
    }

    /// <summary>
    /// The SQL of <paramref name="predicate"/> as a condition of its own, for <c>count_if</c> and <c>FILTER (WHERE ...)</c>:
    /// no partition column is restricted by it.
    /// </summary>
    /// <exception cref="NotSupportedException">A part of the predicate has no translation.</exception>
    public static string ToSql(LambdaExpression predicate, AthenaEntityMap map)
    {
        ArgumentNullException.ThrowIfNull(predicate);

        return new AthenaPredicateTranslator(map, predicate.Parameters[0]).Translate(predicate.Body).Sql;
    }

    // ---- the translated predicate

    private abstract record Term
    {
        public abstract string Sql { get; }

        /// <summary>Nothing has to be put around <see cref="Sql"/> to negate it or to combine it.</summary>
        public virtual bool IsClosed => false;

        /// <summary>What the condition narrows for every row it is true for.</summary>
        public virtual AthenaPartitionRestrictions Restrictions => new();
    }

    private sealed record Constant(bool Value) : Term
    {
        public override string Sql => Value ? "true" : "false";

        public override bool IsClosed => true;
    }

    private sealed record And(IReadOnlyList<Term> Terms) : Term
    {
        public override string Sql => string.Join(" AND ", Terms.Select(t => t.Sql));

        // All of them hold: what they narrow adds up.
        public override AthenaPartitionRestrictions Restrictions
        {
            get
            {
                var all = new AthenaPartitionRestrictions();

                foreach (var term in Terms)
                {
                    all.And(term.Restrictions);
                }

                return all;
            }
        }
    }

    private sealed record Or(IReadOnlyList<Term> Terms) : Term
    {
        public override string Sql => $"({string.Join(" OR ", Terms.Select(t => t is And ? $"({t.Sql})" : t.Sql))})";

        public override bool IsClosed => true;

        // One of them holds: only what every branch narrows.
        public override AthenaPartitionRestrictions Restrictions
            => AthenaPartitionRestrictions.AnyOf([.. Terms.Select(t => t.Restrictions)]);
    }

    private sealed record Leaf(string Text, bool Closed = false) : Term
    {
        public override string Sql => Text;

        public override bool IsClosed => Closed;

        /// <summary>The column the condition narrows for every row it is true for.</summary>
        public string[]? Restricted { get; init; }

        public string[]? Equality { get; init; }

        public Dictionary<string, AthenaRangeBounds>? Bounds { get; init; }

        /// <summary>The condition is <c>column IN (values)</c> of a column of the entity.</summary>
        public (AthenaColumn Column, object?[] Values)? List { get; init; }

        /// <summary>The value of the column that <see cref="Equality"/> says it equals.</summary>
        public object? EqualTo { get; init; }

        public override AthenaPartitionRestrictions Restrictions
        {
            get
            {
                var narrowed = new AthenaPartitionRestrictions();

                if (List is { } list)
                {
                    narrowed.Columns.Add(list.Column.Name);

                    // A list with a missing value also matches the rows without one, an empty one matches nothing.
                    if (list.Values.Length > 0 && list.Values.All(v => v is not null))
                    {
                        narrowed.AddEquality(list.Column.Name, list.Values);
                    }
                }

                foreach (var column in Restricted ?? [])
                {
                    narrowed.Columns.Add(column);
                }

                foreach (var column in Equality ?? [])
                {
                    narrowed.AddEquality(column, [EqualTo]);
                }

                foreach (var (column, bounds) in Bounds ?? new Dictionary<string, AthenaRangeBounds>())
                {
                    narrowed.Bounds[column] = bounds;
                }

                return narrowed;
            }
        }
    }

    // ---- operands

    private sealed record ColumnOperand(AthenaColumn Column, string Sql, bool IsRoot);

    // ---- boolean structure

    private Term Translate(Expression expression)
    {
        expression = StripConvert(expression);

        if (!DependsOnRow(expression))
        {
            return Evaluate(expression) is bool value
                ? new Constant(value)
                : throw NotSupported(expression, "it is not a condition");
        }

        switch (expression)
        {
            case BinaryExpression { NodeType: ExpressionType.AndAlso or ExpressionType.And } both when both.Type == typeof(bool):
                return Combine(both, isAnd: true);

            case BinaryExpression { NodeType: ExpressionType.OrElse or ExpressionType.Or } either when either.Type == typeof(bool):
                return Combine(either, isAnd: false);

            case UnaryExpression { NodeType: ExpressionType.Not } negation:
                return Negate(Translate(negation.Operand));

            case BinaryExpression binary when Comparison(binary.NodeType) is { } comparison:
                return Compare(comparison, binary.Left, binary.Right, binary);

            case MethodCallExpression call:
                return TranslateCall(call);

            case MemberExpression { Member.Name: nameof(Nullable<int>.HasValue) } hasValue
                when hasValue.Expression is not null && Nullable.GetUnderlyingType(hasValue.Expression.Type) is not null:
                return new Leaf($"{Column(hasValue.Expression).Sql} IS NOT NULL");

            // A bool the column holds as text or a number is compared with what stands for true.
            case MemberExpression member when member.Type == typeof(bool) && TryGetColumn(StripConvert(member)) is { Column.Converter: not null } converted:
                return Compare(converted, "=", true, member);

            case MemberExpression member when member.Type == typeof(bool):
                return new Leaf(Column(member).Sql, Closed: true);

            default:
                throw NotSupported(expression);
        }
    }

    private Term Combine(BinaryExpression binary, bool isAnd)
    {
        var terms = new List<Term>();

        foreach (var term in new[] { Translate(binary.Left), Translate(binary.Right) })
        {
            switch (term)
            {
                // `true AND x` is x, `false AND x` is false; the other way round for OR.
                case Constant constant when constant.Value == isAnd:
                    break;
                case Constant constant:
                    return constant;
                case And nested when isAnd:
                    terms.AddRange(nested.Terms);
                    break;
                case Or nested when !isAnd:
                    terms.AddRange(nested.Terms);
                    break;
                default:
                    terms.Add(term);
                    break;
            }
        }

        return terms.Count switch
        {
            0 => new Constant(isAnd),
            1 => terms[0],
            _ => isAnd ? new And(terms) : new Or(terms)
        };
    }

    private static Term Negate(Term term)
        => term switch
        {
            Constant constant => new Constant(!constant.Value),
            Leaf { List: { } list } when list.Column.Encoding is null
                => new Leaf(PrestoSqlFormatter.FormatIn(list.Column.Sql, list.Values, negate: true)),
            _ => new Leaf(term.IsClosed ? $"NOT {term.Sql}" : $"NOT ({term.Sql})")
        };

    // ---- comparisons

    private static string? Comparison(ExpressionType type)
        => type switch
        {
            ExpressionType.Equal => "=",
            ExpressionType.NotEqual => "<>",
            ExpressionType.GreaterThan => ">",
            ExpressionType.GreaterThanOrEqual => ">=",
            ExpressionType.LessThan => "<",
            ExpressionType.LessThanOrEqual => "<=",
            _ => null
        };

    private static string Flip(string comparison)
        => comparison switch
        {
            ">" => "<",
            ">=" => "<=",
            "<" => ">",
            "<=" => ">=",
            _ => comparison
        };

    private Term Compare(string comparison, Expression left, Expression right, Expression whole)
    {
        // a.CompareTo(b) >= 0 and string.Compare(a, b) >= 0 stand for a >= b: C# has no operators for text.
        if (TryGetCompareCall(left, out var first, out var second) && IsZero(right))
        {
            return Compare(comparison, first, second, whole);
        }

        if (TryGetCompareCall(right, out first, out second) && IsZero(left))
        {
            return Compare(Flip(comparison), first, second, whole);
        }

        var leftDepends = DependsOnRow(left);
        var rightDepends = DependsOnRow(right);

        if (leftDepends && rightDepends)
        {
            return new Leaf($"{Column(left).Sql} {comparison} {Column(right).Sql}");
        }

        return leftDepends
            ? Compare(Column(left), comparison, Evaluate(right), whole)
            : Compare(Column(right), Flip(comparison), Evaluate(left), whole);
    }

    private static Term Compare(ColumnOperand operand, string comparison, object? value, Expression whole)
    {
        var column = operand.Column;
        value = Coerce(value, column);

        if (value is null)
        {
            return comparison switch
            {
                "=" => new Leaf($"{operand.Sql} IS NULL"),
                "<>" => new Leaf($"{operand.Sql} IS NOT NULL"),
                _ => throw NotSupported(whole, "a column cannot be compared with null by order")
            };
        }

        // The stored form of a partition date: only a comparison with the partition column itself prunes.
        var stored = operand.IsRoot && column.Encoding is { } encoding
            ? encoding.Compare(comparison == "<>" ? "=" : comparison, value)
            : null;

        string sql;
        var closed = false;

        if (comparison == "<>")
        {
            // NaN is found with a function, a stored date with a predicate of its own: both are negated as a whole.
            sql = stored is not null ? (stored.StartsWith('(') ? $"NOT {stored}" : $"NOT ({stored})")
                : IsNaN(value) ? $"NOT {PrestoSqlFormatter.FormatEquals(operand.Sql, value)}"
                : $"{operand.Sql} <> {Format(value, whole)}";
        }
        else if (comparison == "=")
        {
            sql = stored ?? PrestoSqlFormatter.FormatEquals(operand.Sql, Checked(value, whole));
            closed = stored is null && IsNaN(value);
        }
        else
        {
            sql = stored ?? $"{operand.Sql} {comparison} {Format(value, whole)}";
        }

        var leaf = new Leaf(sql, closed);

        if (!operand.IsRoot || comparison == "<>" || (column.Encoding is not null && stored is null))
        {
            return leaf;
        }

        return comparison == "="
            ? leaf with { Restricted = [column.Name], Equality = [column.Name], EqualTo = value }
            : leaf with
            {
                Restricted = [column.Name],
                Bounds = new Dictionary<string, AthenaRangeBounds>(StringComparer.OrdinalIgnoreCase)
                {
                    [column.Name] = new AthenaRangeBounds(null, null).Narrow(value, lower: comparison is ">" or ">=")
                }
            };
    }

    private bool TryGetCompareCall(Expression expression, out Expression first, out Expression second)
    {
        first = second = expression;

        if (StripConvert(expression) is not MethodCallExpression call || !DependsOnRow(call))
        {
            return false;
        }

        if (call is { Method.Name: nameof(IComparable.CompareTo), Object: { } target, Arguments.Count: 1 })
        {
            (first, second) = (target, call.Arguments[0]);
            return true;
        }

        if (call.Method.DeclaringType == typeof(string)
            && call.Method.Name is nameof(string.Compare) or nameof(string.CompareOrdinal)
            && call.Arguments.Count == 2)
        {
            (first, second) = (call.Arguments[0], call.Arguments[1]);
            return true;
        }

        return false;
    }

    private bool IsZero(Expression expression) => !DependsOnRow(expression) && Evaluate(expression) is 0;

    // ---- methods

    private Term TranslateCall(MethodCallExpression call)
    {
        var method = call.Method;

        // text.StartsWith("a"), text.EndsWith("a"), text.Contains("a")
        if (method.DeclaringType == typeof(string)
            && call.Object is { } text
            && method.Name is nameof(string.StartsWith) or nameof(string.EndsWith) or nameof(string.Contains))
        {
            if (call.Arguments.Count != 1 || call.Arguments[0].Type != typeof(string) || DependsOnRow(call.Arguments[0]))
            {
                throw NotSupported(call, $"`{method.Name}` is translated with one text value that does not read a column");
            }

            return Like(Column(text), method.Name, Evaluate(call.Arguments[0]) as string, call);
        }

        if (method.DeclaringType == typeof(string) && method.Name == nameof(string.IsNullOrEmpty))
        {
            var operand = Column(call.Arguments[0]);

            RequireNoConverter(operand, call);

            var sql = operand.Sql;
            return new Leaf($"({sql} IS NULL OR {sql} = '')", Closed: true);
        }

        // a.Equals(b)
        if (method.Name == nameof(Equals) && call.Object is { } target && call.Arguments.Count == 1)
        {
            return Compare("=", target, call.Arguments[0], call);
        }

        // list.Contains(column), column.Contains(value)
        if (method.Name == nameof(Enumerable.Contains))
        {
            var (source, item) = call switch
            {
                { Object: { } instance, Arguments.Count: 1 } => (instance, call.Arguments[0]),
                { Object: null, Arguments.Count: 2 } => (call.Arguments[0], call.Arguments[1]),
                _ => throw NotSupported(call)
            };

            return DependsOnRow(source) ? ArrayContains(source, item, call) : In(source, item, call);
        }

        throw NotSupported(call, $"`{method.Name}` has no translation");
    }

    private static Term Like(ColumnOperand operand, string method, string? value, Expression whole)
    {
        if (value is null)
        {
            throw NotSupported(whole, "the text to look for is null");
        }

        RequireNoConverter(operand, whole);

        // char(n) is padded with spaces, a pattern would have to match them.
        var sql = operand.IsRoot ? operand.Column.ValueSql : operand.Sql;
        var pattern = PrestoSqlFormatter.FormatLikePattern(
            value,
            anyPrefix: method != nameof(string.StartsWith),
            anySuffix: method != nameof(string.EndsWith));
        var leaf = new Leaf($"{sql} LIKE {pattern} ESCAPE {PrestoSqlFormatter.FormatString(PrestoSqlFormatter.LikeEscape)}");

        // A prefix narrows a column like a range does; the filter of the client counts it the same way.
        return operand.IsRoot && operand.Column.Encoding is null && method == nameof(string.StartsWith)
            ? leaf with { Restricted = [operand.Column.Name] }
            : leaf;
    }

    private Term In(Expression source, Expression item, Expression whole)
    {
        if (Evaluate(source) is not IEnumerable items || items is string)
        {
            throw NotSupported(whole, "the list is null or not a list");
        }

        var operand = Column(item);
        var values = items.Cast<object?>().Select(value => Coerce(value, operand.Column)).ToArray();

        foreach (var value in values)
        {
            Checked(value, whole);
        }

        return operand.IsRoot
            ? new Leaf(operand.Column.InSql(values)) { List = (operand.Column, values) }
            : new Leaf(PrestoSqlFormatter.FormatIn(operand.Sql, values));
    }

    private Term ArrayContains(Expression source, Expression item, Expression whole)
    {
        if (DependsOnRow(item))
        {
            throw NotSupported(whole, "the value to look for reads a column");
        }

        var value = Evaluate(item) ?? throw NotSupported(whole, "an array is not searched for null");

        return new Leaf($"contains({Column(source).Sql}, {Format(value, whole)})", Closed: true);
    }

    // ---- columns and values

    private ColumnOperand Column(Expression expression)
        => TryGetColumn(StripConvert(expression))
            ?? throw NotSupported(expression, "only mapped properties of the entity and of its rows can be read");

    private ColumnOperand? TryGetColumn(Expression expression)
    {
        if (expression is not MemberExpression { Expression: { } owner } member)
        {
            return null;
        }

        // nullable.Value is the column itself.
        if (member.Member.Name == nameof(Nullable<int>.Value) && Nullable.GetUnderlyingType(owner.Type) is not null)
        {
            return TryGetColumn(StripConvert(owner));
        }

        if (owner == _row)
        {
            if (_map.FindByMember(member.Member) is not { } found)
            {
                return null;
            }

            var column = _use?.Invoke(found) ?? found;

            return new ColumnOperand(column, column.Sql, IsRoot: true);
        }

        // A field of a row: "place"."city".
        if (TryGetColumn(StripConvert(owner)) is not { Column.Kind: AthenaColumnKind.Json } row
            || typeof(IEnumerable).IsAssignableFrom(owner.Type))
        {
            return null;
        }

        var rowMap = AthenaEntityMap.For(Nullable.GetUnderlyingType(owner.Type) ?? owner.Type);

        if (rowMap.FindByMember(member.Member) is { Converter: not null })
        {
            throw NotSupported(member, "a converter does not work on the field of a row");
        }

        return rowMap.FindByMember(member.Member) is { } field
            ? new ColumnOperand(field, rowMap.FieldSql(row.Sql, field), IsRoot: false)
            : null;
    }

    private static Expression StripConvert(Expression expression)
    {
        // A number that is widened to decimal is converted by an operator of decimal; the engine widens it itself.
        while (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert
            && (convert.Method is null || (convert.Method.DeclaringType == typeof(decimal) && convert.Method.Name == "op_Implicit")))
        {
            expression = convert.Operand;
        }

        return expression;
    }

    private bool DependsOnRow(Expression expression)
    {
        var finder = new RowFinder(_row);
        finder.Visit(expression);
        return finder.Found;
    }

    private sealed class RowFinder(ParameterExpression row) : ExpressionVisitor
    {
        public bool Found { get; private set; }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            Found |= node == row;
            return node;
        }
    }

    internal static object? Evaluate(Expression expression)
    {
        switch (expression)
        {
            case ConstantExpression constant:
                return constant.Value;

            // A captured variable: the field of a closure.
            case MemberExpression { Expression: ConstantExpression closure, Member: FieldInfo field }:
                return field.GetValue(closure.Value);
        }

        try
        {
            return Expression.Lambda(expression).Compile(preferInterpretation: true).DynamicInvoke();
        }
        catch (TargetInvocationException ex) when (ex.InnerException is { } inner)
        {
            throw new InvalidOperationException($"The value `{expression}` of the predicate could not be computed: {inner.Message}", inner);
        }
    }

    // The compiler compares an enum as its number: the value is turned back into the member the column stores.
    // A column with a converter is compared with what it holds, not with the value of the property (TYPE-05).
    private static object? Coerce(object? value, AthenaColumn column)
    {
        var type = Nullable.GetUnderlyingType(column.Property.PropertyType) ?? column.Property.PropertyType;

        if (value is not null && type.IsEnum && value is not Enum)
        {
            value = Enum.ToObject(type, value);
        }

        return column.ToStored(value);
    }

    // What a pattern or a function would be applied to is the stored form of the value, not the value of the property.
    private static void RequireNoConverter(ColumnOperand operand, Expression whole)
    {
        if (operand.Column.Converter is not null)
        {
            throw NotSupported(whole, $"`{operand.Column.Property.Name}` has a converter: compare it with ==, !=, <, <=, > or >=, or Contains on a list of values");
        }
    }

    private static bool IsNaN(object? value) => value is double.NaN or float.NaN;

    private static string Format(object value, Expression whole) => PrestoSqlFormatter.FormatValue(Checked(value, whole));

    private static object? Checked(object? value, Expression whole)
    {
        try
        {
            PrestoSqlFormatter.FormatValue(value);
            return value;
        }
        catch (NotSupportedException ex)
        {
            throw NotSupported(whole, ex.Message);
        }
    }

    private static NotSupportedException NotSupported(Expression expression, string? reason = null)
        => new(
            $"`{expression}` cannot be translated into SQL{(reason is null ? "" : $": {reason}")}. "
            + "A server predicate may compare mapped properties with values (==, !=, <, <=, >, >=), combine conditions "
            + "with &&, || and !, and call StartsWith, EndsWith, Contains, Equals, CompareTo, string.Compare, "
            + "string.IsNullOrEmpty and list.Contains(property).");
}
