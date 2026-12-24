using System.Reflection;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Data.Filters;
using HotChocolate.Data.Projections.Context;
using HotChocolate.Language;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Descriptors;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena;

/// <summary>What a client asks of the elements of an array: the conditions are joined with <c>AND</c>.</summary>
internal interface IAthenaElementFilter
{
    IEnumerable<(int Id, string Name, object? Value)> Operations();
}

/// <summary>The condition on the elements of an array of numbers or booleans.</summary>
/// <typeparam name="T">The type of the element.</typeparam>
public class AthenaElementFilter<T> : IAthenaElementFilter
    where T : struct
{
    public T? Eq { get; set; }

    public T? Neq { get; set; }

    public List<T>? In { get; set; }

    public List<T>? Nin { get; set; }

    public T? Gt { get; set; }

    public T? Gte { get; set; }

    public T? Lt { get; set; }

    public T? Lte { get; set; }

    IEnumerable<(int Id, string Name, object? Value)> IAthenaElementFilter.Operations() => Basic(this);

    internal static IEnumerable<(int Id, string Name, object? Value)> Basic(AthenaElementFilter<T> filter)
    {
        if (filter.Eq is { } eq) { yield return (DefaultFilterOperations.Equals, "eq", eq); }
        if (filter.Neq is { } neq) { yield return (DefaultFilterOperations.NotEquals, "neq", neq); }
        if (filter.In is { } list) { yield return (DefaultFilterOperations.In, "in", list); }
        if (filter.Nin is { } excluded) { yield return (DefaultFilterOperations.NotIn, "nin", excluded); }
        if (filter.Gt is { } gt) { yield return (DefaultFilterOperations.GreaterThan, "gt", gt); }
        if (filter.Gte is { } gte) { yield return (DefaultFilterOperations.GreaterThanOrEquals, "gte", gte); }
        if (filter.Lt is { } lt) { yield return (DefaultFilterOperations.LowerThan, "lt", lt); }
        if (filter.Lte is { } lte) { yield return (DefaultFilterOperations.LowerThanOrEquals, "lte", lte); }
    }
}

/// <summary>The condition on the elements of an array of strings.</summary>
public sealed class AthenaStringElementFilter : IAthenaElementFilter
{
    public string? Eq { get; set; }

    public string? Neq { get; set; }

    public List<string>? In { get; set; }

    public List<string>? Nin { get; set; }

    public string? Gt { get; set; }

    public string? Gte { get; set; }

    public string? Lt { get; set; }

    public string? Lte { get; set; }

    public string? Contains { get; set; }

    public string? StartsWith { get; set; }

    public string? EndsWith { get; set; }

    IEnumerable<(int Id, string Name, object? Value)> IAthenaElementFilter.Operations()
    {
        if (Eq is { } eq) { yield return (DefaultFilterOperations.Equals, "eq", eq); }
        if (Neq is { } neq) { yield return (DefaultFilterOperations.NotEquals, "neq", neq); }
        if (In is { } list) { yield return (DefaultFilterOperations.In, "in", list); }
        if (Nin is { } excluded) { yield return (DefaultFilterOperations.NotIn, "nin", excluded); }
        if (Gt is { } gt) { yield return (DefaultFilterOperations.GreaterThan, "gt", gt); }
        if (Gte is { } gte) { yield return (DefaultFilterOperations.GreaterThanOrEquals, "gte", gte); }
        if (Lt is { } lt) { yield return (DefaultFilterOperations.LowerThan, "lt", lt); }
        if (Lte is { } lte) { yield return (DefaultFilterOperations.LowerThanOrEquals, "lte", lte); }
        if (Contains is { } contains) { yield return (DefaultFilterOperations.Contains, "contains", contains); }
        if (StartsWith is { } starts) { yield return (DefaultFilterOperations.StartsWith, "startsWith", starts); }
        if (EndsWith is { } ends) { yield return (DefaultFilterOperations.EndsWith, "endsWith", ends); }
    }
}

/// <summary>The input type of <see cref="AthenaElementFilter{T}"/>, <c>Int64ElementFilterInput</c> for <see cref="long"/>.</summary>
public sealed class AthenaElementFilterInputType<T> : InputObjectType<AthenaElementFilter<T>>
    where T : struct
{
    protected override void Configure(IInputObjectTypeDescriptor<AthenaElementFilter<T>> descriptor)
    {
        descriptor.Name($"{typeof(T).Name}ElementFilterInput");
        descriptor.Description("A condition on the elements of an array: the conditions are joined with AND.");

        if (typeof(T) == typeof(bool))
        {
            descriptor.Field(f => f.Gt).Ignore();
            descriptor.Field(f => f.Gte).Ignore();
            descriptor.Field(f => f.Lt).Ignore();
            descriptor.Field(f => f.Lte).Ignore();
        }
    }
}

/// <summary>The input type of <see cref="AthenaStringElementFilter"/>.</summary>
public sealed class AthenaStringElementFilterInputType : InputObjectType<AthenaStringElementFilter>
{
    protected override void Configure(IInputObjectTypeDescriptor<AthenaStringElementFilter> descriptor)
    {
        descriptor.Name("StringElementFilterInput");
        descriptor.Description("A condition on the elements of an array: the conditions are joined with AND.");
    }
}

/// <summary>
/// Gives a property that holds an array (<c>array(T)</c>) the arguments <c>where</c>, <c>skip</c> and <c>take</c>: the client reads the
/// elements it wants and a window of them, and the engine cuts the array (<c>filter</c>, <c>slice</c>), so the rest never leaves Athena.
/// <c>where</c> exists for arrays of strings, integers, floating point numbers and booleans; an array of rows has the window only.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class UseAthenaArrayArgumentsAttribute : ObjectFieldDescriptorAttribute
{
    protected override void OnConfigure(IDescriptorContext context, IObjectFieldDescriptor descriptor, MemberInfo? member)
    {
        var element = member is PropertyInfo property ? AthenaArrays.GetElementType(property.PropertyType) : null;

        if (element is null)
        {
            throw new InvalidOperationException(
                $"[UseAthenaArrayArguments] is on `{member?.DeclaringType?.Name}.{member?.Name}`, which is not an array: use it on a List<T> or T[].");
        }

        if (AthenaArrays.ElementFilterType(element) is { } filter)
        {
            descriptor.Argument("where", a => a.Type(filter).Description("The elements to read."));
        }

        descriptor.Argument("skip", a => a.Type<IntType>().Description("The number of elements to leave out, from the start."));
        descriptor.Argument("take", a => a.Type<IntType>().Description("The number of elements to read."));
    }
}

internal static class AthenaArrays
{
    public static Type? GetElementType(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        if (type == typeof(string) || type == typeof(byte[]) || typeof(System.Collections.IDictionary).IsAssignableFrom(type))
        {
            return null;
        }

        if (type.IsArray)
        {
            return type.GetElementType();
        }

        return type.GetInterfaces().Append(type)
            .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))?
            .GetGenericArguments()[0];
    }

    /// <summary>The input type of the condition on the elements, <c>null</c> for the elements that have none.</summary>
    public static Type? ElementFilterType(Type element)
    {
        if (element == typeof(string))
        {
            return typeof(AthenaStringElementFilterInputType);
        }

        return element == typeof(int) || element == typeof(long) || element == typeof(double) || element == typeof(bool)
            ? typeof(AthenaElementFilterInputType<>).MakeGenericType(element)
            : null;
    }

    /// <summary>
    /// The select items of the arrays the client cuts, by the column they belong to. An array that is read whole is not here.
    /// </summary>
    public static Dictionary<AthenaColumn, string> Read(
        IResolverContext context,
        AthenaEntityMap map,
        IEnumerable<ISelectedField> fields,
        AthenaColumnGuard guard,
        AthenaFilterLimits? limits,
        bool negationMatchesNull,
        PrestoFilterVisitor visitor,
        IDictionary<string, bool> operators,
        IReadOnlyDictionary<AthenaColumn, AthenaNestedSelection>? nested = null)
    {
        var items = new Dictionary<AthenaColumn, string>();
        var seen = new Dictionary<AthenaColumn, string>();

        foreach (var selected in fields)
        {
            if (selected.Field is not ObjectField { Member: PropertyInfo property }
                || property.GetCustomAttribute<UseAthenaArrayArgumentsAttribute>() is null
                || map.FindByMember(property) is not { } column)
            {
                continue;
            }

            var expression = Cut(context, selected, column, visitor, limits, negationMatchesNull, operators);

            // Two answers of one array in one row would need two columns of the same name.
            if (seen.TryGetValue(column, out var other) && other != (expression ?? string.Empty))
            {
                throw AthenaException.Create(ErrorBuilder.New()
                    .SetMessage($"The field `{selected.Field.Name}` is selected more than once with different arguments: select it once.")
                    .SetCode(AthenaErrorCodes.ArgumentNotAllowed)
                    .Build());
            }

            seen[column] = expression ?? string.Empty;

            if (expression is null)
            {
                continue;
            }

            if (guard.Mask(column).IsMasked)
            {
                throw AthenaException.Create(ErrorBuilder.New()
                    .SetMessage($"The field `{selected.Field.Name}` cannot be cut: it is masked.")
                    .SetCode(AthenaErrorCodes.ArgumentNotAllowed)
                    .Build());
            }

            // The rows of the window are cut to the fields the client selects (TYPE-03).
            var selection = nested is not null && nested.TryGetValue(column, out var part) ? part : null;

            items[column] = $"{AthenaJsonProjection.Build(column.Property.PropertyType, expression, expression, column.IsFixedLength, selection)} AS {column.Alias}";
        }

        return items;
    }

    private static string? Cut(
        IResolverContext context,
        ISelectedField selected,
        AthenaColumn column,
        PrestoFilterVisitor visitor,
        AthenaFilterLimits? limits,
        bool negationMatchesNull,
        IDictionary<string, bool> operators)
    {
        var arguments = selected.Selection.Arguments;
        var skip = Number(context, arguments, "skip");
        var take = Number(context, arguments, "take");
        var filter = Value(context, arguments, "where") as IAthenaElementFilter;
        var expression = column.Sql;

        if (filter is not null)
        {
            var element = GetElementType(column.Property.PropertyType)!;
            var operations = filter.Operations().Select(o => (IFilterOperationInfo)new ElementOperation(o.Id, o.Name, o.Value)).ToArray();

            if (operations.Length > 0)
            {
                expression = $"filter({expression}, x -> {visitor.ElementPredicate("x", element, operations, limits, negationMatchesNull, operators.Count == 0 ? null : (IReadOnlyDictionary<string, bool>)operators)})";
            }
        }

        if (skip is null && take is null)
        {
            return expression == column.Sql ? null : expression;
        }

        var start = (skip ?? 0) + 1;

        return $"slice({expression}, {start}, {(take is { } length ? length.ToString(System.Globalization.CultureInfo.InvariantCulture) : $"cardinality({expression})")})";
    }

    private static int? Number(IResolverContext context, HotChocolate.Execution.Processing.ArgumentMap arguments, string name)
    {
        if (Value(context, arguments, name) is not int value)
        {
            return null;
        }

        return value >= 0 ? value : throw AthenaException.Create($"`{name}` must not be negative.");
    }

    // The value the client gave. A literal that holds a variable is not coerced yet: the variables are put in and the type coerces it.
    internal static object? Value(IResolverContext context, HotChocolate.Execution.Processing.ArgumentMap arguments, string name)
    {
        if (!arguments.TryGetValue(name, out var argument) || argument.IsDefaultValue)
        {
            return null;
        }

        if (argument.HasError)
        {
            throw AthenaException.Create(argument.Error!);
        }

        if (argument.IsFullyCoerced)
        {
            return argument.Value;
        }

        var literal = WithVariables(context, argument.ValueLiteral);

        return literal is null or NullValueNode ? null : context.Services.GetRequiredService<InputParser>().ParseLiteral(literal, argument.Type, Path.Root);
    }

    private static IValueNode? WithVariables(IResolverContext context, IValueNode? node)
        => node switch
        {
            VariableNode variable => context.Variables.GetValue<IValueNode>(variable.Name.Value),
            ObjectValueNode obj => new ObjectValueNode(obj.Fields.Select(f => new ObjectFieldNode(f.Name.Value, WithVariables(context, f.Value)!)).ToArray()),
            ListValueNode list => new ListValueNode(list.Items.Select(item => WithVariables(context, item)!).ToArray()),
            _ => node
        };

    private sealed class ElementOperation(int id, string name, object? value) : IFilterOperationInfo
    {
        public IFilterOperationField Field { get; } = ElementField.Create(id, name);

        public IFilterValueNode Value { get; } = new ElementValue(value);
    }

    // The visitor reads the id and the name of an operation, nothing else: a proxy of the interface says those two.
    private class ElementField : DispatchProxy
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.Name switch
            {
                "get_Id" => Id,
                "get_Name" => Name,
                _ => targetMethod?.ReturnType.IsValueType == true ? Activator.CreateInstance(targetMethod.ReturnType) : null
            };

        public static IFilterOperationField Create(int id, string name)
        {
            var proxy = Create<IFilterOperationField, ElementField>();
            var field = (ElementField)(object)proxy;
            field.Id = id;
            field.Name = name;

            return proxy;
        }
    }

    private sealed class ElementValue(object? value) : IFilterValueNode, IFilterValue
    {
        public IType Type => throw new NotSupportedException();

        public IValueNode ValueNode => NullValueNode.Default;

        public object? Value => value;
    }
}
