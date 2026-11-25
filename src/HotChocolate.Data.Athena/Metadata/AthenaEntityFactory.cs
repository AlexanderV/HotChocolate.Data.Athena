using System.Collections.Concurrent;
using System.Reflection;

namespace HotChocolate.Data.Athena.Metadata;

/// <summary>
/// Says which constructor makes an entity and which column goes into which parameter (TYPE-08). A class with a constructor
/// without parameters is made by it and its properties are set; a record with a positional constructor, or a class with
/// properties that only a constructor sets, is made by the constructor, and what it does not ask for is set afterwards.
/// </summary>
internal sealed class AthenaEntityFactory
{
    private static readonly ConcurrentDictionary<Type, AthenaEntityFactory> s_factories = new();

    private readonly Type _type;
    private readonly ConstructorInfo? _constructor;
    private readonly Dictionary<string, int> _slots = new(StringComparer.OrdinalIgnoreCase);

    private AthenaEntityFactory(Type type)
    {
        _type = type;

        if (type.GetConstructor(Type.EmptyTypes) is not null || type.IsValueType)
        {
            Parameters = [];
            return;
        }

        _constructor = Choose(type);
        Parameters = _constructor.GetParameters();

        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);

        for (var i = 0; i < Parameters.Count; i++)
        {
            var parameter = Parameters[i];

            if (properties.FirstOrDefault(p => string.Equals(p.Name, parameter.Name, StringComparison.OrdinalIgnoreCase)) is not { } property)
            {
                throw new InvalidOperationException(
                    $"The constructor of `{type.Name}` has the parameter `{parameter.Name}`, which no property of the type goes by: a parameter takes the value of the column of the property with its name.");
            }

            if (property.PropertyType != parameter.ParameterType)
            {
                throw new InvalidOperationException(
                    $"The parameter `{parameter.Name}` of the constructor of `{type.Name}` is {parameter.ParameterType.Name}, and the property `{property.Name}` is {property.PropertyType.Name}: they have to be the same type.");
            }

            _slots[property.Name] = i;
        }
    }

    /// <summary>The parameters of the constructor; none when the type is made by a constructor without them.</summary>
    public IReadOnlyList<ParameterInfo> Parameters { get; }

    /// <summary>The type is made by a constructor with parameters.</summary>
    public bool HasParameters => _constructor is not null;

    public static AthenaEntityFactory For(Type type) => s_factories.GetOrAdd(type, static t => new AthenaEntityFactory(t));

    /// <summary>
    /// The properties a constructor with parameters sets; empty for a type made without one, and for a type that
    /// cannot be made: that is found when it is first made, not when its properties are read.
    /// </summary>
    internal static IReadOnlySet<string> BoundProperties(Type type)
    {
        try
        {
            return For(type).HasParameters ? new HashSet<string>(For(type)._slots.Keys, StringComparer.Ordinal) : new HashSet<string>();
        }
        catch (InvalidOperationException)
        {
            return new HashSet<string>();
        }
    }

    /// <summary>The parameter the property of <paramref name="column"/> goes into, <c>-1</c> when it is set afterwards.</summary>
    public int SlotOf(AthenaColumn column) => _slots.GetValueOrDefault(column.Property.Name, -1);

    /// <summary>The arguments of a constructor: what a parameter that no column fills has by default.</summary>
    public object?[] NewArguments()
    {
        var arguments = new object?[Parameters.Count];

        for (var i = 0; i < arguments.Length; i++)
        {
            var parameter = Parameters[i];

            arguments[i] = parameter.HasDefaultValue && parameter.DefaultValue is not DBNull
                ? parameter.DefaultValue
                : parameter.ParameterType.IsValueType ? Activator.CreateInstance(parameter.ParameterType) : null;
        }

        return arguments;
    }

    /// <summary>An entity made by a constructor without parameters.</summary>
    public object CreateEmpty() => Activator.CreateInstance(_type)!;

    /// <summary>An entity made by the constructor with <paramref name="arguments"/>.</summary>
    public object Create(object?[] arguments)
    {
        try
        {
            return _constructor!.Invoke(arguments);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is { } inner)
        {
            throw new InvalidOperationException($"The constructor of `{_type.Name}` failed: {inner.Message}", inner);
        }
    }

    private static ConstructorInfo Choose(Type type)
    {
        var constructors = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance);

        if (constructors.Length == 0)
        {
            throw new InvalidOperationException(
                $"`{type.Name}` has no public constructor, so no entity of it can be made. Give it one: a constructor without parameters, or one whose parameters are its properties.");
        }

        var marked = constructors.Where(c => c.IsDefined(typeof(AthenaConstructorAttribute))).ToArray();

        if (marked.Length > 1)
        {
            throw new InvalidOperationException($"`{type.Name}` has {marked.Length} constructors with [AthenaConstructor]: it is one.");
        }

        if (marked.Length == 1)
        {
            return marked[0];
        }

        var longest = constructors.Max(c => c.GetParameters().Length);
        var candidates = constructors.Where(c => c.GetParameters().Length == longest).ToArray();

        return candidates.Length == 1
            ? candidates[0]
            : throw new InvalidOperationException(
                $"`{type.Name}` has {candidates.Length} constructors of {longest} parameter{(longest == 1 ? "" : "s")}: mark the one that makes the entity with [AthenaConstructor].");
    }
}

/// <summary>
/// Marks the constructor that makes the entity when the type has several of them with parameters (TYPE-08). A type with a constructor
/// without parameters, or with a single one, needs no mark. Each parameter takes the value of the column of the property with its name.
/// </summary>
[AttributeUsage(AttributeTargets.Constructor)]
public sealed class AthenaConstructorAttribute : Attribute;
