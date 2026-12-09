using System.Collections;
using System.Linq.Expressions;

namespace HotChocolate.Data.Athena.Sql;

/// <summary>
/// The size limits of the filter of a client (<see cref="AthenaFilterLimits"/>) for a condition that came as an expression:
/// the filter of a field reaches a <c>QueryContext</c> of Hot Chocolate as one (HC-05). The conditions are counted by what the
/// expression holds: a comparison, a text search, a list, a flag; a chain of <c>&amp;&amp;</c> is one level, as the
/// <c>where</c> of the client has fields side by side, and an <c>||</c> in it is the next.
/// </summary>
internal static class AthenaExpressionLimits
{
    /// <exception cref="GraphQLException">The condition is over one of the limits.</exception>
    public static void Check(LambdaExpression predicate, AthenaFilterLimits limits)
    {
        var row = predicate.Parameters[0];
        var predicates = 0;

        Walk(predicate.Body, depth: 0, top: true);

        void Walk(Expression expression, int depth, bool top)
        {
            expression = Strip(expression);

            // What does not read a column is computed, not asked of the engine.
            if (!Reads(expression, row))
            {
                return;
            }

            switch (expression)
            {
                case BinaryExpression { NodeType: ExpressionType.AndAlso or ExpressionType.And or ExpressionType.OrElse or ExpressionType.Or } binary
                    when binary.Type == typeof(bool):
                    {
                        // The conditions of the same kind side by side stand on one level, however long the chain is.
                        var type = binary.NodeType is ExpressionType.AndAlso or ExpressionType.And ? ExpressionType.AndAlso : ExpressionType.OrElse;

                        // The filter of fields side by side is an `and` that the client did not write: it is not a level.
                        var level = top && type == ExpressionType.AndAlso ? depth : depth + 1;

                        if (limits.MaxDepth is { } maxDepth && level > maxDepth)
                        {
                            throw AthenaFilterLimits.TooComplex(
                                $"The filter is nested deeper than {maxDepth} level{(maxDepth == 1 ? "" : "s")} "
                                + "of `and` / `or` / `some` / `all` / `none`.");
                        }

                        foreach (var operand in Operands(binary, type))
                        {
                            Walk(operand, level, top: false);
                        }

                        return;
                    }

                case UnaryExpression { NodeType: ExpressionType.Not } negation:
                    Walk(negation.Operand, depth, top: false);
                    return;
            }

            if (limits.MaxPredicates is { } maxPredicates && ++predicates > maxPredicates)
            {
                throw AthenaFilterLimits.TooComplex($"The filter has more than {maxPredicates} conditions.");
            }

            if (expression is MethodCallExpression call)
            {
                CheckCall(call, row, limits);
            }
        }
    }

    // `a && b && c` is ((a && b) && c): the operands of the chain.
    private static IEnumerable<Expression> Operands(BinaryExpression binary, ExpressionType type)
    {
        var stack = new Stack<Expression>();
        stack.Push(binary);

        while (stack.Count > 0)
        {
            var current = Strip(stack.Pop());
            var same = type == ExpressionType.AndAlso
                ? current is BinaryExpression { NodeType: ExpressionType.AndAlso or ExpressionType.And }
                : current is BinaryExpression { NodeType: ExpressionType.OrElse or ExpressionType.Or };

            if (same && current is BinaryExpression { Type: var kind } pair && kind == typeof(bool))
            {
                // The right one is pushed first: the operands come in the order they were written.
                stack.Push(pair.Right);
                stack.Push(pair.Left);
            }
            else
            {
                yield return current;
            }
        }
    }

    private static void CheckCall(MethodCallExpression call, ParameterExpression row, AthenaFilterLimits limits)
    {
        // text.StartsWith("a"), text.EndsWith("a"), text.Contains("a")
        if (call.Method.DeclaringType == typeof(string)
            && call.Method.Name is nameof(string.StartsWith) or nameof(string.EndsWith) or nameof(string.Contains)
            && call.Arguments.Count == 1
            && !Reads(call.Arguments[0], row)
            && limits.MaxPatternLength is { } maxPattern
            && AthenaPredicateTranslator.Evaluate(call.Arguments[0]) is string pattern
            && pattern.Length > maxPattern)
        {
            throw AthenaFilterLimits.TooComplex(
                $"The value of `{call.Method.Name}` is {pattern.Length} characters long, at most {maxPattern} are allowed.");
        }

        // list.Contains(column)
        if (call.Method.Name == nameof(Enumerable.Contains) && limits.MaxListSize is { } maxList)
        {
            var source = call switch
            {
                { Object: { } instance, Arguments.Count: 1 } => instance,
                { Object: null, Arguments.Count: 2 } => call.Arguments[0],
                _ => null
            };

            if (source is not null
                && !Reads(source, row)
                && AthenaPredicateTranslator.Evaluate(source) is IEnumerable items and not string)
            {
                var count = items.Cast<object?>().Take(maxList + 1).Count();

                if (count > maxList)
                {
                    throw AthenaFilterLimits.TooComplex($"The list of `{call.Method.Name}` has more than {maxList} values, at most {maxList} are allowed.");
                }
            }
        }
    }

    private static Expression Strip(Expression expression)
    {
        while (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert && convert.Type == typeof(bool))
        {
            expression = convert.Operand;
        }

        return expression;
    }

    private static bool Reads(Expression expression, ParameterExpression row)
    {
        var finder = new RowFinder(row);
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
}
