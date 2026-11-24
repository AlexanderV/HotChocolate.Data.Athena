using System.Linq.Expressions;
using System.Reflection;
using HotChocolate.Data.Athena.Sql;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Translates an expression over the properties of an aggregation result, <c>r => r.Total / r.Count</c>, into the SQL
/// that computes it from the aggregates behind those properties.
/// </summary>
internal sealed class AthenaAggregateExpressions(ParameterExpression result, Func<MemberInfo, AthenaAggregateItem> resolve)
{
    private bool _hasWindow;

    /// <summary>The SQL of the expression, and whether it reads a window function.</summary>
    /// <exception cref="NotSupportedException">A part of the expression has no translation.</exception>
    public static (string Sql, bool HasWindow) Translate(LambdaExpression expression, Func<MemberInfo, AthenaAggregateItem> resolve)
    {
        var translator = new AthenaAggregateExpressions(expression.Parameters[0], resolve);
        var sql = translator.Visit(expression.Body);

        return (sql, translator._hasWindow);
    }

    private string Visit(Expression expression)
    {
        // Whatever does not read the result is computed here and becomes a literal.
        if (!DependsOnResult(expression))
        {
            return PrestoSqlFormatter.FormatValue(Evaluate(expression));
        }

        switch (expression)
        {
            case MemberExpression { Member.Name: "Value", Expression: { } inner } when Nullable.GetUnderlyingType(inner.Type) is not null:
                return Visit(inner);

            case MemberExpression member when member.Expression == result:
            {
                var item = resolve(member.Member);
                _hasWindow |= item.IsWindow;

                return $"({item.Sql})";
            }

            case UnaryExpression { NodeType: ExpressionType.Negate or ExpressionType.NegateChecked } negate:
                return $"(-{Visit(negate.Operand)})";

            case UnaryExpression { NodeType: ExpressionType.Not } not:
                return $"(NOT {Visit(not.Operand)})";

            case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert:
                return Convert(convert);

            case BinaryExpression binary:
                return Binary(binary);

            case ConditionalExpression conditional:
                return $"IF({Visit(conditional.Test)}, {Visit(conditional.IfTrue)}, {Visit(conditional.IfFalse)})";

            case MethodCallExpression call:
                return Call(call);

            default:
                throw NotSupported(expression);
        }
    }

    private string Binary(BinaryExpression binary)
    {
        if (binary.NodeType is ExpressionType.Equal or ExpressionType.NotEqual
            && (IsNull(binary.Left) || IsNull(binary.Right)))
        {
            var operand = IsNull(binary.Left) ? binary.Right : binary.Left;

            return $"({Visit(operand)} IS {(binary.NodeType == ExpressionType.Equal ? "" : "NOT ")}NULL)";
        }

        var left = Visit(binary.Left);
        var right = Visit(binary.Right);

        return binary.NodeType switch
        {
            ExpressionType.Add or ExpressionType.AddChecked when binary.Type == typeof(string) => $"({left} || {right})",
            ExpressionType.Add or ExpressionType.AddChecked => $"({left} + {right})",
            ExpressionType.Subtract or ExpressionType.SubtractChecked => $"({left} - {right})",
            ExpressionType.Multiply or ExpressionType.MultiplyChecked => $"({left} * {right})",
            // The quotient is a fraction whatever the operands are, and a zero divisor gives NULL instead of an error.
            ExpressionType.Divide => $"(CAST({left} AS double) / NULLIF({right}, 0))",
            ExpressionType.Modulo => $"({left} % {right})",
            ExpressionType.GreaterThan => $"({left} > {right})",
            ExpressionType.GreaterThanOrEqual => $"({left} >= {right})",
            ExpressionType.LessThan => $"({left} < {right})",
            ExpressionType.LessThanOrEqual => $"({left} <= {right})",
            ExpressionType.Equal => $"({left} = {right})",
            ExpressionType.NotEqual => $"({left} <> {right})",
            ExpressionType.AndAlso or ExpressionType.And => $"({left} AND {right})",
            ExpressionType.OrElse or ExpressionType.Or => $"({left} OR {right})",
            ExpressionType.Coalesce => $"coalesce({left}, {right})",
            _ => throw NotSupported(binary)
        };
    }

    private string Convert(UnaryExpression convert)
    {
        var operand = Visit(convert.Operand);
        var type = Nullable.GetUnderlyingType(convert.Type) ?? convert.Type;
        var from = Nullable.GetUnderlyingType(convert.Operand.Type) ?? convert.Operand.Type;

        if (type == from)
        {
            return operand;
        }

        var target = type == typeof(double) || type == typeof(float) ? "double"
            : type == typeof(long) ? "bigint"
            : type == typeof(int) ? "integer"
            : type == typeof(short) ? "smallint"
            : type == typeof(string) ? "varchar"
            : null;

        // A decimal and an object keep the SQL type they have.
        return target is null ? operand : $"CAST({operand} AS {target})";
    }

    private string Call(MethodCallExpression call)
    {
        var method = call.Method;

        if (method.DeclaringType == typeof(Math))
        {
            var arguments = call.Arguments.Select(Visit).ToArray();

            switch (method.Name, arguments.Length)
            {
                case (nameof(Math.Abs), 1): return $"abs({arguments[0]})";
                case (nameof(Math.Floor), 1): return $"floor({arguments[0]})";
                case (nameof(Math.Ceiling), 1): return $"ceil({arguments[0]})";
                case (nameof(Math.Sqrt), 1): return $"sqrt({arguments[0]})";
                case (nameof(Math.Round), 1): return $"round({arguments[0]})";
                case (nameof(Math.Round), 2) when call.Arguments[1].Type == typeof(int): return $"round({arguments[0]}, {arguments[1]})";
                case (nameof(Math.Pow), 2): return $"power({arguments[0]}, {arguments[1]})";
                case (nameof(Math.Max), 2): return $"greatest({arguments[0]}, {arguments[1]})";
                case (nameof(Math.Min), 2): return $"least({arguments[0]}, {arguments[1]})";
            }
        }

        if (call.Object is { } instance
            && Nullable.GetUnderlyingType(instance.Type) is not null
            && method.Name == nameof(Nullable<int>.GetValueOrDefault))
        {
            var fallback = call.Arguments.Count == 1 ? Visit(call.Arguments[0]) : "0";

            return $"coalesce({Visit(instance)}, {fallback})";
        }

        throw NotSupported(call);
    }

    private bool DependsOnResult(Expression expression)
    {
        var finder = new ParameterFinder(result);
        finder.Visit(expression);

        return finder.Found;
    }

    private static bool IsNull(Expression expression)
        => expression is ConstantExpression { Value: null } or DefaultExpression;

    private static object? Evaluate(Expression expression)
        => Expression.Lambda(Expression.Convert(expression, typeof(object))).Compile().DynamicInvoke();

    private static NotSupportedException NotSupported(Expression expression)
        => new($"`{expression}` has no translation into SQL: an expression over aggregates may use the properties of the result, numbers, arithmetic, comparisons, conditions and Math.");

    private sealed class ParameterFinder(ParameterExpression parameter) : ExpressionVisitor
    {
        public bool Found { get; private set; }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            Found |= node == parameter;
            return base.VisitParameter(node);
        }
    }
}
