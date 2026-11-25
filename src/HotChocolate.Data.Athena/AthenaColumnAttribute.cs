namespace HotChocolate.Data.Athena;

/// <summary>
/// Overrides the Athena column a property is mapped to and how its values are read.
/// By default the column is the lower cased property name.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AthenaColumnAttribute : Attribute
{
    private AthenaNullHandling? _nullHandling;
    private AthenaInvalidValueHandling? _invalidValueHandling;
    private AthenaNonFiniteHandling? _nonFiniteNumberHandling;

    public AthenaColumnAttribute()
    {
    }

    public AthenaColumnAttribute(string name) => Name = name;

    public string? Name { get; }

    /// <summary>
    /// The column is <c>char(n)</c>: its values are padded with spaces to the full length. The padding is
    /// removed from the values, and patterns are matched against the text without it. On a collection
    /// it says that the elements are <c>char(n)</c>.
    /// </summary>
    public bool FixedLength { get; set; }

    /// <summary>
    /// The column holds text (or another type) that does not always fit the type of the property, and a row that does not must not
    /// fail the query (SRC-15): the engine reads it as <c>TRY_CAST("column" AS type)</c>, <c>NULL</c> where the value does not
    /// fit. The same expression is used wherever the column is: selected, filtered, sorted, grouped. The property should be
    /// nullable, or have <see cref="NullHandling"/> that lets <c>NULL</c> pass. Not for a partition column.
    /// </summary>
    public bool TryCast { get; set; }

    /// <summary>
    /// The SQL type <see cref="TryCast"/> converts to, for the types that need a precision (<c>decimal(10, 2)</c>) or when the
    /// default for the type of the property is not the one wanted. Letters, digits, spaces, parentheses and commas only.
    /// </summary>
    public string? CastType { get; set; }

    /// <summary>
    /// The column is of the SQL type <c>uuid</c> and the property is a <see cref="Guid"/> (TYPE-06): a value in a filter is written
    /// as <c>UUID '...'</c>, because the engine does not compare a <c>uuid</c> with text. A column of text that holds a guid needs
    /// nothing: its values are text literals, as they are for any other property of this type. Not for a partition column and not
    /// for the key of a relation.
    /// </summary>
    public bool Uuid { get; set; }

    /// <summary>Overrides <see cref="AthenaOptions.NullHandling"/> for this column.</summary>
    public AthenaNullHandling NullHandling
    {
        get => _nullHandling ?? default;
        set => _nullHandling = value;
    }

    /// <summary>Overrides <see cref="AthenaOptions.InvalidValueHandling"/> for this column.</summary>
    public AthenaInvalidValueHandling InvalidValueHandling
    {
        get => _invalidValueHandling ?? default;
        set => _invalidValueHandling = value;
    }

    /// <summary>Overrides <see cref="AthenaOptions.NonFiniteNumberHandling"/> for this column.</summary>
    public AthenaNonFiniteHandling NonFiniteNumberHandling
    {
        get => _nonFiniteNumberHandling ?? default;
        set => _nonFiniteNumberHandling = value;
    }

    internal AthenaNullHandling? NullHandlingOverride => _nullHandling;

    internal AthenaNonFiniteHandling? NonFiniteNumberHandlingOverride => _nonFiniteNumberHandling;

    internal AthenaInvalidValueHandling? InvalidValueHandlingOverride => _invalidValueHandling;
}
