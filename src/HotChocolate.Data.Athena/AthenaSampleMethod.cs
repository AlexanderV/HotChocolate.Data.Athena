namespace HotChocolate.Data.Athena;

public enum AthenaSampleMethod
{
    /// <summary>Samples rows; the whole table is still read.</summary>
    Bernoulli,

    /// <summary>Samples whole splits of the data, which reduces the scanned bytes.</summary>
    System
}
