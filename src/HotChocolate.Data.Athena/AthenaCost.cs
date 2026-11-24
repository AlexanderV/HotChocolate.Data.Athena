namespace HotChocolate.Data.Athena;

/// <summary>
/// What a query costs by the rule Athena bills with: the bytes scanned, rounded up to a whole megabyte, with a
/// minimum per query, at a price per terabyte. It is an estimate for the people who run the gateway and their
/// clients, not the bill: the bill of the account is the only authority on it.
/// </summary>
internal static class AthenaCost
{
    private const long Megabyte = 1_048_576;
    private const decimal Terabyte = 1_099_511_627_776m;

    /// <summary>The bytes of <paramref name="scanned"/> as they are billed.</summary>
    public static long BilledBytes(long scanned, long minimum)
    {
        var rounded = (scanned + Megabyte - 1) / Megabyte * Megabyte;

        return Math.Max(rounded, minimum);
    }

    /// <summary>The price of <paramref name="bytes"/> at <paramref name="pricePerTerabyte"/>.</summary>
    public static decimal Price(long bytes, decimal pricePerTerabyte) => bytes * pricePerTerabyte / Terabyte;
}
