using System.Reflection;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Data.Projections.Context;
using HotChocolate.Resolvers;
using HotChocolate.Types;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Reads the to-one relations that are declared with <c>Join = true</c> together with their parent (SRC-09): a
/// <c>LEFT JOIN</c> of a derived table of the related table, in which every column has a name of its own, so that the
/// bare names of the parent stay unambiguous. A relation that cannot be read this way is left to the query of its own,
/// which gives the same answer.
/// </summary>
internal static class AthenaRelationJoins
{
    /// <summary>The name of the number that picks the first row of a repeated key.</summary>
    private const string Rank = "\"athena_jr\"";

    private static readonly MethodInfo s_create = typeof(AthenaRelationJoins).GetMethod(
        nameof(CreateFor),
        BindingFlags.Static | BindingFlags.NonPublic)!;

    /// <summary>The joins of the relations the field selects, and what they read of the related tables.</summary>
    public static (IReadOnlyList<AthenaJoin> Joins, long ScanBytes) Plan(
        IResolverContext context,
        AthenaEntityMap map,
        AthenaColumnGuard guard,
        Type entityType,
        AthenaOptions options)
    {
        if (!options.JoinRelations)
        {
            return ([], 0);
        }

        var candidates = AthenaResolverContextExtensions.GetEntityFields(context.GetSelectedField(), entityType, depth: 0)
            .Where(f => f.Field is ObjectField { Member: PropertyInfo property } field
                && property.GetCustomAttribute<AthenaRelationAttribute>() is { Join: true }
                // Arguments shape the query of the relation; a join reads the related table whole.
                && field.Arguments.Count == 0)
            .GroupBy(f => ((ObjectField)f.Field).Member!)
            // One selection per property: the object of the parent holds one related entity.
            .Where(g => g.Count() == 1)
            .Select(g => g.Single())
            .ToArray();

        var joins = new List<AthenaJoin>();
        long scanned = 0;

        foreach (var selected in candidates)
        {
            var property = (PropertyInfo)((ObjectField)selected.Field).Member!;
            var relation = property.GetCustomAttribute<AthenaRelationAttribute>()!;
            var childType = property.PropertyType;

            var result = ((AthenaJoin Join, long Scan)?)s_create.MakeGenericMethod(childType).Invoke(
                null,
                BindingFlags.DoNotWrapExceptions,
                binder: null,
                [context, selected, property, relation, map, guard, joins.Count + 1],
                culture: null);

            if (result is { } planned)
            {
                joins.Add(planned.Join);
                scanned += planned.Scan;
            }
        }

        return (joins, scanned);
    }

    private static (AthenaJoin Join, long Scan)? CreateFor<TChild>(
        IResolverContext context,
        ISelectedField selected,
        PropertyInfo property,
        AthenaRelationAttribute relation,
        AthenaEntityMap parentMap,
        AthenaColumnGuard parentGuard,
        int number)
        where TChild : class, new()
    {
        var childMap = AthenaEntityMap.For<TChild>();
        var guard = AthenaResolverContextExtensions.CreateGuard(context, typeof(TChild));
        var options = AthenaResolverContextExtensions.GetOptions(context, typeof(TChild));

        var parentKeys = relation.ParentKeys.Select(name => parentMap.Columns.FirstOrDefault(c => c.Property.Name == name)
            ?? throw new InvalidOperationException($"`{property.DeclaringType?.Name}` has no mapped property `{name}`.")).ToArray();
        var childKeys = relation.ChildKeys.Select(name => childMap.Columns.FirstOrDefault(c => c.Property.Name == name)
            ?? throw new InvalidOperationException($"`{typeof(TChild).Name}` has no mapped property `{name}`.")).ToArray();

        // The query of its own tells the user why a key cannot be read.
        if (parentKeys.Any(key => parentGuard.Mask(key).IsMasked) || childKeys.Any(key => guard.Mask(key).IsMasked))
        {
            return null;
        }

        var selectedColumns = AthenaResolverContextExtensions.GetSelectedColumns(context, childMap, typeof(TChild), guard, selected, out _);
        var columns = (selectedColumns ?? childMap.Columns.Where(c => guard.IsAllowed(c, AthenaColumnUsage.Select)).ToArray())
            .Concat(childKeys)
            .Distinct()
            .ToArray();

        foreach (var column in columns)
        {
            guard.Demand(column, AthenaColumnUsage.Select);
        }

        // Row filters and interceptors of the related table: what the user may not see of it is not joined.
        var query = AthenaResolverContextExtensions.ApplyFinal(
            context,
            typeof(TChild),
            AthenaResolverContextExtensions.CreateBase(context, relation.Table, childMap, typeof(TChild)));

        // The related table is read whole: a table whose partition nothing narrows is left to the query of its own,
        // which narrows it by the keys of the parents.
        try
        {
            AthenaPrestoExecutable<TChild>.EnsurePartitionFilter(query with { AllowFullScan = relation.AllowFullScan }, options);
        }
        catch (GraphQLException ex) when (ex.Errors.Count == 1 && ex.Errors[0].Code == AthenaErrorCodes.PartitionFilterRequired)
        {
            return null;
        }

        var prefix = $"athena_j{number}_";
        var items = columns.Select(c => new AthenaJoinColumn(c, PrestoSqlFormatter.QuoteIdentifier(prefix + c.Name))).ToArray();
        var key = items.Single(i => i.Column == childKeys[0]);
        var where = query.Predicates.Count > 0 ? $" WHERE {string.Join(" AND ", query.Predicates)}" : string.Empty;

        // The key of the related table is not unique unless the server says so: one row of a key is picked, as the
        // query of its own picks the first one.
        var ranked = relation.UniqueKey
            ? string.Empty
            : $", row_number() OVER (PARTITION BY {string.Join(", ", childKeys.Select(k => k.Sql))}) AS {Rank}";
        var inner = $"SELECT {string.Join(", ", columns.Select(c => guard.Mask(c).SelectSql))}{ranked} FROM {query.Table}{where}";
        var outer = $"SELECT {string.Join(", ", items.Select(i => $"{i.Column.Alias} AS {i.Alias}"))} FROM ({inner}){(relation.UniqueKey ? string.Empty : $" WHERE {Rank} = 1")}";
        var alias = PrestoSqlFormatter.QuoteIdentifier($"athena_j{number}");
        var on = string.Join(
            " AND ",
            childKeys.Select((childKey, i) => AthenaRelationFilters.EqualSql(
                items.Single(item => item.Column == childKey).Alias,
                childKey.Property.PropertyType,
                parentKeys[i].Sql,
                parentKeys[i].Property.PropertyType)));

        var join = new AthenaJoin(property, typeof(TChild), $"LEFT JOIN ({outer}) AS {alias} ON {on}", items, query.Table)
        {
            Key = key
        };

        return (join, AthenaScanEstimate.For(query with { AllowFullScan = relation.AllowFullScan }, options) ?? 0);
    }
}
