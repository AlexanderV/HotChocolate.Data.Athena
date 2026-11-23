namespace HotChocolate.Data.Athena;

/// <summary>
/// The memory the values of a result take as .NET strings: two bytes per character, without what the objects
/// around them take. <see cref="AthenaOptions.MaxResultBytes"/> and <see cref="AthenaOptions.CacheMaxBytes"/> count it.
/// </summary>
internal static class AthenaResultSize
{
    public static long Of(IEnumerable<string?> values) => values.Sum(value => (long)(value?.Length ?? 0) * sizeof(char));

    public static long Of(AthenaResultSet result) => Of(result.Columns) + result.Rows.Sum(Of);
}
