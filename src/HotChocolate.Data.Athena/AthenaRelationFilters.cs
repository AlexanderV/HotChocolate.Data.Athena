using System.Reflection;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena;

/// <summary>
/// The conditions of one filter on the related rows of a parent: <c>zones(where: { logs: { some: … } })</c> becomes
/// <c>EXISTS (SELECT 1 FROM "logs" AS "athena_r" WHERE "zone" = "zones"."id" AND …)</c>. The subquery reads another
/// table, so it follows the rules of that table: its row filters and interceptors, the permissions and masks of its
/// columns, its partition check and the limits of the filter.
/// </summary>
internal sealed class AthenaRelationFilters(
    IResolverContext context,
    AthenaFilterLimits limits,
    string parentTable,
    Action<string, long> addSubquery)
{
    /// <summary>The name of the related table inside of the subquery, which the table of the parent cannot hide.</summary>
    public const string Alias = "\"athena_r\"";

    private static readonly MethodInfo s_build = typeof(AthenaRelationFilters).GetMethod(
        nameof(BuildFor),
        BindingFlags.Instance | BindingFlags.NonPublic)!;

    private int _count;

    public string Build(AthenaRelationFilterRequest request)
    {
        if (limits.MaxRelationFilters is { } max && ++_count > max)
        {
            throw AthenaFilterLimits.TooComplex(
                max == 0
                    ? "A filter by a related table is not available here."
                    : $"The filter has more than {max} condition{(max == 1 ? "" : "s")} on related tables.");
        }

        var childType = AthenaRelationAttribute.GetElementType(request.Property.PropertyType) ?? request.Property.PropertyType;

        // The reflection call must not hide the GraphQL error of a check behind a wrapper.
        return (string)s_build.MakeGenericMethod(childType).Invoke(
            this,
            BindingFlags.DoNotWrapExceptions,
            binder: null,
            [request],
            culture: null)!;
    }

    private string BuildFor<TChild>(AthenaRelationFilterRequest request)
        where TChild : class, new()
    {
        var relation = request.Relation;

        relation.RequirePlainKeys(request.Property.DeclaringType!, typeof(TChild));

        var childMap = AthenaEntityMap.For<TChild>();
        var guard = AthenaResolverContextExtensions.CreateGuard(context, typeof(TChild));
        var options = AthenaResolverContextExtensions.GetOptions(context, typeof(TChild));

        var childKeys = relation.ChildKeys.Select(name => Find(childMap, name, request)).ToArray();
        var childPartition = relation.ChildPartition is null ? null : Find(childMap, relation.ChildPartition, request);

        // The related rows are matched by the real value of the key, never by a mask.
        foreach (var column in childKeys.Append(childPartition).OfType<AthenaColumn>())
        {
            if (guard.Mask(column).IsMasked)
            {
                throw new GraphQLException(ErrorBuilder.New()
                    .SetMessage($"The filter by `{request.Field}` is not available: `{column.Property.Name}`, which it is joined by, is masked.")
                    .SetCode(AthenaErrorCodes.ColumnForbidden)
                    .Build());
            }
        }

        // Row filters first: what the user may not see of the related table does not take part in the answer.
        var query = AthenaResolverContextExtensions.CreateBase(context, relation.Table, childMap, typeof(TChild));

        for (var i = 0; i < childKeys.Length; i++)
        {
            query = query.AddPredicate(Equal(childKeys[i], request.ParentKeys[i]));
        }

        query = relation.Restrict(query);

        if (childPartition is not null && request.ParentPartition is not null)
        {
            query = query.AddPredicate(Equal(childPartition, request.ParentPartition));
        }

        string? condition = null;
        PrestoSqlContext? restricted = null;
        var hasCondition = request.Expression is not null;

        if (request.Expression is { } expression)
        {
            // Written by the server: not checked against the permissions of the user, which the row filters above still bind.
            if (request.Match == AthenaRelationMatch.All)
            {
                condition = AthenaPredicateTranslator.ToSql(expression, childMap);
            }
            else
            {
                query = AthenaPredicateTranslator.Apply(query, expression, childMap);
            }
        }
        else
        {
            condition = Condition(request, childMap, guard, options, out restricted);
            hasCondition = condition is not null;
        }

        if (!hasCondition && request.Match == AthenaRelationMatch.All)
        {
            // Every related row satisfies a condition that is not there.
            return "true";
        }

        if (condition is not null)
        {
            query = request.Match == AthenaRelationMatch.All
                // The rows that fail are looked for: the condition narrows nothing of what the subquery reads.
                ? query.AddPredicate($"NOT COALESCE(({condition}), false)")
                : query.AddPredicate(
                    $"({condition})",
                    restricted!.RestrictedColumns,
                    restricted.EqualityColumns,
                    restricted.RangeBounds,
                    restricted.EqualityValueCounts);
        }

        query = AthenaResolverContextExtensions.ApplyFinal(context, typeof(TChild), query);

        var scanned = query with { AllowFullScan = relation.AllowFullScan };

        try
        {
            AthenaPrestoExecutable<TChild>.EnsurePartitionFilter(scanned, options);
        }
        catch (GraphQLException ex) when (ex.Errors.Count == 1 && ex.Errors[0].Code == AthenaErrorCodes.PartitionFilterRequired)
        {
            throw new GraphQLException(ErrorBuilder.New()
                .SetMessage(
                    $"The filter by `{request.Field}` reads a partitioned table. {ex.Errors[0].Message} "
                    + "Put it into the condition of the filter, or declare the relation with AllowFullScan.")
                .SetCode(AthenaErrorCodes.PartitionFilterRequired)
                .Build());
        }

        // What the subquery reads is paid for like what the query reads.
        addSubquery(query.Table, AthenaScanEstimate.For(scanned, options) ?? 0);

        return $"{(request.Match == AthenaRelationMatch.Some ? "" : "NOT ")}EXISTS (SELECT 1 FROM {query.Table}{AthenaConsistentReads.Clause(context, options)} AS {Alias} "
            + $"WHERE {string.Join(" AND ", query.Predicates)})";
    }

    // The condition on a related row, in the SQL of the related table.
    private string? Condition(
        AthenaRelationFilterRequest request,
        AthenaEntityMap childMap,
        AthenaColumnGuard guard,
        AthenaOptions options,
        out PrestoSqlContext? sql)
    {
        sql = null;

        if (request.Condition is null)
        {
            return null;
        }

        // A condition inside of a condition does not have a relation filter of its own.
        sql = new PrestoSqlContext
        {
            ColumnUsed = column => guard.Demand(column, AthenaColumnUsage.Filter),
            ColumnMapper = guard.Mask,
            Limits = limits,
            NegationMatchesNull = options.NegationMatchesNull,
            FilterOperators = options.FilterOperators.Count == 0 ? null : (IReadOnlyDictionary<string, bool>)options.FilterOperators
        };

        (context.Services.GetService<PrestoFilterVisitor>() ?? PrestoFilterVisitor.Default).Visit(request.Condition, childMap, sql);

        return sql.IsEmpty ? null : sql.GetSql();
    }

    private static AthenaColumn Find(AthenaEntityMap map, string property, AthenaRelationFilterRequest request)
        => map.Columns.FirstOrDefault(c => c.Property.Name == property)
            ?? throw new InvalidOperationException($"The relation `{request.Property.Name}` is joined by `{property}`, which is not a mapped property.");

    // The child column against the column of the parent, which the subquery names with the table of the parent.
    private string Equal(AthenaColumn child, AthenaColumn parent)
        => EqualSql(child.Sql, child.Property.PropertyType, $"{parentTable}.{parent.Alias}", parent.Property.PropertyType);

    /// <summary>
    /// <c>child = parent</c>. The engine does not compare text with a number or a uuid: the side that is not text is
    /// written as text.
    /// </summary>
    internal static string EqualSql(string childSql, Type childType, string parentSql, Type parentType)
    {
        childType = Nullable.GetUnderlyingType(childType) ?? childType;
        parentType = Nullable.GetUnderlyingType(parentType) ?? parentType;

        return childType == parentType || (childType != typeof(string) && parentType != typeof(string))
            ? $"{childSql} = {parentSql}"
            : childType == typeof(string)
                ? $"{childSql} = CAST({parentSql} AS varchar)"
                : $"CAST({childSql} AS varchar) = {parentSql}";
    }
}
