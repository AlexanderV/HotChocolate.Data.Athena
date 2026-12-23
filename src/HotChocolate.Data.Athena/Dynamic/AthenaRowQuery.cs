using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using HotChocolate.Data.Athena.Metadata;

namespace HotChocolate.Data.Athena;

/// <summary>How a column is compared with a value in <see cref="AthenaRowQuery.Where(string, AthenaRowOperator, object?)"/>.</summary>
public enum AthenaRowOperator
{
    Equal,
    NotEqual,
    Greater,
    GreaterOrEqual,
    Less,
    LessOrEqual,

    /// <summary>The text of the column begins with the value.</summary>
    StartsWith,

    /// <summary>The text of the column ends with the value.</summary>
    EndsWith,

    /// <summary>The text of the column contains the value.</summary>
    Contains
}

/// <summary>
/// A query over a table that has no class of its own (HC-10): the columns are named by strings and the rows are <see cref="AthenaRow"/>.
/// What the typed query does it does too, for it is one: the columns the user may not read are not selected, masks and the conditions of
/// the server apply, the check of the partitions, the limits and the timeouts of the settings. Every method returns a new query.
/// </summary>
public sealed class AthenaRowQuery
{
    private readonly RowQuery _query;

    internal AthenaRowQuery(AthenaTableDefinition definition, RowQuery query)
    {
        Definition = definition;
        _query = query;
    }

    /// <summary>The table the query reads.</summary>
    public AthenaTableDefinition Definition { get; }

    /// <summary>Keeps the rows whose column equals the value; <c>null</c> keeps the rows where it is <c>NULL</c>.</summary>
    /// <exception cref="ArgumentException">The table has no such column, or the value does not fit its type.</exception>
    public AthenaRowQuery Where(string column, object? value) => Where(column, AthenaRowOperator.Equal, value);

    /// <summary>Keeps the rows whose column is in the relation to the value.</summary>
    /// <exception cref="ArgumentException">The table has no such column, the value does not fit its type, or the operator does not fit it.</exception>
    public AthenaRowQuery Where(string column, AthenaRowOperator @operator, object? value)
        => new(Definition, _query.Where(column, @operator, value));

    /// <summary>Keeps the rows whose column is one of the values.</summary>
    public AthenaRowQuery WhereIn(string column, IEnumerable<object?> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        return new(Definition, _query.WhereIn(column, values.ToArray()));
    }

    /// <summary>Sorts by the column, instead of what the query was sorted by.</summary>
    public AthenaRowQuery OrderBy(string column, bool descending = false, bool nullsFirst = false)
        => new(Definition, _query.OrderBy(column, descending, nullsFirst, first: true));

    /// <summary>Sorts the rows that are equal by the columns before by this one.</summary>
    public AthenaRowQuery ThenBy(string column, bool descending = false, bool nullsFirst = false)
        => new(Definition, _query.OrderBy(column, descending, nullsFirst, first: false));

    /// <summary>
    /// Reads only these columns (of those the user may read). A table of many columns costs more to read whole: Athena reads what the
    /// query names.
    /// </summary>
    public AthenaRowQuery Select(params string[] columns)
    {
        ArgumentNullException.ThrowIfNull(columns);

        return new(Definition, _query.Select(columns));
    }

    public AthenaRowQuery Skip(int? count) => new(Definition, _query.Skip(count));

    public AthenaRowQuery Take(int? count) => new(Definition, _query.Take(count));

    /// <summary>Reads the rows: at most the limit of the settings (<see cref="AthenaOptions.DefaultLimit"/>) without <see cref="Take"/>.</summary>
    public async Task<IReadOnlyList<AthenaRow>> ToListAsync(CancellationToken cancellationToken = default)
        => await _query.ToListAsync(cancellationToken);

    public async Task<AthenaRow?> FirstOrDefaultAsync(CancellationToken cancellationToken = default)
        => await _query.FirstOrDefaultAsync(cancellationToken);

    public async Task<int> CountAsync(CancellationToken cancellationToken = default)
        => await _query.CountAsync(cancellationToken);

    /// <summary>The statement the query would send, with the values of the conditions in it.</summary>
    public string Print() => _query.Print();

    // The query of the class of the rows, which only the class itself is of: the methods of it are those of the typed one.
    internal abstract class RowQuery
    {
        public abstract RowQuery Where(string column, AthenaRowOperator @operator, object? value);

        public abstract RowQuery WhereIn(string column, object?[] values);

        public abstract RowQuery OrderBy(string column, bool descending, bool nullsFirst, bool first);

        public abstract RowQuery Select(string[] columns);

        public abstract RowQuery Skip(int? count);

        public abstract RowQuery Take(int? count);

        public abstract Task<IReadOnlyList<AthenaRow>> ToListAsync(CancellationToken cancellationToken);

        public abstract Task<AthenaRow?> FirstOrDefaultAsync(CancellationToken cancellationToken);

        public abstract Task<int> CountAsync(CancellationToken cancellationToken);

        public abstract string Print();

        public static RowQuery Create(IAthenaQueryFactory factory, Type rowType, AthenaTable table)
            => (RowQuery)typeof(RowQuery<>)
                .MakeGenericType(rowType)
                .GetMethod(nameof(RowQuery<AthenaRow>.Create), BindingFlags.Public | BindingFlags.Static)!
                .Invoke(null, [factory, table])!;
    }

    internal sealed class RowQuery<T>(AthenaPrestoExecutable<T> query) : RowQuery
        where T : AthenaRow
    {
        private static readonly AthenaEntityMap s_map = AthenaEntityMap.For<T>();

        public static RowQuery Create(IAthenaQueryFactory factory, AthenaTable table)
            => new RowQuery<T>(factory.Query<T>(table));

        public override RowQuery Where(string column, AthenaRowOperator @operator, object? value)
        {
            var found = Find(column);

            if (@operator == AthenaRowOperator.Equal)
            {
                return new RowQuery<T>(query.WhereColumn(found, Convert(found, value)));
            }

            return new RowQuery<T>(query.Where(Predicate(found, @operator, value)));
        }

        public override RowQuery WhereIn(string column, object?[] values)
        {
            var found = Find(column);

            // The values of an IN list are the ones of the column; a NULL in it matches nothing in SQL, so it is not sent.
            return new RowQuery<T>(query.WhereIn(found, values.Select(v => Convert(found, v)).OfType<object>().ToArray()));
        }

        public override RowQuery OrderBy(string column, bool descending, bool nullsFirst, bool first)
            => new RowQuery<T>(query.OrderByColumn(Find(column), descending, nullsFirst, first));

        public override RowQuery Select(string[] columns)
            => new RowQuery<T>(query.SelectOnly(columns.Select(c => Find(c).Name).ToHashSet(StringComparer.OrdinalIgnoreCase)));

        public override RowQuery Skip(int? count) => new RowQuery<T>(query.Skip(count));

        public override RowQuery Take(int? count) => new RowQuery<T>(query.Take(count));

        public override async Task<IReadOnlyList<AthenaRow>> ToListAsync(CancellationToken cancellationToken)
            => await query.ToListAsync(cancellationToken);

        public override async Task<AthenaRow?> FirstOrDefaultAsync(CancellationToken cancellationToken)
            => await query.FirstOrDefaultAsync(cancellationToken);

        public override async Task<int> CountAsync(CancellationToken cancellationToken)
            => await query.CountAsync(cancellationToken);

        public override string Print() => query.Print();

        private static AthenaColumn Find(string column)
        {
            ArgumentNullException.ThrowIfNull(column);

            return s_map.FindByColumn(column)
                ?? throw new ArgumentException($"The table has no column `{column}`.", nameof(column));
        }

        private static Expression<Func<T, bool>> Predicate(AthenaColumn column, AthenaRowOperator @operator, object? value)
        {
            var type = column.Property.PropertyType;
            var row = Expression.Parameter(typeof(T), "row");
            var property = Expression.Property(row, column.Property);

            if (@operator is AthenaRowOperator.StartsWith or AthenaRowOperator.EndsWith or AthenaRowOperator.Contains)
            {
                if (type != typeof(string) || value is not string text)
                {
                    throw new ArgumentException($"`{@operator}` compares the text of a column with a text: `{column.Name}` is a {type.Name}.", nameof(@operator));
                }

                var method = typeof(string).GetMethod(@operator.ToString(), [typeof(string)])!;

                return Expression.Lambda<Func<T, bool>>(Expression.Call(property, method, Expression.Constant(text)), row);
            }

            if (value is null)
            {
                throw new ArgumentException($"`{@operator}` has no value to compare with: use Where(\"{column.Name}\", null) for NULL.", nameof(value));
            }

            // A column that can be NULL is compared as it is: NULL is not greater than anything, nor less.
            return Expression.Lambda<Func<T, bool>>(Compare(property, Expression.Constant(Convert(column, value), type), @operator), row);
        }

        private static Expression Compare(Expression left, Expression right, AthenaRowOperator @operator)
            => @operator switch
            {
                AthenaRowOperator.NotEqual => Expression.NotEqual(left, right),
                AthenaRowOperator.Greater => Expression.GreaterThan(left, right, false, Operator(left, nameof(AthenaIpAddress.Greater))),
                AthenaRowOperator.GreaterOrEqual => Expression.GreaterThanOrEqual(left, right, false, Operator(left, nameof(AthenaIpAddress.GreaterOrEqual))),
                AthenaRowOperator.Less => Expression.LessThan(left, right, false, Operator(left, nameof(AthenaIpAddress.Less))),
                AthenaRowOperator.LessOrEqual => Expression.LessThanOrEqual(left, right, false, Operator(left, nameof(AthenaIpAddress.LessOrEqual))),
                _ => throw new ArgumentOutOfRangeException(nameof(@operator), @operator, "Not a comparison of a value.")
            };

        // An IPAddress has no operators to compare with (TYPE-13): the node says what it stands for, the translator reads that.
        private static System.Reflection.MethodInfo? Operator(Expression operand, string name)
            => operand.Type == typeof(System.Net.IPAddress) ? typeof(AthenaIpAddress).GetMethod(name) : null;

        // The value as the property has it: an int for a bigint column, the text of a date for a date column.
        private static object? Convert(AthenaColumn column, object? value)
        {
            if (value is null)
            {
                return null;
            }

            var type = Nullable.GetUnderlyingType(column.Property.PropertyType) ?? column.Property.PropertyType;

            if (type.IsInstanceOfType(value))
            {
                return value;
            }

            try
            {
                return (type, value) switch
                {
                    _ when type == typeof(Guid) && value is string text => Guid.Parse(text, CultureInfo.InvariantCulture),
                    _ when type == typeof(DateOnly) && value is DateTime dateTime => DateOnly.FromDateTime(dateTime),
                    _ when type == typeof(DateOnly) && value is string text => DateOnly.Parse(text, CultureInfo.InvariantCulture),
                    _ when type == typeof(TimeOnly) && value is string text => TimeOnly.Parse(text, CultureInfo.InvariantCulture),
                    _ when type == typeof(TimeSpan) && value is string text => AthenaInterval.Parse(text),
                    _ when type == typeof(System.Net.IPAddress) && value is string text => AthenaIpAddress.Parse(text),
                    _ when type == typeof(DateTime) && value is DateOnly date => date.ToDateTime(TimeOnly.MinValue),
                    _ when type == typeof(DateTime) && value is DateTimeOffset offset => offset.UtcDateTime,
                    _ when type == typeof(DateTime) && value is string text => DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    _ when type == typeof(DateTimeOffset) && value is DateTime utc => new DateTimeOffset(utc),
                    _ when type == typeof(DateTimeOffset) && value is string text => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture),
                    _ when type == typeof(string) => System.Convert.ToString(value, CultureInfo.InvariantCulture),
                    _ when typeof(IConvertible).IsAssignableFrom(type) && value is IConvertible => System.Convert.ChangeType(value, type, CultureInfo.InvariantCulture),
                    _ => throw new InvalidCastException()
                };
            }
            catch (Exception ex) when (ex is InvalidCastException or FormatException or OverflowException)
            {
                throw new ArgumentException(
                    $"The value `{value}` ({value.GetType().Name}) does not fit the column `{column.Name}` ({type.Name}).",
                    nameof(value),
                    ex);
            }
        }
    }
}

/// <summary>Makes the queries of rows that have no class of their own, from the definition of a table (HC-10).</summary>
public interface IAthenaRowQueryFactory
{
    /// <summary>A query over the table the definition describes.</summary>
    AthenaRowQuery Create(AthenaTableDefinition definition);

    /// <summary>
    /// A query over the table as the catalog describes it now (<see cref="IAthenaTableCatalog.GetTableAsync"/>: kept for
    /// <see cref="AthenaOptions.CatalogCacheTime"/>).
    /// </summary>
    Task<AthenaRowQuery> CreateAsync(AthenaTable table, CancellationToken cancellationToken = default);
}

internal sealed class AthenaRowQueryFactory(IAthenaQueryFactory queries, IAthenaTableCatalog catalog) : IAthenaRowQueryFactory
{
    public AthenaRowQuery Create(AthenaTableDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        return new AthenaRowQuery(
            definition,
            AthenaRowQuery.RowQuery.Create(queries, AthenaRowTypes.For(definition), definition.Table));
    }

    public async Task<AthenaRowQuery> CreateAsync(AthenaTable table, CancellationToken cancellationToken = default)
        => Create(await catalog.GetTableAsync(table, cancellationToken));
}
