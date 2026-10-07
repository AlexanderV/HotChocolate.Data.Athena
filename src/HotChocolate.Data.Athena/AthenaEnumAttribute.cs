namespace HotChocolate.Data.Athena;

/// <summary>
/// How the members of an enum are stored in Athena.
/// </summary>
public enum AthenaEnumStorage
{
    /// <summary>
    /// As text: the name of the member, or the value of its
    /// <see cref="System.Runtime.Serialization.EnumMemberAttribute"/>.
    /// </summary>
    Name,

    /// <summary>As the integer value of the member.</summary>
    Number
}

/// <summary>
/// Declares how an enum is stored in Athena. Without it the members are stored by name.
/// </summary>
[AttributeUsage(AttributeTargets.Enum)]
public sealed class AthenaEnumAttribute(AthenaEnumStorage storage) : Attribute
{
    public AthenaEnumStorage Storage { get; } = storage;
}
