using System.Globalization;
using System.Linq.Expressions;
using GreenDonut;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Reads one row by its key for the resolvers of a field that is asked many times in one request (HC-08): the rows of all
/// the keys the fields ask for are read with <c>WHERE key IN (...)</c>, one query for the fields that read the same columns.
/// </summary>
public static class AthenaByKeyExtensions
{
    /// <summary>
    /// Reads the row whose key (<see cref="AthenaKeyAttribute"/>, or <c>Id</c>) is <paramref name="key"/>, <c>null</c> when
    /// there is none. The fields that are resolved together - the owner of every log of a page - share one query: the
    /// columns, the arguments and the conditions of the server are those of the field, and a batch is made of the fields
    /// that have the same ones. A key that is <c>null</c> has no row and costs no query.
    /// </summary>
    /// <param name="context">The resolver context of the field.</param>
    /// <param name="table">The table of the entity.</param>
    /// <param name="key">The value of the key column; the server chooses it, the client's rights to filter are not asked.</param>
    /// <param name="configure">Adds what the server demands of the row: <c>q => q.Where(e => e.TenantId == tenant)</c>.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="InvalidOperationException">The entity has no key.</exception>
    /// <exception cref="GraphQLException">The key column is masked for the user, or the query is refused.</exception>
    public static ValueTask<T?> AthenaByKeyAsync<T>(
        this IResolverContext context,
        AthenaTable table,
        object? key,
        Func<AthenaPrestoExecutable<T>, AthenaPrestoExecutable<T>>? configure = null,
        CancellationToken cancellationToken = default)
        where T : class
        => AthenaByKey.ReadAsync(
            context,
            table,
            AthenaEntityMap.For<T>().Key
                ?? throw new InvalidOperationException(AthenaEntityMap.For<T>().Keys.Count > 1
                    ? $"`{typeof(T).Name}` has a composite key ({string.Join(", ", AthenaEntityMap.For<T>().Keys.Select(k => k.Property.Name))}): a row is read by one column, name it with `AthenaByKeyAsync(table, e => e.Column, value)`."
                    : $"`{typeof(T).Name}` has no key: mark a property with [AthenaKey] or name it `Id`."),
            key,
            configure,
            cancellationToken);

    /// <summary>
    /// Reads the first row whose <paramref name="key"/> column equals <paramref name="value"/>, see
    /// <see cref="AthenaByKeyAsync{T}"/>. The column does not have to be unique, then the row is one of those that have the value.
    /// </summary>
    /// <param name="context">The resolver context of the field.</param>
    /// <param name="table">The table of the entity.</param>
    /// <param name="key">The property the row is looked up by: <c>e => e.Email</c>.</param>
    /// <param name="value">The value of the column.</param>
    /// <param name="configure">Adds what the server demands of the row.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="ArgumentException"><paramref name="key"/> does not select a mapped property.</exception>
    public static ValueTask<T?> AthenaByKeyAsync<T, TKey>(
        this IResolverContext context,
        AthenaTable table,
        Expression<Func<T, TKey>> key,
        TKey value,
        Func<AthenaPrestoExecutable<T>, AthenaPrestoExecutable<T>>? configure = null,
        CancellationToken cancellationToken = default)
        where T : class
        => AthenaByKey.ReadAsync(context, table, AthenaEntityMap.For<T>().GetColumn(key), value, configure, cancellationToken);
}

internal static class AthenaByKey
{
    /// <summary>The row of a key the server chose (<see cref="AthenaByKeyExtensions.AthenaByKeyAsync{T}"/>).</summary>
    public static async ValueTask<T?> ReadAsync<T>(
        IResolverContext context,
        AthenaTable table,
        AthenaColumn column,
        object? key,
        Func<AthenaPrestoExecutable<T>, AthenaPrestoExecutable<T>>? configure,
        CancellationToken cancellationToken)
        where T : class
    {
        // A row without a key has no row it points to.
        if (key is null)
        {
            return null;
        }

        var query = context.AthenaQuery<T>(table);

        if (configure is not null)
        {
            query = configure(query);
        }

        // The rows are matched to the keys by the real value, which the client could then read from them.
        if (query.MaskedColumns.ContainsKey(column.Name))
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage($"The field `{context.Selection.Field.Name}` cannot be read: `{column.Property.Name}`, which it is loaded by, is masked.")
                .SetCode(AthenaErrorCodes.ColumnForbidden)
                .Build());
        }

        return await ReadAsync(context, query, column, key, cancellationToken);
    }

    /// <summary>
    /// The row of <paramref name="key"/>, read with the rows of the keys the fields of the request ask for in the same
    /// <paramref name="query"/>. <paramref name="column"/> is the column as the user sees it.
    /// </summary>
    public static async ValueTask<T?> ReadAsync<T>(
        IResolverContext context,
        AthenaPrestoExecutable<T> query,
        AthenaColumn column,
        object key,
        CancellationToken cancellationToken)
        where T : class
    {
        var options = query.Options;
        var normalized = key;

        // A key that is not of the type of the column cannot be matched to the rows that come back: it is read alone.
        if (!options.BatchByKey || !TryNormalize(key, column, out normalized))
        {
            return await query.WhereColumn(column, key).FirstOrDefaultAsync(cancellationToken);
        }

        var scope = context.RequestServices.GetRequiredService<AthenaRequestScope>();

        // The fields with the same columns, joins and conditions differ by the key only.
        var loader = scope.GetOrAddLoader(
            (typeof(T), column.Name, query.Shape),
            () => new KeyLoader<T>(query, column, options.MaxLimit, new AthenaBatchScheduler(options.RelationBatchWindow)));

        return await loader.LoadAsync(normalized!, cancellationToken);
    }

    // The values of the rows are compared with the values of the keys: both are of the type of the property.
    private static bool TryNormalize(object key, AthenaColumn column, out object normalized)
    {
        var type = Nullable.GetUnderlyingType(column.Property.PropertyType) ?? column.Property.PropertyType;
        normalized = key;

        if (key.GetType() == type)
        {
            return true;
        }

        try
        {
            normalized = type.IsEnum
                ? Enum.ToObject(type, key)
                : Convert.ChangeType(key, type, CultureInfo.InvariantCulture);
            return true;
        }
        catch (Exception ex) when (ex is InvalidCastException or FormatException or OverflowException or ArgumentException)
        {
            return false;
        }
    }

    private sealed class KeyLoader<T>(
        AthenaPrestoExecutable<T> query,
        AthenaColumn column,
        int maxRows,
        IBatchScheduler scheduler)
        : BatchDataLoader<object, T>(scheduler, new DataLoaderOptions())
        where T : class
    {
        protected override async Task<IReadOnlyDictionary<object, T>> LoadBatchAsync(
            IReadOnlyList<object> keys,
            CancellationToken cancellationToken)
        {
            var found = new Dictionary<object, T>();

            // A key has one row, so the rows of the keys of a part fit in the limit of the query.
            foreach (var part in keys.Chunk(Math.Max(1, maxRows)))
            {
                if (part.Length == 1)
                {
                    // One key is read as it always was: a lookup that stops at its first row.
                    if (await query.WhereColumn(column, part[0]).FirstOrDefaultAsync(cancellationToken) is { } row)
                    {
                        found[part[0]] = row;
                    }

                    continue;
                }

                var rows = await query
                    .Include(column)
                    .WhereIn(column, part)
                    // The rows of a key are in one statement when a long list is split.
                    .GroupedByInList()
                    .Take(maxRows)
                    .RequireComplete()
                    .ToListAsync(cancellationToken);

                // The first row of a key wins, as it does for the field that reads it alone.
                var byKey = new Dictionary<object, T>();

                foreach (var row in rows)
                {
                    if (column.Property.GetValue(row) is { } value)
                    {
                        byKey.TryAdd(Comparable(value), row);
                    }
                }

                foreach (var key in part)
                {
                    if (byKey.TryGetValue(Comparable(key), out var row))
                    {
                        found[key] = row;
                    }
                }
            }

            return found;
        }

        // The rows of a `char(n)` column come back without their padding, the key of the client may have some.
        private object Comparable(object value)
            => column.IsFixedLength && value is string text ? text.TrimEnd(' ') : value;
    }
}
