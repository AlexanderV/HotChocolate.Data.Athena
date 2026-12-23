using System.Text.RegularExpressions;

namespace HotChocolate.Data.Athena.Metadata;

/// <summary>The SQL type a value is converted to by <see cref="AthenaColumnAttribute.TryCast"/>.</summary>
internal static partial class AthenaCastTypes
{
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_ ]*(\(\s*\d+\s*(,\s*\d+\s*)?\))?( with time zone)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Allowed();

    /// <summary>
    /// <paramref name="explicitType"/> when it is a type name, else the type of <paramref name="type"/>; <c>null</c> when there
    /// is none (a <see cref="decimal"/> has a precision of its own, an enum or a collection is no plain value).
    /// </summary>
    /// <exception cref="InvalidOperationException">The explicit type is not a type name.</exception>
    public static string? For(Type type, string? explicitType)
    {
        if (explicitType is not null)
        {
            return Allowed().IsMatch(explicitType.Trim())
                ? explicitType.Trim()
                : throw new InvalidOperationException($"CastType \"{explicitType}\" is not a type name: use letters, digits, spaces, parentheses and commas.");
        }

        type = Nullable.GetUnderlyingType(type) ?? type;

        return type == typeof(string) ? "varchar"
            : type == typeof(int) ? "integer"
            : type == typeof(long) ? "bigint"
            : type == typeof(short) ? "smallint"
            : type == typeof(sbyte) ? "tinyint"
            : type == typeof(double) ? "double"
            : type == typeof(float) ? "real"
            : type == typeof(bool) ? "boolean"
            : type == typeof(DateOnly) ? "date"
            : type == typeof(DateTime) ? "timestamp"
            : type == typeof(DateTimeOffset) ? "timestamp with time zone"
            : type == typeof(Guid) ? "uuid"
            : type == typeof(System.Net.IPAddress) ? "ipaddress"
            : null;
    }
}
