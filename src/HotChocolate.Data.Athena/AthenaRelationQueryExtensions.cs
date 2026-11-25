using System.Linq.Expressions;
using System.Reflection;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Resolvers;

namespace HotChocolate.Data.Athena;

/// <summary>
/// The conditions on the related rows of a parent that the server writes in C#, the counterpart of
/// <c>where: { logs: { some: … } }</c> that the client writes in GraphQL (SRC-08). The relation is the one
/// <see cref="AthenaRelationAttribute"/> declares. The subquery follows the rules of the related table like the
/// filter of the client does: its row filters, interceptors and partition check; the condition itself is the server's own,
/// the client's permissions on columns do not apply to it.
/// </summary>
public static class AthenaRelationQueryExtensions
{
    /// <summary>
    /// Keeps the parents that have a related row that satisfies <paramref name="condition"/>
    /// (<see cref="AthenaRelationMatch.Some"/>), have none that does (<see cref="AthenaRelationMatch.None"/>) or have
    /// none that fails it (<see cref="AthenaRelationMatch.All"/>). Without a condition: has a related row, has none, any.
    /// </summary>
    /// <param name="query">The query of the parents.</param>
    /// <param name="context">The context of the field: the interceptors and the permissions are read from it.</param>
    /// <param name="relation">The property that declares the relation: <c>z => z.Logs</c>.</param>
    /// <param name="condition">The condition on a related row: <c>l => l.Species == "lion"</c>.</param>
    /// <param name="match">Which related rows make a parent match.</param>
    /// <exception cref="ArgumentException">The property is no relation of the parent.</exception>
    /// <exception cref="NotSupportedException">A part of the condition has no translation into SQL.</exception>
    public static AthenaPrestoExecutable<TParent> WhereRelated<TParent, TChild>(
        this AthenaPrestoExecutable<TParent> query,
        IResolverContext context,
        Expression<Func<TParent, IEnumerable<TChild>?>> relation,
        Expression<Func<TChild, bool>>? condition = null,
        AthenaRelationMatch match = AthenaRelationMatch.Some)
        where TParent : class, new()
        where TChild : class, new()
        => Apply(query, context, relation, condition, match, mustBeMany: true);

    /// <summary>
    /// Keeps the parents whose related row, the one of a to-one relation, satisfies <paramref name="condition"/>:
    /// <c>.WhereRelatedOne(context, z => z.Keeper, k => k.Name == "Olena")</c>. A parent without a related row is dropped.
    /// </summary>
    /// <inheritdoc cref="WhereRelated{TParent, TChild}"/>
    public static AthenaPrestoExecutable<TParent> WhereRelatedOne<TParent, TChild>(
        this AthenaPrestoExecutable<TParent> query,
        IResolverContext context,
        Expression<Func<TParent, TChild?>> relation,
        Expression<Func<TChild, bool>>? condition = null)
        where TParent : class, new()
        where TChild : class, new()
        => Apply(query, context, relation, condition, AthenaRelationMatch.Some, mustBeMany: false);

    private static AthenaPrestoExecutable<TParent> Apply<TParent, TChild>(
        AthenaPrestoExecutable<TParent> query,
        IResolverContext context,
        LambdaExpression relation,
        Expression<Func<TChild, bool>>? condition,
        AthenaRelationMatch match,
        bool mustBeMany)
        where TParent : class, new()
        where TChild : class, new()
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(relation);

        var body = relation.Body is UnaryExpression { NodeType: ExpressionType.Convert } convert ? convert.Operand : relation.Body;

        var property = (body as MemberExpression)?.Member as PropertyInfo
            ?? throw new ArgumentException($"`{relation}` does not select a property of the parent.", nameof(relation));

        var declaration = property.GetCustomAttribute<AthenaRelationAttribute>()
            ?? throw new ArgumentException($"`{property.DeclaringType?.Name}.{property.Name}` is not declared with [AthenaRelation].", nameof(relation));

        if (mustBeMany != (AthenaRelationAttribute.GetElementType(property.PropertyType) is not null))
        {
            throw new ArgumentException(
                $"`{property.Name}` is a {(mustBeMany ? "to-one" : "to-many")} relation: use {(mustBeMany ? nameof(WhereRelatedOne) : nameof(WhereRelated))}.",
                nameof(relation));
        }

        if (query.Definition.IsDerived)
        {
            throw new InvalidOperationException("A condition on a related table names the table of the parent in its subquery: the rows come from a query of the server here.");
        }

        var map = AthenaEntityMap.For<TParent>();
        var guard = AthenaResolverContextExtensions.CreateGuard(context, typeof(TParent));
        var parentKeys = declaration.ParentKeys.Select(name => ParentColumn(map, guard, name, property)).ToArray();
        var parentPartition = declaration.ParentPartition is null ? null : ParentColumn(map, guard, declaration.ParentPartition, property);

        var tables = new List<string>();
        long scanned = 0;

        // The server's own condition is not limited like the one of a client.
        var filters = new AthenaRelationFilters(
            context,
            new AthenaFilterLimits { MaxRelationFilters = null },
            AthenaTable.LastPart(query.Definition.Table),
            (table, bytes) =>
            {
                tables.Add(table);
                scanned += bytes;
            });

        var sql = filters.Build(new AthenaRelationFilterRequest(property.Name, property, declaration, match, null, parentKeys, parentPartition)
        {
            Expression = condition
        });

        return query.Revise(definition => definition.AddPredicate(sql) with
        {
            RelatedTables = [.. definition.RelatedTables, .. tables],
            SubqueryScanBytes = definition.SubqueryScanBytes + scanned
        });
    }

    // The related rows are found by this column of the parent: it has to be a plain column that is not masked.
    private static AthenaColumn ParentColumn(AthenaEntityMap map, AthenaColumnGuard guard, string name, PropertyInfo relation)
    {
        var column = map.Columns.FirstOrDefault(c => c.Property.Name == name)
            ?? throw new InvalidOperationException($"`{relation.DeclaringType?.Name}` has no mapped property `{name}`.");

        if (guard.Mask(column).IsMasked)
        {
            throw new GraphQLException(ErrorBuilder.New()
                .SetMessage($"The relation `{relation.Name}` cannot be used: `{column.Property.Name}`, which it is joined by, is masked.")
                .SetCode(AthenaErrorCodes.ColumnForbidden)
                .Build());
        }

        return column.Expression is null
            ? column
            : throw new InvalidOperationException(
                $"The relation `{relation.Name}` is joined by `{column.Property.Name}`, which is a computed column: a subquery cannot name it.");
    }
}
