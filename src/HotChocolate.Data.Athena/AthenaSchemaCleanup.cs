using System.Reflection;
using System.Text.Json;
using HotChocolate.Configuration;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Filters;
using HotChocolate.Data.Sorting;
using HotChocolate.Types.Descriptors;
using HotChocolate.Types.Descriptors.Configurations;

namespace HotChocolate.Data.Athena;

/// <summary>
/// What the library turns into SQL, as a rule that both the filter and the sort of a schema ask (HC-07). Hot Chocolate puts every
/// property of an entity into <c>where</c> and <c>order</c>; a property the library has no translation for (<c>JsonElement</c>,
/// <c>byte[]</c>, a map of rows, a property that is not a column) would only fail when a client asks for it.
/// </summary>
internal static class AthenaTranslatable
{
    /// <summary>Whether <c>where</c> may offer the property: the visitor of the filter has a translation for it.</summary>
    public static bool IsFilterable(AthenaEntityMap map, PropertyInfo property, Func<Type, bool> hasMapFilter)
    {
        if (property.IsDefined(typeof(AthenaRelationAttribute)))
        {
            return true;
        }

        return map.FindByMember(property) is { } column && IsFilterable(column, hasMapFilter, []);
    }

    /// <summary>Whether <c>order</c> may offer the property.</summary>
    public static bool IsSortable(AthenaEntityMap map, PropertyInfo property, Type? schemaType)
    {
        if (property.IsDefined(typeof(AthenaRelationAttribute)))
        {
            return true;
        }

        if (map.FindByMember(property) is not { } column)
        {
            return false;
        }

        // The engine does not order json and map. A row is ordered by its fields (MIX-01): the nested sort type of Hot Chocolate
        // stands for it when one of them can be ordered.
        return Unwrap(property.PropertyType) != typeof(JsonElement)
            && (column.Converter is not null || !IsGeneric(schemaType, typeof(SortInputType<>)) || IsSortableRow(property.PropertyType, []));
    }

    /// <summary>Whether the column holds a row: a class of the user that is read as JSON, with fields to name.</summary>
    internal static bool IsRowColumn(AthenaColumn column)
        => column.Converter is null && column.Kind == AthenaColumnKind.Json && IsUserClass(Unwrap(column.Property.PropertyType));

    // A row: a class whose fields are ordered, or are rows that have such fields. A row that contains itself adds nothing.
    private static bool IsSortableRow(Type type, HashSet<Type> visiting)
    {
        type = Unwrap(type);

        if (!IsUserClass(type) || !visiting.Add(type))
        {
            return false;
        }

        try
        {
            return AthenaEntityMap.For(type).Columns.Any(field => IsSortableField(field, visiting));
        }
        catch (InvalidOperationException)
        {
            // Not a type the library can map.
            return false;
        }
        finally
        {
            visiting.Remove(type);
        }
    }

    // A converter does not work on the field of a row; json, arrays and maps (which are all read as JSON) are not ordered by the
    // engine, and a row is when one of its fields is.
    private static bool IsSortableField(AthenaColumn field, HashSet<Type> visiting)
        => field.Converter is null
            && (field.Kind != AthenaColumnKind.Json || IsSortableRow(field.Property.PropertyType, visiting));

    /// <summary>
    /// Whether the elements of an array may be asked with <c>some</c>, <c>all</c> and <c>none</c>: the type of the filter of one
    /// element, as Hot Chocolate chose it. An array of arrays, of maps, of <c>JsonElement</c> and of what is no row has no
    /// translation (<c>any</c> asks the size only, and stays).
    /// </summary>
    public static bool IsFilterableElement(Type? elementFilter)
    {
        if (elementFilter is null)
        {
            return true;
        }

        if (IsGeneric(elementFilter, typeof(ListFilterInputType<>)))
        {
            return false;
        }

        return !IsGeneric(elementFilter, typeof(FilterInputType<>))
            || IsRow(elementFilter.GetGenericArguments()[0], _ => false, []);
    }

    private static bool IsFilterable(AthenaColumn column, Func<Type, bool> hasMapFilter, HashSet<Type> visiting)
    {
        var type = Unwrap(column.Property.PropertyType);

        // The kind is that of what the column holds: a column with a converter is compared with the value it stores.
        switch (column.Kind)
        {
            case AthenaColumnKind.Scalar:
                return true;

            case AthenaColumnKind.Binary:
                return false;
        }

        // A map is filtered through its entries, by a filter type of the library; any other dictionary is a list of key and
        // value pairs that nothing translates.
        if (IsDictionary(type))
        {
            return hasMapFilter(type);
        }

        // An array: its elements are asked where the element has a translation (IsFilterableElement), and its size always.
        return GetElementType(type) is not null || IsRow(type, hasMapFilter, visiting);
    }

    // A row: a class of the user whose properties are fields. The types of the framework (JsonElement, TimeSpan, Uri,
    // KeyValuePair, ...) are not rows, and neither is a class without a field the filter could name.
    private static bool IsRow(Type type, Func<Type, bool> hasMapFilter, HashSet<Type> visiting)
    {
        type = Unwrap(type);

        if (!IsUserClass(type))
        {
            return false;
        }

        // A row that contains itself has fields.
        if (!visiting.Add(type))
        {
            return true;
        }

        try
        {
            return AthenaEntityMap.For(type).Columns.Any(column => IsFilterable(column, hasMapFilter, visiting));
        }
        catch (InvalidOperationException)
        {
            // Not a type the library can map: whatever it does with it, it does as before.
            return true;
        }
        finally
        {
            visiting.Remove(type);
        }
    }

    // Not what the framework has: neither a scalar nor an interface, nor a type of System (JsonElement, TimeSpan, Uri, KeyValuePair, ...).
    private static bool IsUserClass(Type type)
        => !(type.IsEnum || type.IsPrimitive || type == typeof(string) || type.IsInterface
            || type.Namespace == "System" || type.Namespace?.StartsWith("System.", StringComparison.Ordinal) == true);

    internal static bool IsDictionary(Type type)
        => type.GetInterfaces().Append(type).Any(i => i.IsGenericType
            && i.GetGenericTypeDefinition() is var definition
            && (definition == typeof(IDictionary<,>) || definition == typeof(IReadOnlyDictionary<,>)));

    // The element of an array, as the visitor of the filter finds it.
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

        return enumerable is null || typeof(System.Collections.IDictionary).IsAssignableFrom(type)
            ? null
            : enumerable.GetGenericArguments()[0];
    }

    internal static Type? SchemaTypeOf(TypeReference? reference) => (reference as ExtendedTypeReference)?.Type.Source;

    internal static bool IsGeneric(Type? type, Type definition)
        => type is { IsGenericType: true } && type.GetGenericTypeDefinition() == definition;

    private static Type Unwrap(Type type) => Nullable.GetUnderlyingType(type) ?? type;
}

/// <summary>
/// Takes out of the filter types of the schema what the library cannot turn into SQL: a property that is not a column, a
/// <c>JsonElement</c>, a <c>byte[]</c>, a dictionary that is not a map with a filter of the library, a property of a type of the
/// framework that is no row, and the elements of an array that are arrays, maps or no rows (HC-07). The client cannot ask for
/// what the schema does not have.
/// </summary>
internal sealed class AthenaFilterCleanup : TypeInterceptor
{
    public override void OnBeforeRegisterDependencies(ITypeDiscoveryContext discoveryContext, TypeSystemConfiguration configuration)
    {
        if (configuration is not FilterInputTypeConfiguration filter)
        {
            return;
        }

        var properties = filter.Fields.OfType<FilterFieldConfiguration>().Where(f => f.Member is PropertyInfo).ToArray();

        if (properties.Length > 0)
        {
            var convention = discoveryContext.DescriptorContext.GetFilterConvention(filter.Scope);
            bool HasMapFilter(Type type) => AthenaTranslatable.IsGeneric(MapFilterOf(convention, type), typeof(AthenaMapFilterInputType<>));

            foreach (var field in properties)
            {
                // The entity is the type the property was read from: the entity type of a filter type may be a marker.
                var property = (PropertyInfo)field.Member!;

                if (TryMap(property.ReflectedType ?? property.DeclaringType) is { } map && !AthenaTranslatable.IsFilterable(map, property, HasMapFilter))
                {
                    filter.Fields.Remove(field);
                }
            }
        }

        foreach (var operation in filter.Fields.OfType<FilterOperationFieldConfiguration>().ToArray())
        {
            if (operation.Id is DefaultFilterOperations.Some or DefaultFilterOperations.All or DefaultFilterOperations.None
                && !AthenaTranslatable.IsFilterableElement(AthenaTranslatable.SchemaTypeOf(operation.Type)))
            {
                filter.Fields.Remove(operation);
            }
        }
    }

    private static Type? MapFilterOf(IFilterConvention convention, Type type)
    {
        try
        {
            return AthenaTranslatable.SchemaTypeOf(convention.GetFieldType(type));
        }
        catch (Exception ex) when (ex is SchemaException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    internal static AthenaEntityMap? TryMap(Type? entity)
    {
        if (entity is null)
        {
            return null;
        }

        try
        {
            return AthenaEntityMap.For(entity);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}

/// <summary>
/// Takes out of the sort types of the schema what the library cannot turn into <c>ORDER BY</c>: a property that is not a column,
/// a <c>JsonElement</c> (the engine does not order <c>json</c>) and a row none of whose fields can be ordered (HC-07). A row that
/// has such fields stays: <c>order</c> names them (MIX-01).
/// </summary>
internal sealed class AthenaSortCleanup : TypeInterceptor
{
    public override void OnBeforeRegisterDependencies(ITypeDiscoveryContext discoveryContext, TypeSystemConfiguration configuration)
    {
        if (configuration is not SortInputTypeConfiguration sort)
        {
            return;
        }

        var untranslatable = sort.Fields
            .OfType<SortFieldConfiguration>()
            .Where(f => f.Member is PropertyInfo property
                && AthenaFilterCleanup.TryMap(property.ReflectedType ?? property.DeclaringType) is { } map
                && !AthenaTranslatable.IsSortable(map, property, AthenaTranslatable.SchemaTypeOf(f.Type)))
            .ToArray();

        // A type with no field at all is no type: what stays is what the type was.
        if (untranslatable.Length == sort.Fields.Count)
        {
            return;
        }

        foreach (var field in untranslatable)
        {
            sort.Fields.Remove(field);
        }
    }
}
