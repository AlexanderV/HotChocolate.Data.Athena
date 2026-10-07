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
