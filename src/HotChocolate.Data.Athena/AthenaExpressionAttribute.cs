namespace HotChocolate.Data.Athena;

/// <summary>
/// Maps a property to a SQL expression instead of a column. The expression is trusted code:
/// it is put into the statement as is and must never contain user input.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AthenaExpressionAttribute(string sql) : Attribute
{
    public string Sql { get; } = sql;
}
