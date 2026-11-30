namespace HotChocolate.Data.Athena;

/// <summary>
/// Says that the rows of one table are of several types (GQL-10): the rows whose discriminator holds one of
/// <paramref name="values"/> are of <paramref name="type"/>. The class that carries the attributes is abstract and has a property
/// with <see cref="AthenaDiscriminatorAttribute"/>; how the client sees it - an interface or a union - is said by
/// <c>[InterfaceType]</c> or <c>[UnionType]</c> of Hot Chocolate, and each subtype is added to the schema with <c>AddType</c>.
/// A subtype that names no value takes the rows of no other one, those without a value too; without it only the rows of the
/// named values are read.
/// </summary>
/// <param name="type">A concrete class derived from the one that carries the attribute.</param>
/// <param name="values">The values of the discriminator, of the type of its property.</param>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class AthenaSubtypeAttribute(Type type, params object[] values) : Attribute
{
    public Type Type { get; } = type;

    public IReadOnlyList<object> Values { get; } = values;
}

/// <summary>
/// Marks the property whose column says which type a row is (GQL-10), see <see cref="AthenaSubtypeAttribute"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AthenaDiscriminatorAttribute : Attribute;
