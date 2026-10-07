namespace HotChocolate.Data.Athena;

/// <summary>
/// Describes the <c>row</c> a class is mapped to.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class AthenaRowAttribute : Attribute
{
    /// <summary>
    /// The fields of the row have no names: <c>row(double, double)</c>. The properties are matched to the
    /// fields by their order in the class.
    /// </summary>
    public bool Positional { get; set; }
}
