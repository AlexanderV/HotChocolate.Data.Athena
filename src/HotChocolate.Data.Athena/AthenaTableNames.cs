namespace HotChocolate.Data.Athena;

/// <summary>
/// The names of tables the way the cache compares them (PERF-11): without quotes, in lower case, the parts joined with dots.
/// A shorter name stands for the longer ones that end with it: <c>orders</c> is <c>sales.orders</c> and
/// <c>awsdatacatalog.sales.orders</c> too, <c>sales.orders</c> is not <c>archive.orders</c>.
/// </summary>
internal static class AthenaTableNames
{
    /// <summary>The name that stands for every table.</summary>
    public const string All = "*";

    /// <summary>The name in the form the statements of the gateway have it: <c>Sales."Orders"</c> becomes <c>sales.orders</c>.</summary>
    /// <exception cref="ArgumentException">The name is empty or has an empty part.</exception>
    public static string Normalize(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        var parts = name.Split('.').Select(part => Unquote(part.Trim())).ToArray();

        if (parts.Any(part => part.Length == 0))
        {
            throw new ArgumentException("The name of a table must not be empty and must not have an empty part.", nameof(name));
        }

        return string.Join('.', parts).ToLowerInvariant();
    }

    /// <summary>Whether the table that a statement reads is the one <paramref name="given"/> names; both are normalized.</summary>
    public static bool Matches(string given, string table)
        => string.Equals(given, table, StringComparison.Ordinal) || table.EndsWith('.' + given, StringComparison.Ordinal);

    /// <summary>The names that stand for <paramref name="table"/>: <c>a.b.c</c>, <c>b.c</c> and <c>c</c>.</summary>
    public static IEnumerable<string> Names(string table)
    {
        yield return table;

        for (var dot = table.IndexOf('.'); dot >= 0; dot = table.IndexOf('.', dot + 1))
        {
            yield return table[(dot + 1)..];
        }
    }

    private static string Unquote(string part)
        => part.Length > 1 && (part[0] == '"' && part[^1] == '"' || part[0] == '`' && part[^1] == '`') ? part[1..^1] : part;
}
