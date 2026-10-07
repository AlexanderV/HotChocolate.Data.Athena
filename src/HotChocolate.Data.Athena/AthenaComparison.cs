namespace HotChocolate.Data.Athena;

public enum AthenaComparison
{
    Equal,
    NotEqual,
    GreaterThan,
    GreaterThanOrEqual,
    LessThan,
    LessThanOrEqual
}

public enum AthenaGroupingMode
{
    /// <summary>One row per combination of the keys.</summary>
    Default,

    /// <summary>Adds subtotal rows for every prefix of the keys and a grand total.</summary>
    Rollup,

    /// <summary>Adds subtotal rows for every combination of the keys.</summary>
    Cube
}
