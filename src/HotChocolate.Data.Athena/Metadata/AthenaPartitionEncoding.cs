using System.Globalization;
using System.Text.RegularExpressions;
using HotChocolate.Data.Athena.Sql;

namespace HotChocolate.Data.Athena.Metadata;

/// <summary>
/// A date that the table stores in its partition columns in another form: as text in a format of its own,
/// or split into year, month and day. The entity sees a date; predicates are written against the stored
/// form, because Athena prunes partitions only by comparisons with the partition columns themselves.
/// </summary>
internal abstract partial class AthenaPartitionEncoding
{
    /// <summary>The expression that turns the stored form into the date.</summary>
    public abstract string ValueExpression { get; }

    /// <summary>
    /// Compares the stored form with <paramref name="value"/>: a predicate that is complete in itself.
    /// <c>null</c> when the stored form cannot be compared this way; the caller compares
    /// <see cref="ValueExpression"/> then, which is correct but reads every partition.
    /// </summary>
    /// <param name="comparison">One of <c>=</c>, <c>&gt;</c>, <c>&gt;=</c>, <c>&lt;</c>, <c>&lt;=</c>.</param>
    /// <param name="value">A <see cref="DateOnly"/>, <see cref="DateTime"/> or <see cref="DateTimeOffset"/>.</param>
    public abstract string? Compare(string comparison, object value);

    /// <summary><c>column IN (values)</c> against the stored form, or <c>null</c> when a value is missing.</summary>
    public string? In(IReadOnlyCollection<object?> values)
    {
        if (values.Count == 0 || values.Any(value => value is null))
        {
            return null;
        }

        var tests = values.Select(value => Compare("=", value!)).ToArray();

        return tests.Any(test => test is null) ? null : tests.Length == 1 ? tests[0] : $"({string.Join(" OR ", tests)})";
    }

    /// <summary>Reads the attribute of <paramref name="property"/>; <c>null</c> when the column is stored as it is.</summary>
    /// <exception cref="InvalidOperationException">The attribute does not fit the property.</exception>
    public static AthenaPartitionEncoding? Create(System.Reflection.PropertyInfo property, AthenaPartitionAttribute? partition, string column)
    {
        if (partition is null)
        {
            return null;
        }

        var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
        var name = $"{property.DeclaringType?.Name}.{property.Name}";
        var parts = new[] { partition.Year, partition.Month, partition.Day };

        if (partition.Format is null && parts.All(part => part is null))
        {
            return null;
        }

        if (property.IsDefined(typeof(AthenaExpressionAttribute), false))
        {
            throw new InvalidOperationException($"`{name}` has [AthenaExpression]: a format or parts of a partition cannot be combined with it.");
        }

        if (partition.Format is { } format)
        {
            if (parts.Any(part => part is not null))
            {
                throw new InvalidOperationException($"[AthenaPartition] of `{name}` sets both a format and parts.");
            }

            if (type != typeof(DateOnly) && type != typeof(DateTime))
            {
                throw new InvalidOperationException($"[AthenaPartition(Format = ...)] of `{name}` needs a DateOnly or DateTime property.");
            }

            return new Text(PrestoSqlFormatter.QuoteIdentifier(column), format, type == typeof(DateOnly), name);
        }

        if (parts.Any(part => part is null))
        {
            throw new InvalidOperationException($"[AthenaPartition] of `{name}` needs all of Year, Month and Day.");
        }

        if (type != typeof(DateOnly))
        {
            throw new InvalidOperationException($"[AthenaPartition(Year = ..., Month = ..., Day = ...)] of `{name}` needs a DateOnly property.");
        }

        return new Parts(parts.Select(part => PrestoSqlFormatter.QuoteIdentifier(part!)).ToArray(), partition.TextParts);
    }

    private static DateTime ToDateTime(object value)
        => value switch
        {
            DateOnly date => date.ToDateTime(TimeOnly.MinValue),
            DateTime time => time,
            DateTimeOffset moment => moment.UtcDateTime,
            _ => throw new ArgumentException($"A date was expected, not {value.GetType().Name}.", nameof(value))
        };

    // yyyy, MM, dd, HH, mm, ss and whatever is not a letter between them.
    [GeneratedRegex(@"\G(?:(yyyy|MM|dd|HH|mm|ss)|[^A-Za-z'])")]
    private static partial Regex FormatToken();

    /// <summary>Text in a format: <c>dt = '2024/01/15'</c>.</summary>
    private sealed class Text : AthenaPartitionEncoding
    {
        private static readonly string[] s_order = ["yyyy", "MM", "dd", "HH", "mm", "ss"];

        private readonly string _column;
        private readonly string _format;
        private readonly bool _sortsLikeDates;

        public Text(string column, string format, bool isDate, string name)
        {
            var fields = new List<string>();
            var position = 0;

            while (position < format.Length)
            {
                var token = FormatToken().Match(format, position);

                // The same letters mean the same in .NET and in the engine (Joda) only for these fields.
                if (!token.Success)
                {
                    throw new InvalidOperationException(
                        $"The format `{format}` of `{name}` may consist of yyyy, MM, dd, HH, mm, ss and separators that are not letters.");
                }

                if (token.Groups[1].Success)
                {
                    fields.Add(token.Value);
                }

                position += token.Length;
            }

            _column = column;
            _format = format;

            // Text sorts like the dates it holds when it starts with the year and goes on without a gap.
            _sortsLikeDates = fields.Count > 0 && fields.SequenceEqual(s_order.Take(fields.Count));

            var parsed = $"parse_datetime({column}, {PrestoSqlFormatter.FormatString(format)})";
            ValueExpression = isDate ? $"CAST({parsed} AS date)" : $"CAST({parsed} AS timestamp)";
        }

        public override string ValueExpression { get; }

        public override string? Compare(string comparison, object value)
            => comparison == "=" || _sortsLikeDates
                ? $"{_column} {comparison} {PrestoSqlFormatter.FormatString(ToDateTime(value).ToString(_format, CultureInfo.InvariantCulture))}"
                : null;
    }

    /// <summary>Year, month and day in columns of their own.</summary>
    private sealed class Parts(string[] columns, bool text) : AthenaPartitionEncoding
    {
        public override string ValueExpression { get; } = text
            ? $"date({columns[0]} || '-' || {columns[1]} || '-' || {columns[2]})"
            : $"date(format('%04d-%02d-%02d', {columns[0]}, {columns[1]}, {columns[2]}))";

        public override string Compare(string comparison, object value)
        {
            var date = ToDateTime(value);
            string[] literals = text
                ? [$"'{date:yyyy}'", $"'{date:MM}'", $"'{date:dd}'"]
                : [date.Year.ToString(CultureInfo.InvariantCulture), date.Month.ToString(CultureInfo.InvariantCulture), date.Day.ToString(CultureInfo.InvariantCulture)];

            if (comparison == "=")
            {
                return $"({string.Join(" AND ", columns.Select((column, i) => $"{column} = {literals[i]}"))})";
            }

            // (y > Y OR (y = Y AND (m > M OR (m = M AND d >= D)))): every level is a comparison with one column.
            var strict = comparison[..1];
            var sql = $"{columns[2]} {comparison} {literals[2]}";

            for (var i = 1; i >= 0; i--)
            {
                sql = $"({columns[i]} {strict} {literals[i]} OR ({columns[i]} = {literals[i]} AND {sql}))";
            }

            return sql;
        }
    }
}
