using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Decides which columns the current user sees masked. Unlike <see cref="IAthenaColumnAuthorizer"/>, which
/// rejects the query, a mask lets it run: the engine computes the masked value, the real one never leaves Athena.
/// </summary>
public interface IAthenaColumnMasker
{
    /// <summary>Returns the mask of the column, or <c>null</c> when the current user sees it as it is.</summary>
    AthenaColumnMask? GetMask(Type entityType, PropertyInfo property);
}

/// <summary>
/// What is read instead of the value of a column. Everything the client does with the column — selecting,
/// filtering, sorting, grouping, aggregating — is done with the masked value.
/// </summary>
public sealed class AthenaColumnMask
{
    private readonly Func<string, string> _render;
    private readonly bool _textOnly;

    private AthenaColumnMask(string name, Func<string, string> render, bool textOnly)
    {
        Name = name;
        _render = render;
        _textOnly = textOnly;
    }

    /// <summary>The name of the mask in error messages.</summary>
    public string Name { get; }

    /// <summary>
    /// <c>NULL</c> of the type of the column. The property has to accept <c>null</c>
    /// (or a default value, see <see cref="AthenaNullHandling.UseDefault"/>).
    /// </summary>
    public static AthenaColumnMask Null { get; } = new(nameof(Null), value => $"IF(false, {value})", textOnly: false);

    /// <summary>
    /// The SHA-256 hash of a text column as lower-case hex: equal values stay equal, so the column can still be
    /// grouped and joined by. Short or guessable values (phone numbers, e-mail addresses) can be found by hashing
    /// candidates; a <paramref name="salt"/> that is kept secret prevents that.
    /// </summary>
    public static AthenaColumnMask Sha256(string? salt = null)
        => new(
            nameof(Sha256),
            value => salt is null
                ? $"lower(to_hex(sha256(to_utf8({value}))))"
                : $"lower(to_hex(sha256(to_utf8(concat({PrestoSqlFormatter.FormatString(salt)}, {value})))))",
            textOnly: true);

    /// <summary>
    /// A part of a text column is replaced: <c>regexp_replace(column, pattern, replacement)</c>.
    /// The pattern is a Java regular expression, <c>$1</c> in the replacement refers to its first group.
    /// </summary>
    public static AthenaColumnMask Replace(string pattern, string replacement)
    {
        ArgumentException.ThrowIfNullOrEmpty(pattern);
        ArgumentNullException.ThrowIfNull(replacement);

        return new(
            nameof(Replace),
            value => $"regexp_replace({value}, {PrestoSqlFormatter.FormatString(pattern)}, {PrestoSqlFormatter.FormatString(replacement)})",
            textOnly: true);
    }

    /// <summary>Keeps the first <paramref name="count"/> characters of a text column, the rest becomes <paramref name="mask"/>.</summary>
    public static AthenaColumnMask KeepFirst(int count, char mask = '*')
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        // Every character that has at least `count` characters before it.
        return new(
            nameof(KeepFirst),
            value => $"regexp_replace({value}, {PrestoSqlFormatter.FormatString($"(?<=.{{{count.ToString(CultureInfo.InvariantCulture)}}}).")}, {Replacement(mask)})",
            textOnly: true);
    }

    /// <summary>Keeps the last <paramref name="count"/> characters of a text column, the rest becomes <paramref name="mask"/>.</summary>
    public static AthenaColumnMask KeepLast(int count, char mask = '*')
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        // Every character that has at least `count` characters after it.
        return new(
            nameof(KeepLast),
            value => $"regexp_replace({value}, {PrestoSqlFormatter.FormatString($".(?=.{{{count.ToString(CultureInfo.InvariantCulture)}}})")}, {Replacement(mask)})",
            textOnly: true);
    }

    /// <summary>
    /// An expression of the server: <c>{0}</c> stands for the column, e.g. <c>date_trunc('month', {0})</c> or
    /// <c>round({0}, -3)</c>. Its result has to fit the type of the property. The text is SQL — never build it
    /// from what a client sent.
    /// </summary>
    public static AthenaColumnMask Sql(string template)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(template);

        if (!template.Contains("{0}", StringComparison.Ordinal))
        {
            throw new ArgumentException("The template has to contain {0}, the place of the column.", nameof(template));
        }

        return new(nameof(Sql), value => template.Replace("{0}", value, StringComparison.Ordinal), textOnly: false);
    }

    // `$` and `\` have a meaning in the replacement of regexp_replace.
    private static string Replacement(char mask)
        => PrestoSqlFormatter.FormatString(mask is '$' or '\\' ? $"\\{mask}" : mask.ToString());

    /// <summary>Returns <paramref name="column"/> as the client sees it.</summary>
    /// <exception cref="InvalidOperationException">The mask does not fit the type of the property.</exception>
    internal AthenaColumn Apply(AthenaColumn column)
    {
        var type = Nullable.GetUnderlyingType(column.Property.PropertyType) ?? column.Property.PropertyType;
        var name = $"{column.Property.DeclaringType?.Name}.{column.Property.Name}";

        if (_textOnly && type != typeof(string))
        {
            throw new InvalidOperationException(
                $"The mask {Name} needs a text column, `{name}` is {type.Name}. Use {nameof(Null)} or {nameof(Sql)}(...).");
        }

        if (ReferenceEquals(this, Null) && !column.IsNullable && column.NullHandling != AthenaNullHandling.UseDefault)
        {
            throw new InvalidOperationException(
                $"The mask {Name} returns NULL, which `{name}` does not accept. Make the property nullable "
                + "or set [AthenaColumn(NullHandling = AthenaNullHandling.UseDefault)].");
        }

        return column with
        {
            // The padding of char(n) is removed before the value is masked.
            Expression = _render(column.ValueSql),
            Encoding = null,
            IsFixedLength = false,
            IsMasked = true,
            MaskedReads = null
        };
    }
}

/// <summary>
/// The mask of one property, see <c>AddAthenaColumnMask</c>.
/// </summary>
internal sealed class AthenaPropertyMasker(
    Type entityType,
    string property,
    AthenaColumnMask mask,
    Func<IServiceProvider, bool>? when,
    IServiceProvider services) : IAthenaColumnMasker
{
    private bool? _applies;

    public AthenaColumnMask? GetMask(Type entity, PropertyInfo info)
        => entity == entityType && info.Name == property && (_applies ??= when?.Invoke(services) ?? true) ? mask : null;

    public static string GetName<T, TValue>(Expression<Func<T, TValue>> property)
        => AthenaEntityMap.For<T>().GetColumn(property).Property.Name;
}
