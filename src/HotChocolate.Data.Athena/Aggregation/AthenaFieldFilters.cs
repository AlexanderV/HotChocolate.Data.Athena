using System.Security.Cryptography;
using System.Text;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Data.Filters;
using HotChocolate.Execution.Processing;
using HotChocolate.Language;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena;

/// <summary>
/// The <c>where</c> argument of the field of an aggregate function: <c>sum { amount(where: { kind: { eq: "sale" } }) }</c>.
/// The condition becomes <c>FILTER (WHERE ...)</c> of the function. The column of the select item carries a suffix made of
/// the condition, so that the same function with different conditions has a column each.
/// </summary>
internal static class AthenaFieldFilters
{
    public const string Argument = "where";

    /// <summary>The condition of <paramref name="selection"/> with its variables put in; <c>null</c> when it has none.</summary>
    public static IValueNode? Literal(Selection selection, IResolverContext context)
    {
        IValueNode? literal = null;

        foreach (var node in selection.SyntaxNodes)
        {
            if (node.Node.Arguments.FirstOrDefault(a => a.Name.Value == Argument) is { } argument)
            {
                literal = WithVariables(context, argument.Value);
            }
        }

        return literal is null or NullValueNode ? null : literal;
    }

    /// <summary>What the alias of a function with this condition ends with; nothing without a condition.</summary>
    public static string Suffix(Selection selection, IResolverContext context)
        => Literal(selection, context) is { } literal
            ? "_f" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(literal.ToString(false))))[..12].ToLowerInvariant()
            : string.Empty;

    /// <summary>The SQL of the condition of <paramref name="selection"/>; <c>null</c> when there is none or it asks for nothing.</summary>
    public static string? Condition(
        IResolverContext context,
        Selection selection,
        AthenaEntityMap map,
        AthenaColumnGuard guard,
        AthenaOptions options)
    {
        if (Literal(selection, context) is not { } literal)
        {
            return null;
        }

        var type = selection.Field.Arguments[Argument].Type;
        var filter = new FilterContext(context, type, literal, context.Services.GetRequiredService<InputParser>());
        var sql = AthenaResolverContextExtensions.TranslateFilter(context, map, filter, guard, options);

        return sql.IsEmpty ? null : sql.GetSql();
    }

    public static string With(string function, string? condition)
        => condition is null ? function : $"{function} FILTER (WHERE {condition})";

    private static IValueNode? WithVariables(IResolverContext context, IValueNode? node)
        => node switch
        {
            VariableNode variable => context.Variables.GetValue<IValueNode>(variable.Name.Value),
            ObjectValueNode obj => new ObjectValueNode(obj.Fields.Select(f => new ObjectFieldNode(f.Name.Value, WithVariables(context, f.Value)!)).ToArray()),
            ListValueNode list => new ListValueNode(list.Items.Select(item => WithVariables(context, item)!).ToArray()),
            _ => node
        };
}
