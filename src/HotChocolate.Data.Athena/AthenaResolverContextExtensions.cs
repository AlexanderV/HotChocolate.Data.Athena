using System.Reflection;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Data.Filters;
using HotChocolate.Data.Projections.Context;
using HotChocolate.Data.Sorting;
using HotChocolate.Language;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

public static class AthenaResolverContextExtensions
{
    /// <summary>
    /// Creates a query against <paramref name="table"/> that honors the selection set,
    /// the <c>where</c> argument (<c>[UseFiltering]</c>) and the <c>order</c> argument (<c>[UseSorting]</c>)
    /// of the field that is being resolved.
    /// </summary>
    /// <param name="context">The resolver context.</param>
    /// <param name="table">
    /// The table, optionally qualified: <c>zoo_db.analytics_logs</c>, or an <see cref="AthenaTable"/>
    /// when a part of the name contains a dot.
    /// </param>
    public static AthenaPrestoExecutable<T> AthenaQuery<T>(this IResolverContext context, AthenaTable table)
        where T : class, new()
    {
        var map = AthenaEntityMap.For<T>();
        var guard = CreateGuard(context, typeof(T));
        var columns = GetSelectedColumns(context, map, typeof(T), guard, out var undeclaredField);

        if (columns is null)
        {
            // A resolver needs the entity, not a particular column: what the user may not read is left out.
            columns = map.Columns.Where(c => guard.IsAllowed(c, AthenaColumnUsage.Select)).ToArray();
        }
        else
        {
            foreach (var column in columns)
            {
                guard.Demand(column, AthenaColumnUsage.Select);
            }
        }

        if (columns.Count == 0)
        {
            // Only __typename is selected: the rows still have to be counted, one column is enough.
            // It is read from the table like any other, so it has to be one the user may read.
            columns =
            [
                map.Columns.FirstOrDefault(c => guard.IsAllowed(c, AthenaColumnUsage.Select))
                    ?? throw new GraphQLException(ErrorBuilder.New()
                        .SetMessage($"None of the fields of `{typeof(T).Name}` may be read.")
                        .SetCode(AthenaErrorCodes.ColumnForbidden)
                        .Build())
            ];
        }

        var options = GetOptions(context, typeof(T));
        var query = ApplyWhere(context, map, CreateBase(context, table, map, typeof(T)), guard, options) with
        {
            Columns = columns.Select(c => guard.Mask(c).SelectSql).ToArray(),
            OrderBy = GetOrderBy(context, map, guard),
            UndeclaredField = undeclaredField,
            MaskedColumns = guard.MaskAll(map).Masked
        };

        return ApplyArguments(context, CreateExecutable<T>(context, query, options));
    }

    /// <summary>
    /// Creates the aggregation that the arguments and the selection set of a
    /// <see cref="UseAthenaAggregationAttribute{T}"/> field describe.
    /// </summary>
    public static AthenaAggregationQuery<T> AthenaAggregation<T>(this IResolverContext context, AthenaTable table)
        where T : class, new()
    {
        var map = AthenaEntityMap.For<T>();
        var guard = CreateGuard(context, typeof(T));
        var options = GetOptions(context, typeof(T));
        var query = ApplyWhere(context, map, CreateBase(context, table, map, typeof(T)), guard, options);

        return new AthenaAggregationQuery<T>(
            AthenaAggregationQuery<T>.Shape(context, query, guard, options),
            definition => CreateExecutable<AthenaAggregateRow>(context, definition, options));
    }

    // Applies the arguments of UseAthenaArguments, or arguments with the same names that were declared by hand.
    private static AthenaPrestoExecutable<T> ApplyArguments<T>(IResolverContext context, AthenaPrestoExecutable<T> query)
        where T : class, new()
    {
        if (HasArgument(context, "skip"))
        {
            query = query.Skip(context.ArgumentValue<int?>("skip"));
        }

        if (HasArgument(context, "take"))
        {
            query = query.Take(context.ArgumentValue<int?>("take"));
        }

        if (HasArgument(context, "distinct") && context.ArgumentValue<bool?>("distinct") == true)
        {
            query = query.Distinct();
        }

        var asOf = HasArgument(context, "asOf") ? context.ArgumentValue<DateTimeOffset?>("asOf") : null;
        var version = HasArgument(context, "asOfVersion") ? context.ArgumentValue<long?>("asOfVersion") : null;

        if (asOf is not null && version is not null)
        {
            // A table is read at one point of its history.
            throw new GraphQLException("Use either `asOf` or `asOfVersion`, not both.");
        }

        if (asOf is not null)
        {
            query = query.AsOf(asOf.Value);
        }

        if (version is not null)
        {
            query = query.AsOfVersion(version.Value);
        }

        if (HasArgument(context, "sample") && context.ArgumentValue<double?>("sample") is { } sample)
        {
            if (sample is not (> 0 and <= 100))
            {
                throw new GraphQLException("`sample` has to be within (0, 100] percent.");
            }

            query = query.Sample(sample);
        }

        return query;
    }

    /// <summary>
    /// Creates an aggregation over <paramref name="table"/>. The <c>where</c> argument filters
    /// the rows of <typeparamref name="TSource"/>, the selection set and the <c>order</c> argument
    /// refer to <typeparamref name="TResult"/>.
    /// </summary>
    public static AthenaPrestoExecutable<TResult> AthenaAggregate<TSource, TResult>(
        this IResolverContext context,
        AthenaTable table,
        Action<AthenaAggregateBuilder<TSource, TResult>> configure)
        where TSource : class, new()
        where TResult : class, new()
    {
        var sourceMap = AthenaEntityMap.For<TSource>();
        var resultMap = AthenaEntityMap.For<TResult>();

        var builder = new AthenaAggregateBuilder<TSource, TResult>();
        configure(builder);

        var orderBy = GetOrderBy(context, resultMap);
        var selected = GetSelectedColumns(context, resultMap, typeof(TResult), null, out _);

        // Aggregates nobody asked for are not computed, they would only add scanned columns.
        var items = builder.Items
            .Where(i => i.IsKey
                || selected is null
                || selected.Contains(i.Target)
                || orderBy.Any(o => o.Column == i.Target))
            .ToArray();

        var guard = CreateGuard(context, typeof(TSource));
        var source = builder.Apply(CreateBase(context, table, sourceMap, typeof(TSource)));

        var options = GetOptions(context, typeof(TSource));
        var query = ApplyWhere(context, sourceMap, source, guard, options) with
        {
            Columns = items.Select(i => $"{i.Sql} AS {i.Target.Alias}").ToArray(),
            GroupBy = items.Where(i => i.IsKey).Select(i => i.Sql).ToArray(),
            IsAggregate = true,
            OrderBy = orderBy
        };

        return CreateExecutable<TResult>(context, query, options);
    }

    // Row filters and other interceptors come first, the client cannot get in front of them.
    private static AthenaQueryDefinition CreateBase(
        IResolverContext context,
        AthenaTable table,
        AthenaEntityMap map,
        Type entityType)
        => context.Services.GetServices<IAthenaQueryInterceptor>().Aggregate(
            AthenaQueryDefinition.Create(table, map),
            (query, interceptor) => interceptor.Apply(entityType, query, context.Services));

    // The global options with the settings of the entity and of the field on top.
    private static AthenaOptions GetOptions(IResolverContext context, Type entityType)
        => AthenaSettings.Resolve(context.Services.GetRequiredService<IOptions<AthenaOptions>>().Value, entityType, context);

    private static AthenaColumnGuard CreateGuard(IResolverContext context, Type entityType)
        => new(
            context.Services.GetService<IAthenaColumnAuthorizer>(),
            entityType,
            context.Services.GetServices<IAthenaColumnMasker>());

    private static AthenaPrestoExecutable<T> CreateExecutable<T>(
        IResolverContext context,
        AthenaQueryDefinition query,
        AthenaOptions options)
        where T : class, new()
    {
        // Query fields get a service scope of their own, the statistics belong to the whole request.
        var scope = context.RequestServices.GetService<AthenaRequestScope>();

        if (scope is not null)
        {
            // The statistics listener finds the scope of the request here.
            context.ContextData[AthenaRequestScope.ContextDataKey] = scope;
        }

        return new AthenaPrestoExecutable<T>(
            context.Services.GetRequiredService<IAthenaQueryRunner>(),
            options,
            query,
            scope);
    }

    /// <summary>
    /// Returns the columns the selection set needs, or <c>null</c> when it needs all of them.
    /// </summary>
    private static IReadOnlyList<AthenaColumn>? GetSelectedColumns(
        IResolverContext context,
        AthenaEntityMap map,
        Type entityType,
        AthenaColumnGuard? guard,
        out string? undeclaredField)
    {
        var columns = new List<AthenaColumn>();
        undeclaredField = null;

        foreach (var selectedField in GetEntityFields(context.GetSelectedField(), entityType, depth: 0))
        {
            if (selectedField.Field is ObjectField field && map.FindByMember(field.Member) is { } column)
            {
                columns.Add(column);
            }
            else if (selectedField.Field is ObjectField { Member: { } member }
                && member.GetCustomAttribute<AthenaRelationAttribute>() is { } relation
                && map.Columns.FirstOrDefault(c => c.Property.Name == relation.ParentKey) is { } parentKey)
            {
                // The related rows are loaded by the key of this row, and from its partition when the relation says so.
                columns.Add(Unmasked(parentKey, guard, selectedField.Field.Name));

                if (relation.ParentPartition is { } partition
                    && map.Columns.FirstOrDefault(c => c.Property.Name == partition) is { } parentPartition)
                {
                    columns.Add(Unmasked(parentPartition, guard, selectedField.Field.Name));
                }
            }
            else if (selectedField.Field is ObjectField resolverField
                // The field of a type extension has its method in ResolverMember only.
                && (resolverField.ResolverMember ?? resolverField.Member) is { } resolver
                && resolver.GetCustomAttribute<AthenaRequiresAttribute>() is { } requires)
            {
                // The resolver has declared what it reads.
                foreach (var property in requires.Properties)
                {
                    columns.Add(map.Columns.FirstOrDefault(c => c.Property.Name == property)
                        ?? throw new InvalidOperationException(
                            $"[AthenaRequires] of `{resolver.DeclaringType?.Name}.{resolver.Name}` names `{property}`, "
                            + $"which is not a mapped property of {entityType.Name}."));
                }
            }
            else if (!selectedField.Field.IsIntrospectionField)
            {
                // A field with its own resolver may need any property of the entity.
                undeclaredField = selectedField.Field.Name;
                return null;
            }
        }

        return columns.Distinct().ToArray();
    }

    // The key of a relation is read to find the related rows: with a masked key they would not be found,
    // and with the real key the client could read it from the same object.
    private static AthenaColumn Unmasked(AthenaColumn key, AthenaColumnGuard? guard, string field)
        => guard is null || !guard.Mask(key).IsMasked
            ? key
            : throw new GraphQLException(ErrorBuilder.New()
                .SetMessage($"The field `{field}` cannot be read: `{key.Property.Name}`, which it is loaded by, is masked.")
                .SetCode(AthenaErrorCodes.ColumnForbidden)
                .Build());

    // The entity is selected directly or below the wrappers of a paging type: items, nodes, edges { node }.
    private static IEnumerable<ISelectedField> GetEntityFields(ISelectedField parent, Type entityType, int depth)
    {
        if (parent.Type.NamedType() is not ObjectType type)
        {
            yield break;
        }

        var isEntity = type.RuntimeType == entityType;

        foreach (var child in parent.GetFields())
        {
            if (isEntity)
            {
                yield return child;
            }
            else if (depth < 2)
            {
                foreach (var field in GetEntityFields(child, entityType, depth + 1))
                {
                    yield return field;
                }
            }
        }
    }

    private static AthenaQueryDefinition ApplyWhere(
        IResolverContext context,
        AthenaEntityMap map,
        AthenaQueryDefinition query,
        AthenaColumnGuard guard,
        AthenaOptions options)
    {
        if (!HasFilterArgument(context) || context.GetFilterContext() is not { } filter)
        {
            return query;
        }

        // The filter is translated to SQL, the default middleware must not apply it again.
        filter.Handled(true);

        var sql = new PrestoSqlContext
        {
            ColumnUsed = column => guard.Demand(column, AthenaColumnUsage.Filter),
            ColumnMapper = guard.Mask,
            Limits = AthenaFilterLimits.For(context, options)
        };
        var visitor = context.Services.GetService<PrestoFilterVisitor>() ?? PrestoFilterVisitor.Default;
        visitor.Visit(filter, map, sql);

        return sql.IsEmpty ? query : query.AddPredicate(sql.GetSql(), sql.RestrictedColumns, sql.EqualityColumns, sql.RangeBounds);
    }

    private static List<AthenaSortItem> GetOrderBy(
        IResolverContext context,
        AthenaEntityMap map,
        AthenaColumnGuard? guard = null)
    {
        var items = new List<AthenaSortItem>();

        if (!HasSortArgument(context) || context.GetSortingContext() is not { } sorting)
        {
            return items;
        }

        sorting.Handled(true);

        foreach (var field in sorting.GetFields().SelectMany(fields => fields))
        {
            var column = map.FindByMember(field.Field.Member)
                ?? throw new GraphQLException($"The field `{field.Field.Name}` is not mapped to an Athena column.");

            if (field.Value?.ValueNode is not EnumValueNode direction)
            {
                throw new GraphQLException($"Sorting by the nested object `{field.Field.Name}` is not supported for Athena.");
            }

            guard?.Demand(column, AthenaColumnUsage.Sort);
            items.Add(new AthenaSortItem(guard?.Mask(column) ?? column, direction.Value == "DESC"));
        }

        return items;
    }

    // The filter and the sort argument are recognized by their type: their names come from the conventions
    // of Hot Chocolate and may have been changed there.
    internal static bool HasFilterArgument(IResolverContext context)
        => context.Selection.Field.Arguments.Any(argument => argument.Type.NamedType() is IFilterInputType);

    internal static bool HasSortArgument(IResolverContext context)
        => context.Selection.Field.Arguments.Any(argument => argument.Type.NamedType() is ISortInputType);

    private static bool HasArgument(IResolverContext context, string name)
        => context.Selection.Field.Arguments.ContainsField(name);
}
