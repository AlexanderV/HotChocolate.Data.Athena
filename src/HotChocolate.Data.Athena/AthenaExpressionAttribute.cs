namespace HotChocolate.Data.Athena;

/// <summary>
/// Maps a property to a SQL expression instead of a column. The expression is trusted code:
/// it is put into the statement as is and must never contain user input.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AthenaExpressionAttribute(string sql) : Attribute
{
    public string Sql { get; } = sql;

    /// <summary>
    /// The property is as protected as the columns its expression reads: where <see cref="IAthenaColumnAuthorizer"/>
    /// forbids one of them, the property is forbidden for the same use, and where one of them is masked
    /// (<see cref="AthenaColumnMask"/>), the expression reads the masked value. <c>false</c> leaves the property
    /// with the rules of its own only — for a value that reveals nothing of what it is computed from.
    /// </summary>
    public bool InheritAccess { get; set; } = true;
}
