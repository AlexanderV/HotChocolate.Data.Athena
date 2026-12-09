using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using HotChocolate.Configuration;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Filters;
using HotChocolate.Internal;
using HotChocolate.Types;
using HotChocolate.Types.Descriptors;
using HotChocolate.Types.Descriptors.Configurations;

namespace HotChocolate.Data.Athena;

/// <summary>
/// The filter of a field that cannot be read without a condition on its required partition columns (GQL-12): those marked
/// <see cref="AthenaPartitionAttribute.Required"/> or <see cref="AthenaPartitionAttribute.Equality"/>, or the only partition
/// column of the entity, are not nullable, so a client sees the contract in the schema and a query without them does not pass
/// validation. <c>and</c> and <c>or</c> take conditions of <see cref="AthenaBranchFilterInputType{T}"/>, which require nothing.
/// Needs <c>AddAthenaFiltering()</c>.
/// </summary>
public sealed class AthenaRequiredFilterInputType<T> : FilterInputType, IAthenaRequiredFilterType
    where T : class
{
    // Not a FilterInputType<T>: Hot Chocolate takes any class derived from that for the filter of T itself, also on the fields
    // that require nothing.
    protected override InputObjectTypeConfiguration CreateConfiguration(ITypeDiscoveryContext context)
    {
        var descriptor = FilterInputTypeDescriptor.New<T>(context.DescriptorContext, typeof(T), context.Scope);

        descriptor
            .Name($"{typeof(T).Name}RequiredFilterInput")
            .Description("A filter that has to restrict the required partition columns; the conditions inside of `and` and `or` require nothing.");

        return AthenaFilterShape.Own<AthenaRequiredFilterInputType<T>>(descriptor.CreateConfiguration());
    }

    Type IAthenaRequiredFilterType.Entity => typeof(T);

    Type IAthenaRequiredFilterType.BranchList => typeof(ListType<NonNullType<AthenaBranchFilterInputType<T>>>);
}

/// <summary>A condition inside of <c>and</c> and <c>or</c> of <see cref="AthenaRequiredFilterInputType{T}"/>.</summary>
public sealed class AthenaBranchFilterInputType<T> : FilterInputType
    where T : class
{
    protected override InputObjectTypeConfiguration CreateConfiguration(ITypeDiscoveryContext context)
    {
        var descriptor = FilterInputTypeDescriptor.New<T>(context.DescriptorContext, typeof(T), context.Scope);

        descriptor.Name($"{typeof(T).Name}BranchFilterInput");

        return AthenaFilterShape.Own<AthenaBranchFilterInputType<T>>(descriptor.CreateConfiguration());
    }
}

// The fields are those of the entity (EntityType), and the type stands for itself in the registry of the schema: with the
// entity as its runtime type Hot Chocolate would take it for the filter of the entity wherever one is asked for.
internal static class AthenaFilterShape
{
    private sealed class Of<TFilter>;

    public static InputObjectTypeConfiguration Own<TFilter>(InputObjectTypeConfiguration configuration)
    {
        configuration.RuntimeType = typeof(Of<TFilter>);
        if (configuration is FilterInputTypeConfiguration filter)
        {
            filter.EntityType = typeof(Of<TFilter>);
        }
        return configuration;
    }
}

internal interface IAthenaRequiredFilterType
{
    Type Entity { get; }

    Type BranchList { get; }
}

/// <summary>
/// <c>[UseFiltering]</c> with a <c>where</c> that the client cannot leave out and that has to restrict the required partition
/// columns of <typeparamref name="T"/> (GQL-12), see <see cref="AthenaRequiredFilterInputType{T}"/>. It stands where
/// <c>[UseFiltering]</c> would: after <c>[UsePaging]</c> and before <c>[UseSorting]</c>.
/// </summary>
public sealed class UseAthenaRequiredFilteringAttribute<T>([CallerLineNumber] int order = 0)
    : UseFilteringAttribute(typeof(AthenaRequiredFilterInputType<T>), order)
    where T : class;

/// <summary>
/// Builds the filter types with required partition columns (GQL-12), makes their argument not nullable, and tells in the
/// description of the filter of every partition column what the server asks of it.
/// </summary>
internal sealed class AthenaPartitionContract : TypeInterceptor
{
    public override void OnBeforeRegisterDependencies(ITypeDiscoveryContext discoveryContext, TypeSystemConfiguration configuration)
    {
        switch (configuration)
        {
            case FilterInputTypeConfiguration filter:
                Describe(filter);

                if (discoveryContext.Type is IAthenaRequiredFilterType required)
                {
                    Require(discoveryContext, filter, required);
                }

                break;

            case ObjectTypeConfiguration type:
                foreach (var argument in type.Fields.SelectMany(field => field.Arguments))
                {
                    RequireArgument(discoveryContext.TypeInspector, argument);
                }

                break;
        }
    }

    internal static void RequireArgument(ITypeInspector inspector, ArgumentConfiguration argument)
    {
        if (argument.Type is ExtendedTypeReference { Type: { Type: { IsGenericType: true } type } } reference
            && type.GetGenericTypeDefinition() == typeof(AthenaRequiredFilterInputType<>))
        {
            argument.Type = reference.WithType(inspector.ChangeNullability(reference.Type, false));
        }
    }

    private static void Require(ITypeDiscoveryContext discoveryContext, FilterInputTypeConfiguration filter, IAthenaRequiredFilterType type)
    {
        var map = AthenaEntityMap.For(type.Entity);
        var required = map.Columns.Where(c => c.IsRequiredPartition).ToArray();

        if (required.Length == 0)
        {
            var partitions = map.Columns.Where(c => c.IsPartition).ToArray();

            required = partitions.Length == 1
                ? partitions
                : throw new InvalidOperationException(
                    $"The filter of `{type.Entity.Name}` is to require its partition columns, and "
                    + (partitions.Length == 0 ? "it has none" : $"it has {partitions.Length} of them, none marked as required")
                    + ": mark those every query has to restrict with [AthenaPartition(Required = true)].");
        }

        foreach (var column in required)
        {
            var field = filter.Fields.OfType<FilterFieldConfiguration>().FirstOrDefault(f => f.Member?.Name == column.Property.Name && !f.Ignore);

            if (field?.Type is not ExtendedTypeReference reference)
            {
                throw new InvalidOperationException(
                    $"`{type.Entity.Name}.{column.Property.Name}` is a partition column every query has to restrict, and the filter type has no field of it.");
            }

            field.Type = reference.WithType(discoveryContext.TypeInspector.ChangeNullability(reference.Type, false));
            field.Description = $"Required. {field.Description}".Trim();
        }

        // The built-in `and` and `or` take the type they are in, which would require the columns in every branch of them.
        filter.UseAnd = false;
        filter.UseOr = false;

        var list = discoveryContext.TypeInspector.GetTypeRef(type.BranchList, TypeContext.Input, filter.Scope);

        foreach (var (id, name) in new[] { (AthenaFilterOperations.BranchAnd, "and"), (AthenaFilterOperations.BranchOr, "or") })
        {
            filter.Fields.Add(new FilterOperationFieldConfiguration { Id = id, Name = name, Type = list, Scope = filter.Scope });
        }

        filter.Dependencies.Add(new TypeDependency(list));
    }

    // What the server asks of the filter by a partition column, as far as the entity itself says it.
    private static void Describe(FilterInputTypeConfiguration filter)
    {
        foreach (var field in filter.Fields.OfType<FilterFieldConfiguration>())
        {
            if (field.Member is not PropertyInfo property || property.GetCustomAttribute<AthenaPartitionAttribute>() is not { } partition)
            {
                continue;
            }

            var text = partition.Equality
                ? "Partition column: unless the server allows a full scan, every query has to compare it with `eq` or `in`."
                : partition.Required
                    ? "Partition column: unless the server allows a full scan, every query has to restrict it."
                    : "Partition column: unless the server allows a full scan, a query has to restrict a partition column.";

            if (partition.MaxRange > 0)
            {
                text += $" A range needs both bounds and may be at most {partition.MaxRange.ToString(CultureInfo.InvariantCulture)} wide.";
            }
            else if (partition.BoundedRange)
            {
                text += " A range needs both bounds.";
            }

            field.Description = field.Description is { Length: > 0 } own ? $"{own} {text}" : text;
        }
    }
}
