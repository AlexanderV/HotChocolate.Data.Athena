using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;

namespace HotChocolate.Data.Athena.Metadata;

/// <summary>A type the rows of a hierarchy can be, with the values of the discriminator that say so; none for the rest.</summary>
internal sealed record AthenaSubtype(Type Type, IReadOnlyList<object> Values)
{
    public bool IsFallback => Values.Count == 0;
}

/// <summary>
/// What a type of a hierarchy over one table (GQL-10) stands for: the subtypes its rows can be, and what the discriminator holds in
/// them. A type that is not part of a hierarchy has none.
/// </summary>
internal sealed class AthenaHierarchy
{
    private static readonly ConcurrentDictionary<Type, AthenaHierarchy?> s_hierarchies = new();

    private AthenaHierarchy(Type type, Type root)
    {
        Type = type;
        Root = root;

        var marked = root.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.IsDefined(typeof(AthenaDiscriminatorAttribute), inherit: true))
            .ToArray();

        Discriminator = marked.Length == 1
            ? marked[0]
            : throw new InvalidOperationException(
                $"`{root.Name}` has subtypes and {marked.Length} properties with [AthenaDiscriminator]: mark the one whose column says which type a row is.");

        if (!root.IsAbstract)
        {
            throw new InvalidOperationException(
                $"`{root.Name}` has subtypes and is not abstract: a row is of one of its subtypes, one without values takes the rest.");
        }

        var declared = Declare(root, Discriminator);

        Subtypes = declared.Where(s => type.IsAssignableFrom(s.Type)).ToArray();

        if (Subtypes.Count == 0)
        {
            throw new InvalidOperationException(
                $"`{type.Name}` derives from `{root.Name}`, which does not name it or a type derived from it in [AthenaSubtype].");
        }

        Excluded = declared.Where(s => !type.IsAssignableFrom(s.Type)).SelectMany(s => s.Values).ToArray();
    }

    /// <summary>The type that is queried.</summary>
    public Type Type { get; }

    /// <summary>The class that declares the subtypes.</summary>
    public Type Root { get; }

    public PropertyInfo Discriminator { get; }

    /// <summary>The subtypes the rows of <see cref="Type"/> can be.</summary>
    public IReadOnlyList<AthenaSubtype> Subtypes { get; }

    /// <summary>The values of the subtypes that the rows of <see cref="Type"/> are not.</summary>
    public IReadOnlyList<object> Excluded { get; }

    /// <summary>The rows can be of other types than the queried one, so the discriminator is read.</summary>
    public bool IsPolymorphic => Subtypes.Count > 1 || Subtypes[0].Type != Type;

    public AthenaSubtype? Fallback => Subtypes.FirstOrDefault(s => s.IsFallback);

    /// <summary>The subtype of a row whose discriminator holds <paramref name="value"/>, <c>null</c> when no type takes it.</summary>
    public AthenaSubtype? Of(object? value)
        => (value is null ? null : Subtypes.FirstOrDefault(s => s.Values.Contains(value))) ?? Fallback;

    /// <summary>
    /// The queried type, the classes between it and the root, and its subtypes with the classes between them: what a policy that
    /// is registered for any of them has a say in.
    /// </summary>
    public IReadOnlyList<Type> RelatedTypes
        => _relatedTypes ??= [.. Subtypes.Select(s => s.Type).Prepend(Type).SelectMany(Chain).Distinct()];

    private IReadOnlyList<Type>? _relatedTypes;

    /// <summary><paramref name="type"/> and its base types up to the root.</summary>
    public IEnumerable<Type> Chain(Type type)
    {
        for (var current = type; current is not null && Root.IsAssignableFrom(current); current = current.BaseType)
        {
            yield return current;
        }
    }

    public static AthenaHierarchy? For(Type type) => s_hierarchies.GetOrAdd(type, static t => Create(t));

    private static AthenaHierarchy? Create(Type type)
    {
        Type? root = null;

        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.IsDefined(typeof(AthenaSubtypeAttribute), inherit: false))
            {
                root = root is null
                    ? current
                    : throw new InvalidOperationException(
                        $"`{root.Name}` and its base `{current.Name}` both have [AthenaSubtype]: name every subtype on `{current.Name}`.");
            }
        }

        return root is null ? null : new AthenaHierarchy(type, root);
    }

    private static List<AthenaSubtype> Declare(Type root, PropertyInfo discriminator)
    {
        var valueType = Nullable.GetUnderlyingType(discriminator.PropertyType) ?? discriminator.PropertyType;
        var subtypes = new List<AthenaSubtype>();
        var taken = new HashSet<object>();

        foreach (var attribute in root.GetCustomAttributes<AthenaSubtypeAttribute>(inherit: false))
        {
            var type = attribute.Type;

            if (type.IsAbstract || !type.IsSubclassOf(root))
            {
                throw new InvalidOperationException(
                    $"[AthenaSubtype] of `{root.Name}` names `{type.Name}`, which does not derive from it or is abstract.");
            }

            if (subtypes.Any(s => s.Type == type))
            {
                throw new InvalidOperationException($"[AthenaSubtype] of `{root.Name}` names `{type.Name}` twice: give all its values at once.");
            }

            var values = attribute.Values.Select(value => Convert(root, valueType, value)).ToArray();

            if (values.FirstOrDefault(v => !taken.Add(v)) is { } repeated)
            {
                throw new InvalidOperationException($"[AthenaSubtype] of `{root.Name}` gives the value `{repeated}` to more than one subtype.");
            }

            subtypes.Add(new AthenaSubtype(type, values));
        }

        return subtypes.Count(s => s.IsFallback) > 1
            ? throw new InvalidOperationException($"[AthenaSubtype] of `{root.Name}` has more than one subtype that names no value: only one takes the rest.")
            : subtypes;
    }

    // An attribute carries constants: they are turned into the type the property holds.
    private static object Convert(Type root, Type type, object? value)
    {
        try
        {
            return value switch
            {
                null => throw new InvalidCastException(),
                _ when type.IsInstanceOfType(value) => value,
                string text when type.IsEnum => Enum.Parse(type, text),
                _ when type.IsEnum => Enum.ToObject(type, value),
                string text when type == typeof(Guid) => Guid.Parse(text),
                _ => System.Convert.ChangeType(value, type, CultureInfo.InvariantCulture)
            };
        }
        catch (Exception ex) when (ex is InvalidCastException or FormatException or OverflowException or ArgumentException)
        {
            throw new InvalidOperationException(
                $"[AthenaSubtype] of `{root.Name}` has the value `{value ?? "null"}`, which is not a {type.Name}, the type of its discriminator.");
        }
    }
}
