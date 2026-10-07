namespace HotChocolate.Data.Athena;

/// <summary>
/// What happens when a column returns <c>NULL</c> for a property that does not accept it.
/// </summary>
public enum AthenaNullHandling
{
    /// <summary>The field fails with <see cref="AthenaErrorCodes.NullValue"/>, naming the column and the row.</summary>
    Error,

    /// <summary>The property keeps the value it has after construction: <c>0</c>, <c>false</c> or its initializer.</summary>
    UseDefault
}

/// <summary>
/// What happens when a value cannot be converted to the type of its property.
/// </summary>
public enum AthenaInvalidValueHandling
{
    /// <summary>The field fails with <see cref="AthenaErrorCodes.InvalidValue"/>, naming the column and the row.</summary>
    Error,

    /// <summary>The value is read as <c>NULL</c>; for a property that does not accept it <see cref="AthenaNullHandling"/> decides.</summary>
    UseNull
}

/// <summary>
/// What happens to <c>NaN</c> and <c>±Infinity</c> in <c>double</c> and <c>real</c> columns.
/// The GraphQL type <c>Float</c> cannot carry them.
/// </summary>
public enum AthenaNonFiniteHandling
{
    /// <summary>The field fails with <see cref="AthenaErrorCodes.InvalidValue"/>, naming the column and the row.</summary>
    Error,

    /// <summary>The value is read as <c>NULL</c>; for a property that does not accept it <see cref="AthenaNullHandling"/> decides.</summary>
    UseNull,

    /// <summary>The value reaches the property unchanged, for fields with a scalar of their own or for server code.</summary>
    Keep
}
