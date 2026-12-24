using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Data.Projections.Context;
using HotChocolate.Resolvers;
using HotChocolate.Types;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Puts the values of the arguments of a computed column into its expression (SRC-14): <c>priceIn(rate: 1.1)</c> reads
/// <c>round("price" * 1.1, 2)</c>. A value is a literal of its type, escaped, and within the limits the server declared; text of
/// the client is never a part of the expression.
/// </summary>
internal static class AthenaExpressionArguments
{
    /// <summary>
    /// The columns with the arguments the fields below <paramref name="root"/> give them. A column that is selected more than once
    /// has one value in the row, so every selection has to give it the same arguments.
    /// </summary>
    /// <exception cref="GraphQLException">An argument is missing or out of its limits, or two selections differ.</exception>
    public static IReadOnlyList<AthenaColumn> Fill(
        IResolverContext context,
        AthenaEntityMap map,
        Type entityType,
        IReadOnlyList<AthenaColumn> columns,
        ISelectedField root)
    {
        if (columns.All(c => c.Arguments is null))
        {
            return columns;
        }

        var selections = AthenaResolverContextExtensions.GetEntityFields(context.Schema, root, entityType, depth: 0).ToArray();

        return [.. columns.Select(column => column.Arguments is null ? column : Fill(context, map, column, selections))];
    }

    private static AthenaColumn Fill(IResolverContext context, AthenaEntityMap map, AthenaColumn column, ISelectedField[] selections)
    {
        var chosen = selections
            .Where(f => f.Field is ObjectField { Member: { } member } && map.FindByMember(member)?.Name == column.Name)
            .Select(f => Literals(context, column, f))
            .ToArray();

        // Read for another reason than its field (a resolver that declares it): it has no arguments.
        if (chosen.Length == 0)
        {
            return column;
        }

        if (chosen.Skip(1).Any(other => !other.SequenceEqual(chosen[0])))
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage(
                    $"The field `{column.Property.Name}` is selected with different arguments: its value is one per row, "
                    + "so every selection of it needs the same arguments.")
                .SetCode(AthenaErrorCodes.ArgumentNotAllowed)
                .Build());
        }

        return map.Fill(column, chosen[0]);
    }

    private static Dictionary<string, string> Literals(IResolverContext context, AthenaColumn column, ISelectedField selected)
    {
        var literals = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var argument in column.Arguments!)
        {
            var value = AthenaArrays.Value(context, selected.Selection.Arguments, argument.Name);

            if (value is null)
            {
                value = argument.Default is { } fallback
                    ? argument.Convert(fallback)
                    : throw Refused(column, argument, "is required");
            }

            Check(column, argument, value);
            literals[argument.Name] = PrestoSqlFormatter.FormatValue(value);
        }

        return literals;
    }

    private static void Check(AthenaColumn column, AthenaArgumentAttribute argument, object value)
    {
        if (value is string text && text.Length > argument.MaxLength)
        {
            throw Refused(column, argument, $"is {text.Length} characters long, at most {argument.MaxLength} are allowed");
        }

        if (value is double or float && !double.IsFinite(Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture)))
        {
            throw Refused(column, argument, "has to be a finite number");
        }

        if (value is IConvertible and not (string or bool or Enum))
        {
            var number = Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);

            if ((!double.IsNaN(argument.Min) && number < argument.Min) || (!double.IsNaN(argument.Max) && number > argument.Max))
            {
                throw Refused(column, argument, $"has to be within [{Format(argument.Min)}, {Format(argument.Max)}]");
            }
        }
    }

    private static string Format(double limit) => double.IsNaN(limit) ? "…" : limit.ToString("R", System.Globalization.CultureInfo.InvariantCulture);

    private static AthenaException Refused(AthenaColumn column, AthenaArgumentAttribute argument, string reason)
        => AthenaException.Create(ErrorBuilder.New()
            .SetMessage($"The argument `{argument.Name}` of `{column.Property.Name}` {reason}.")
            .SetCode(AthenaErrorCodes.ArgumentOutOfRange)
            .Build());
}
