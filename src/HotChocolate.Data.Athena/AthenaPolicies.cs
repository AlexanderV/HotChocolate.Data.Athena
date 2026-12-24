using System.Linq.Expressions;
using System.Reflection;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Changes every query against an entity in two stages: <see cref="Apply"/> before the client's arguments are
/// applied, <see cref="ApplyFinal"/> after them. Registered interceptors run for field queries, aggregations,
/// counts and factory queries alike; the second stage for the queries of a field only.
/// </summary>
public interface IAthenaQueryInterceptor
{
    /// <summary>
    /// The first stage: the query before the client's arguments are applied. What it adds (a row filter) is
    /// there when the client's filter is translated, so the client cannot get in front of it.
    /// </summary>
    /// <param name="entityType">The entity whose table is read.</param>
    /// <param name="query">The query so far.</param>
    /// <param name="services">The services of the current request.</param>
    AthenaQueryDefinition Apply(Type entityType, AthenaQueryDefinition query, IServiceProvider services);

    /// <summary>
    /// The second stage: the query after the arguments of the client are applied, the last word of the server
    /// before the resolver gets it. Returns the query to run: the same one, a changed one, or throws
    /// (<see cref="AthenaFinalQuery.Refuse"/>) to refuse it. Does nothing by default.
    /// </summary>
    /// <param name="final">The query with the entity, the field being resolved and the user.</param>
    AthenaQueryDefinition ApplyFinal(AthenaFinalQuery final) => final.Query;
}

/// <summary>
/// Collects the predicates of a row filter, see <c>AddAthenaRowFilter</c>.
/// </summary>
public sealed class AthenaRowFilter<T>
{
    internal AthenaRowFilter(AthenaQueryDefinition query) => Query = query;

    internal AthenaQueryDefinition Query { get; private set; }

    /// <summary>Adds <c>column = value</c>, or <c>IS NULL</c>.</summary>
    public AthenaRowFilter<T> Where<TValue>(Expression<Func<T, TValue>> property, TValue value)
    {
        Query = Query.WhereEquals(AthenaEntityMap.For(typeof(T)).GetColumn(property), value);
        return this;
    }

    /// <summary>Adds a predicate with any operators: <c>e => e.Day >= from &amp;&amp; e.Region != "x"</c>.</summary>
    /// <exception cref="NotSupportedException">A part of the predicate has no translation into SQL.</exception>
    public AthenaRowFilter<T> Where(Expression<Func<T, bool>> predicate)
    {
        Query = Query.Where(predicate);
        return this;
    }

    /// <summary>Adds <c>column IN (values)</c>.</summary>
    public AthenaRowFilter<T> WhereIn<TValue>(Expression<Func<T, TValue>> property, IEnumerable<TValue> values)
    {
        Query = Query.WhereIn(AthenaEntityMap.For(typeof(T)).GetColumn(property), values.Cast<object?>().ToArray());
        return this;
    }
}

internal sealed class AthenaRowFilterInterceptor<T>(Action<AthenaRowFilter<T>, IServiceProvider> configure)
    : IAthenaQueryInterceptor
{
    public AthenaQueryDefinition Apply(Type entityType, AthenaQueryDefinition query, IServiceProvider services)
    {
        if (entityType != typeof(T))
        {
            if (AthenaHierarchy.For(entityType) is not { } hierarchy || !hierarchy.RelatedTypes.Contains(typeof(T)))
            {
                return query;
            }

            // The base type of the queried one: its rows are among the rows of the base (GQL-10).
            if (!typeof(T).IsAssignableFrom(entityType))
            {
                // A narrower type: its filter cannot be put on a part of the rows, and leaving it out would read them past it.
                throw new InvalidOperationException(
                    $"A row filter is registered for `{typeof(T).Name}`, whose rows a query of `{entityType.Name}` reads too: "
                    + $"register it on `{hierarchy.Root.Name}`, with a condition on the discriminator where it is for one type.");
            }
        }

        var filter = new AthenaRowFilter<T>(query);
        configure(filter, services);
        return filter.Query;
    }
}

public enum AthenaColumnUsage
{
    Select,
    Filter,
    Sort,
    Group,
    Aggregate
}

/// <summary>
/// Decides whether the current user may use a column. Reading is not the only leak:
/// filtering, sorting and grouping by a column reveal its values as well.
/// </summary>
public interface IAthenaColumnAuthorizer
{
    bool IsAllowed(Type entityType, PropertyInfo property, AthenaColumnUsage usage);
}

/// <summary>
/// Checks the columns of one entity against the registered <see cref="IAthenaColumnAuthorizer"/>.
/// </summary>
internal sealed class AthenaColumnGuard(
    IAthenaColumnAuthorizer? authorizer,
    Type entityType,
    IEnumerable<IAthenaColumnMasker>? maskers = null)
{
    private readonly IAthenaColumnMasker[] _maskers = maskers?.ToArray() ?? [];
    private readonly Dictionary<string, AthenaColumn> _masked = new(StringComparer.Ordinal);
    private readonly AthenaHierarchy? _hierarchy = AthenaHierarchy.For(entityType);

    /// <summary>A computed column is used the way the columns it reads are: it needs their permissions too.</summary>
    public bool IsAllowed(AthenaColumn column, AthenaColumnUsage usage)
    {
        // The field of a row is as protected as the column that holds the row.
        column = column.RowField?.Root ?? column;

        return authorizer is null
            || (Declarations(column).All(d => authorizer.IsAllowed(d.Type, d.Property, usage))
                && column.ProtectedReads.All(read => Declarations(read.Column).All(d => authorizer.IsAllowed(d.Type, d.Property, usage))));
    }

    // The types that have a say about a column, each with its property of it. In a hierarchy over one table (GQL-10) they are the
    // queried type, its base types and its subtypes: a column is as protected as the most protected of the rows that have it.
    private IEnumerable<(Type Type, PropertyInfo Property)> Declarations(AthenaColumn column)
    {
        if (_hierarchy is null)
        {
            return [(entityType, column.Property)];
        }

        var declared = _hierarchy.RelatedTypes
            .Select(type => (Type: type, Column: AthenaEntityMap.For(type).Columns.FirstOrDefault(c => c.Name.Equals(column.Name, StringComparison.OrdinalIgnoreCase))))
            .Where(d => d.Column is not null)
            .Select(d => (d.Type, d.Column!.Property))
            .ToArray();

        return declared.Length > 0 ? declared : [(entityType, column.Property)];
    }

    /// <summary>The columns the current user sees masked, by the name of the column.</summary>
    public IReadOnlyDictionary<string, AthenaColumn> Masked => _masked;

    /// <summary>Returns <paramref name="column"/> as the current user sees it: masked or as it is.</summary>
    public AthenaColumn Mask(AthenaColumn column)
    {
        if (_maskers.Length == 0 || column.IsMasked)
        {
            return column;
        }

        // The field of a row is read from the row as the user sees it.
        if (column.RowField is { } field)
        {
            return Mask(field.Root) is { IsMasked: true } maskedRoot ? AthenaRowFields.Column(field.Root, maskedRoot, field.Fields) : column;
        }

        if (_masked.TryGetValue(column.Name, out var masked))
        {
            return masked;
        }

        var read = ReadMasked(column);

        // The first masker that has a mask for the column decides.
        var mask = _maskers
            .SelectMany(m => Declarations(column).Select(d => m.GetMask(d.Type, d.Property)))
            .FirstOrDefault(m => m is not null);

        if (mask is null && ReferenceEquals(read, column))
        {
            return column;
        }

        _masked.Add(column.Name, masked = mask?.Apply(read) ?? read);
        return masked;
    }

    // A computed column reads the masked values of the masked columns, so it reveals no more than they do.
    private AthenaColumn ReadMasked(AthenaColumn column)
    {
        var masked = column.ProtectedReads
            .Select(read => read.Column)
            .Distinct()
            .Select(Mask)
            .Where(source => source.IsMasked)
            .ToDictionary(source => source.Name);

        if (masked.Count == 0)
        {
            return column;
        }

        var reads = new AthenaMaskedReads(column, masked);

        return column with { Expression = reads.Render(), IsMasked = true, MaskedReads = reads };
    }

    /// <summary>Checks all columns of the entity, so that <see cref="Masked"/> is complete.</summary>
    public AthenaColumnGuard MaskAll(AthenaEntityMap map)
    {
        foreach (var column in map.RowColumns)
        {
            Mask(column);
        }

        return this;
    }

    /// <summary>
    /// The rows of a type with subtypes (GQL-10) are told apart by the discriminator, which a user who sees it masked must not
    /// learn from the type of a row.
    /// </summary>
    /// <exception cref="GraphQLException">The discriminator is masked.</exception>
    public void DemandDiscriminator(AthenaEntityMap map)
    {
        if (map.Hierarchy is { IsPolymorphic: true } && Mask(map.Discriminator!).IsMasked)
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage($"The rows of `{map.Type.Name}` cannot be read: `{map.Discriminator!.Property.Name}`, which tells their types apart, is masked.")
                .SetCode(AthenaErrorCodes.ColumnForbidden)
                .Build());
        }
    }

    /// <exception cref="GraphQLException">The column must not be used.</exception>
    public void Demand(AthenaColumn column, AthenaColumnUsage usage)
    {
        if (!IsAllowed(column, usage))
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage($"The field `{column.Property.Name}` must not be used here.")
                .SetCode(AthenaErrorCodes.ColumnForbidden)
                .Build());
        }
    }
}
