using HotChocolate.Data.Filters;
using HotChocolate.Types;

namespace HotChocolate.Data.Athena;

/// <summary>
/// One entry of a <c>map</c> column, as the filter sees it: <c>map_entries(map)</c> is an array of rows without field
/// names, <c>x[1]</c> is the key and <c>x[2]</c> the value.
/// </summary>
/// <typeparam name="TValue">The type of the values of the map.</typeparam>
[AthenaRow(Positional = true)]
public sealed class AthenaMapEntry<TValue>
{
    /// <summary>The key.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>The value.</summary>
    public TValue? Value { get; set; }
}

/// <summary>The filter of one entry of a map: <c>key</c> and <c>value</c> with the operators of their types.</summary>
public sealed class AthenaMapEntryFilterInputType<TValue> : FilterInputType<AthenaMapEntry<TValue>>
{
    protected override void Configure(IFilterInputTypeDescriptor<AthenaMapEntry<TValue>> descriptor)
        => descriptor.Name($"{AthenaMapFilters.Name<TValue>()}MapEntryFilterInput");
}

/// <summary>
/// The filter of a <c>map(varchar, V)</c> column: <c>some</c>, <c>all</c>, <c>none</c> and <c>any</c> over its entries,
/// and <c>hasKey</c> for the presence of a key.
/// </summary>
public sealed class AthenaMapFilterInputType<TValue> : ListFilterInputType<AthenaMapEntryFilterInputType<TValue>>
{
    protected override void Configure(IFilterInputTypeDescriptor descriptor)
    {
        base.Configure(descriptor);

        descriptor.Name($"{AthenaMapFilters.Name<TValue>()}MapFilterInput");
        descriptor.Operation(AthenaFilterOperations.HasKey)
            .Type<StringType>()
            .Description("The map has this key, whatever its value.");
    }
}

/// <summary>Configures the filter convention of <c>AddAthenaFiltering</c>.</summary>
public static class AthenaFilterConventionExtensions
{
    /// <summary>
    /// Gives the maps with string keys and values of <typeparamref name="TValue"/> (<c>Dictionary</c>, <c>IDictionary</c>,
    /// <c>IReadOnlyDictionary</c>) a filter. The maps of <see cref="string"/>, <see cref="int"/>, <see cref="long"/>,
    /// <see cref="double"/> and <see cref="bool"/> have one already; call it in the <c>configure</c> of
    /// <c>AddAthenaFiltering</c> for another type, <see cref="Guid"/> for instance.
    /// </summary>
    public static IFilterConventionDescriptor BindAthenaMap<TValue>(this IFilterConventionDescriptor convention)
    {
        AthenaMapFilters.Bind(convention, typeof(TValue));

        return convention;
    }
}

internal static class AthenaMapFilters
{
    // The value types of the maps that get a filter without a configuration. Others: BindAthenaMap<TValue>().
    public static readonly Type[] ValueTypes = [typeof(string), typeof(int), typeof(long), typeof(double), typeof(bool)];

    public static string Name<TValue>() => (Nullable.GetUnderlyingType(typeof(TValue)) ?? typeof(TValue)).Name;

    /// <summary>The type of the values when <paramref name="type"/> is a map with string keys, else <c>null</c>.</summary>
    public static Type? GetValueType(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        var dictionary = type.GetInterfaces().Append(type).FirstOrDefault(i =>
            i.IsGenericType
            && i.GetGenericTypeDefinition() is var definition
            && (definition == typeof(IDictionary<,>) || definition == typeof(IReadOnlyDictionary<,>))
            && i.GetGenericArguments()[0] == typeof(string));

        return dictionary?.GetGenericArguments()[1];
    }

    public static void Bind(IFilterConventionDescriptor convention, Type valueType)
    {
        var filter = typeof(AthenaMapFilterInputType<>).MakeGenericType(valueType);

        foreach (var map in new[] { typeof(Dictionary<,>), typeof(IDictionary<,>), typeof(IReadOnlyDictionary<,>) })
        {
            convention.BindRuntimeType(map.MakeGenericType(typeof(string), valueType), filter);
        }
    }
}
