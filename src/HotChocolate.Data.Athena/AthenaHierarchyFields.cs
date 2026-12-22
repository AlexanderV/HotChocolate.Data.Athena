using System.Reflection;
using HotChocolate.Configuration;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Filters;
using HotChocolate.Data.Sorting;
using HotChocolate.Types.Descriptors.Configurations;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Puts the columns of the subtypes of a hierarchy over one table (GQL-10) into the filter and the sort types of the base type
/// (MIX-11): <c>activities(where: { url: { contains: "a" } })</c> asks the rows of every type for the column <c>url</c> that only
/// <c>Click</c> has, so the rows of the other types, which have no value there, do not satisfy it. A column that more than one
/// subtype declares is one field; two subtypes that declare a property of one name of different types leave it out, and so does
/// a property whose name is a field of the base type already.
/// </summary>
internal sealed class AthenaHierarchyFields : TypeInterceptor
{
    public override void OnBeforeRegisterDependencies(ITypeDiscoveryContext discoveryContext, TypeSystemConfiguration configuration)
    {
        switch (configuration)
        {
            case FilterInputTypeConfiguration { EntityType: { } entity } filter:
                {
                    var convention = discoveryContext.DescriptorContext.GetFilterConvention(filter.Scope);

                    foreach (var property in SubtypeProperties(entity, filter.Fields.Select(f => f.Name), (map, property) => IsFilterable(map, property)))
                    {
                        var type = convention.GetFieldType(property);

                        filter.Fields.Add(new FilterFieldConfiguration
                        {
                            Name = AthenaHierarchyNames.Field(property),
                            Description = $"The column of `{property.ReflectedType?.Name}`: the rows of the other types do not have it.",
                            Member = property,
                            Type = type,
                            RuntimeType = property.PropertyType,
                            Scope = filter.Scope
                        });

                        filter.Dependencies.Add(new TypeDependency(type));
                    }

                    break;
                }

            case SortInputTypeConfiguration { EntityType: { } entity } sort:
                {
                    var convention = discoveryContext.DescriptorContext.GetSortConvention(sort.Scope);

                    foreach (var property in SubtypeProperties(entity, sort.Fields.Select(f => f.Name), (map, property) => AthenaTranslatable.IsSortable(map, property, null) && IsScalar(map, property)))
                    {
                        var type = convention.GetFieldType(property);

                        sort.Fields.Add(new SortFieldConfiguration
                        {
                            Name = AthenaHierarchyNames.Field(property),
                            Description = $"The column of `{property.ReflectedType?.Name}`: the rows of the other types do not have it.",
                            Member = property,
                            Type = type,
                            RuntimeType = property.PropertyType,
                            Scope = sort.Scope
                        });

                        sort.Dependencies.Add(new TypeDependency(type));
                    }

                    break;
                }
        }
    }

    // Plain values: a row, an array or a map of a subtype is asked through the field of the subtype itself.
    private static bool IsFilterable(AthenaEntityMap map, PropertyInfo property)
        => IsScalar(map, property) && AthenaTranslatable.IsFilterable(map, property, _ => false);

    private static bool IsScalar(AthenaEntityMap map, PropertyInfo property)
        => map.FindByMember(property) is { Kind: AthenaColumnKind.Scalar }
            && !property.IsDefined(typeof(AthenaRelationAttribute))
            && !property.IsDefined(typeof(AthenaArgumentAttribute));

    /// <summary>The properties of the subtypes of <paramref name="entity"/> that the base type's filter or sort can offer, by name once.</summary>
    internal static IReadOnlyList<PropertyInfo> SubtypeProperties(
        Type entity,
        IEnumerable<string> taken,
        Func<AthenaEntityMap, PropertyInfo, bool> offers)
    {
        AthenaEntityMap map;

        try
        {
            if (AthenaHierarchy.For(entity) is not { IsPolymorphic: true } hierarchy)
            {
                return [];
            }

            map = AthenaEntityMap.For(entity);

            var names = new HashSet<string>(taken, StringComparer.OrdinalIgnoreCase);
            var found = new Dictionary<string, PropertyInfo>(StringComparer.OrdinalIgnoreCase);
            var clashing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var subtype in hierarchy.Subtypes.Where(s => s.Type != entity))
            {
                foreach (var column in AthenaEntityMap.For(subtype.Type).Columns)
                {
                    var property = column.Property;
                    var name = AthenaHierarchyNames.Field(property);

                    // The column of the base type is a field already; so is a field of the same name; what the server hid from the
                    // schema ([GraphQLIgnore]) the client does not ask for either.
                    if (map.Columns.Any(c => c.Name == column.Name)
                        || names.Contains(name)
                        || property.IsDefined(typeof(GraphQLIgnoreAttribute))
                        || !offers(map, property))
                    {
                        continue;
                    }

                    if (found.TryGetValue(name, out var known))
                    {
                        if (known.PropertyType != property.PropertyType)
                        {
                            clashing.Add(name);
                        }
                    }
                    else
                    {
                        found.Add(name, property);
                    }
                }
            }

            return [.. found.Where(f => !clashing.Contains(f.Key)).Select(f => f.Value)];
        }
        catch (InvalidOperationException)
        {
            // Not a hierarchy the library can map: whatever it does with it, it does as before.
            return [];
        }
    }
}

/// <summary>The name a client knows a field by, as the conventions of Hot Chocolate write it ([GraphQLName] included).</summary>
internal static class AthenaHierarchyNames
{
    public static string Field(PropertyInfo property)
        => property.GetCustomAttribute<GraphQLNameAttribute>()?.Name
            ?? (property.Name.Length == 0 ? property.Name : char.ToLowerInvariant(property.Name[0]) + property.Name[1..]);
}
