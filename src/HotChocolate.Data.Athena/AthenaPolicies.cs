using System.Linq.Expressions;
using System.Reflection;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Changes every query against an entity before the client's arguments are applied.
/// Registered interceptors run for field queries, aggregations, counts and factory queries alike.
/// </summary>
public interface IAthenaQueryInterceptor
{
    /// <param name="entityType">The entity whose table is read.</param>
    /// <param name="query">The query so far.</param>
    /// <param name="services">The services of the current request.</param>
    AthenaQueryDefinition Apply(Type entityType, AthenaQueryDefinition query, IServiceProvider services);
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
            return query;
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
internal sealed class AthenaColumnGuard(IAthenaColumnAuthorizer? authorizer, Type entityType)
{
    public bool IsAllowed(AthenaColumn column, AthenaColumnUsage usage)
        => authorizer is null || authorizer.IsAllowed(entityType, column.Property, usage);

    /// <exception cref="GraphQLException">The column must not be used.</exception>
    public void Demand(AthenaColumn column, AthenaColumnUsage usage)
    {
        if (!IsAllowed(column, usage))
        {
            throw new GraphQLException(ErrorBuilder.New()
                .SetMessage($"The field `{column.Property.Name}` must not be used here.")
                .SetCode(AthenaErrorCodes.ColumnForbidden)
                .Build());
        }
    }
}
