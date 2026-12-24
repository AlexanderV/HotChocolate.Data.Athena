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
        where T : class
    {
        try
        {
            return CreateQuery<T>(context, map => AthenaQueryDefinition.Create(table, map));
        }
        catch (GraphQLException ex)
        {
            RecordRefusal(context, typeof(T), table, ex);
            throw;
        }
    }

    /// <summary>
    /// Creates a query over <paramref name="sql"/>, a <c>SELECT</c> that the server wrote (SRC-11): its columns are the columns
    /// of <typeparamref name="T"/>, and what the client asks for - the selection set, <c>where</c>, <c>order</c> - goes on top of
    /// it, <c>SELECT ... FROM (sql) WHERE ... ORDER BY ... LIMIT</c>. The query can be a join, an aggregation, a <c>WITH</c>
    /// query. It has to be a single query; it is checked on its own before it stands in the statement.
    /// </summary>
    /// <param name="context">The resolver context.</param>
    /// <param name="sql">
    /// The query. The places <c>{0}</c>, <c>{1}</c> take <paramref name="parameters"/> as literals of their types, escaped; text of
    /// the client never belongs to it. <c>{{</c> and <c>}}</c> are braces.
    /// </param>
    /// <param name="parameters">The values of the places.</param>
    /// <exception cref="GraphQLException">The text is not a single query.</exception>
    /// <exception cref="ArgumentException">The places and the values do not match.</exception>
    public static AthenaPrestoExecutable<T> AthenaSql<T>(this IResolverContext context, string sql, params object?[] parameters)
        where T : class
    {
        var seed = AthenaSqlSource.Seed(sql, parameters, AthenaEntityMap.For<T>());

        try
        {
            return CreateQuery<T>(context, _ => seed);
        }
        catch (GraphQLException ex)
        {
            RecordRefusal(context, typeof(T), seed.RelatedTables.FirstOrDefault() ?? seed.Table, ex);
            throw;
        }
    }

    /// <summary>
    /// Creates a query over the rows of several tables that hold one entity, <c>UNION ALL</c> of their columns (SRC-20): the
    /// shards of a table by year or by region. What the client asks for goes on top of the union as it goes on top of a table,
    /// and the engine pushes the conditions into every table. The tables are the server's choice; a client argument may narrow
    /// the list, never name a table. A table of the entity that is computed (<c>[AthenaExpression]</c>, <c>[AthenaUnnest]</c>)
    /// cannot be read this way.
    /// </summary>
    /// <param name="context">The resolver context.</param>
    /// <param name="tables">The tables, at least one, none twice.</param>
    /// <exception cref="ArgumentException">No table, or a table twice.</exception>
    /// <exception cref="InvalidOperationException">The entity has a computed column.</exception>
    public static AthenaPrestoExecutable<T> AthenaUnion<T>(this IResolverContext context, IReadOnlyList<AthenaTable> tables)
        where T : class
    {
        var seed = AthenaSqlSource.SeedUnion(tables, AthenaEntityMap.For<T>());

        try
        {
            return CreateQuery<T>(context, _ => seed);
        }
        catch (GraphQLException ex)
        {
            RecordRefusal(context, typeof(T), tables[0], ex);
            throw;
        }
    }

    /// <inheritdoc cref="AthenaUnion{T}(IResolverContext, IReadOnlyList{AthenaTable})"/>
    public static AthenaPrestoExecutable<T> AthenaUnion<T>(this IResolverContext context, params AthenaTable[] tables)
        where T : class
        => context.AthenaUnion<T>((IReadOnlyList<AthenaTable>)tables);

    private static AthenaPrestoExecutable<T> CreateQuery<T>(IResolverContext context, Func<AthenaEntityMap, AthenaQueryDefinition> seed)
        where T : class
    {
        var map = AthenaEntityMap.For<T>();
        var guard = CreateGuard(context, typeof(T));
        guard.DemandDiscriminator(map);

        var columns = GetSelectedColumns(context, map, typeof(T), guard, out var undeclaredField);
        var selectsAll = columns is null;

        if (columns is null)
        {
            // A resolver needs the entity, not a particular column: what the user may not read is left out.
            columns = map.RowColumns.Where(c => guard.IsAllowed(c, AthenaColumnUsage.Select)).ToArray();
        }
        else
        {
            foreach (var column in columns)
            {
                guard.Demand(column, AthenaColumnUsage.Select);
            }
        }

        // The type of each row is told by the discriminator, which the server reads whether the client asks for it or not.
        var discriminator = map.Hierarchy is { IsPolymorphic: true } ? map.Discriminator : null;

        if (discriminator is not null && columns.All(c => c.Name != discriminator.Name))
        {
            columns = [.. columns, discriminator];
        }

        if (columns.Count == 0)
        {
            // Only __typename is selected: the rows still have to be counted, one column is enough.
            // It is read from the table like any other, so it has to be one the user may read.
            columns =
            [
                map.Columns.FirstOrDefault(c => guard.IsAllowed(c, AthenaColumnUsage.Select))
                    ?? throw AthenaException.Create(ErrorBuilder.New()
                        .SetMessage($"None of the fields of `{typeof(T).Name}` may be read.")
                        .SetCode(AthenaErrorCodes.ColumnForbidden)
                        .Build())
            ];
        }

        // The values of the arguments of the computed columns go into their expressions (SRC-14).
        columns = AthenaExpressionArguments.Fill(context, map, typeof(T), columns, context.GetSelectedField());

        var options = GetOptions(context, typeof(T));

        var read = selectsAll ? [] : GetEntityFields(context.Schema, context.GetSelectedField(), typeof(T), depth: 0).ToArray();

        // Of a row (or an array of rows) only the fields the client selects are read (TYPE-03).
        var nested = selectsAll ? [] : AthenaNestedSelection.Read(map, read);

        // The arrays the client cuts (`tags(take: 2)`) are read through filter and slice.
        var cuts = selectsAll
            ? []
            : AthenaArrays.Read(
                context,
                map,
                read,
                guard,
                AthenaFilterLimits.For(context, options),
                options.NegationMatchesNull,
                context.Services.GetService<PrestoFilterVisitor>() ?? PrestoFilterVisitor.Default,
                options.FilterOperators,
                nested);

        foreach (var (column, selection) in nested)
        {
            if (!cuts.ContainsKey(column) && columns.Contains(column))
            {
                cuts[column] = guard.Mask(column).SelectSqlOf(selection);
            }
        }

        var joined = AthenaRelationJoins.Plan(context, map, guard, typeof(T), options);

        var filtered = AthenaDefaultFilters.Apply(
            context,
            typeof(T),
            ApplyWhere(context, map, CreateBase(context, seed(map), typeof(T)), guard, options),
            options);

        var query = filtered with
        {
            // The to-one relations that are read together with the rows (SRC-09).
            Joins = joined.Joins,
            RelatedTables = [.. filtered.RelatedTables, .. joined.Joins.Select(j => j.Table)],
            SubqueryScanBytes = filtered.SubqueryScanBytes + joined.ScanBytes,
            Columns = columns.Select(c => cuts.TryGetValue(c, out var cut) ? cut : guard.Mask(c).SelectSql).ToArray(),
            OrderBy = GetOrderBy(context, map, options.SortIgnoreCase, guard, joined.Joins),
            UndeclaredField = undeclaredField,
            MaskedColumns = guard.MaskAll(map).Masked
        };

        // The server chose the columns of its order itself: they are not checked like those of `order`.
        query = query.WithServerOrder(options.DefaultOrder, options.ForcedOrder, typeof(T));

        // The second stage of the interceptors: the last word of the server over what the client chose.
        return AthenaClientArguments.Apply(context, CreateExecutable<T>(context, query, options, guard))
            .Revise(final => ApplyFinal(context, typeof(T), final));
    }

    /// <summary>
    /// Creates the aggregation that the arguments and the selection set of a
    /// <see cref="UseAthenaAggregationAttribute{T}"/> field describe.
    /// </summary>
    public static AthenaAggregationQuery<T> AthenaAggregation<T>(this IResolverContext context, AthenaTable table)
        where T : class
    {
        try
        {
            var map = AthenaEntityMap.For<T>();
            var guard = CreateGuard(context, typeof(T));
            var options = GetOptions(context, typeof(T));
            var query = AthenaClientArguments.FullScan(
                context,
                AthenaDefaultFilters.Apply(
                    context,
                    typeof(T),
                    ApplyWhere(context, map, CreateBase(context, table, map, typeof(T)), guard, options),
                    options),
                options.Arguments);

            var shaped = AthenaAggregationQuery<T>.Shape(context, query, guard, options, out var page);

            return new AthenaAggregationQuery<T>(shaped, definition => Final(definition, options), page: page);
        }
        catch (GraphQLException ex)
        {
            RecordRefusal(context, typeof(T), table, ex);
            throw;
        }

        // The final stage sees the aggregation when it runs.
        AthenaPrestoExecutable<AthenaAggregateRow> Final(AthenaQueryDefinition definition, AthenaOptions options)
        {
            try
            {
                return CreateExecutable<AthenaAggregateRow>(context, ApplyFinal(context, typeof(T), definition), options);
            }
            catch (GraphQLException ex)
            {
                RecordRefusal(context, typeof(T), table, ex);
                throw;
            }
        }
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
        where TSource : class
        where TResult : class
    {
        try
        {
            return CreateAggregate(context, table, configure);
        }
        catch (GraphQLException ex)
        {
            RecordRefusal(context, typeof(TSource), table, ex);
            throw;
        }
    }

    private static AthenaPrestoExecutable<TResult> CreateAggregate<TSource, TResult>(
        IResolverContext context,
        AthenaTable table,
        Action<AthenaAggregateBuilder<TSource, TResult>> configure)
        where TSource : class
        where TResult : class
    {
        var sourceMap = AthenaEntityMap.For<TSource>();
        var resultMap = AthenaEntityMap.For<TResult>();

        var builder = new AthenaAggregateBuilder<TSource, TResult>();
        configure(builder);

        // The groups are sorted by their own items: a field of a row is no item of a group.
        var orderBy = GetOrderBy(context, resultMap, GetOptions(context, typeof(TSource)).SortIgnoreCase, allowRows: false);
        var selected = GetSelectedColumns(context, resultMap, typeof(TResult), null, out _);

        // Aggregates nobody asked for are not computed, they would only add scanned columns.
        var items = builder.Items
            .Where(i => i.IsKey
                || selected is null
                || selected.Contains(i.Target)
                || builder.FilterColumns.Contains(i.Target)
                || orderBy.Any(o => o.Column == i.Target))
            .ToArray();

        var guard = CreateGuard(context, typeof(TSource));
        var source = builder.Apply(CreateBase(context, table, sourceMap, typeof(TSource)));

        var options = GetOptions(context, typeof(TSource));
        var query = AthenaDefaultFilters.Apply(context, typeof(TSource), ApplyWhere(context, sourceMap, source, guard, options), options) with
        {
            Columns = items.Select(i => i.Target.Kind == AthenaColumnKind.Json
                ? $"{AthenaJsonProjection.Build(i.Target.Property.PropertyType, i.Sql, i.Sql, i.Target.IsFixedLength)} AS {i.Target.Alias}"
                : $"{i.Sql} AS {i.Target.Alias}").ToArray(),
            GroupBy = items.Where(i => i.IsKey).Select(i => i.Sql).ToArray(),
            IsAggregate = true,
            OrderBy = orderBy
        };

        return CreateExecutable<TResult>(context, ApplyFinal(context, typeof(TSource), query), options);
    }

    /// <summary>
    /// Leaves an audit entry for a query a check refused before it had a statement: a column the user may not
    /// read, a filter over the limits, an argument the server does not allow, the final stage.
    /// </summary>
    internal static void RecordRefusal(IResolverContext context, Type entityType, AthenaTable table, GraphQLException exception)
        => RecordRefusal(context, entityType, table.ToSql(), exception);

    internal static void RecordRefusal(IResolverContext context, Type entityType, string table, GraphQLException exception)
    {
        if (context.RequestServices.GetService<AthenaRequestScope>() is not { IsAudited: true } scope)
        {
            return;
        }

        scope.RecordRefusal(exception, GetOptions(context, entityType).AuditDetail, AthenaAuditOrigin.From(context), table);
    }

    // Row filters and other interceptors come first, the client cannot get in front of them.
    internal static AthenaQueryDefinition CreateBase(
        IResolverContext context,
        AthenaTable table,
        AthenaEntityMap map,
        Type entityType)
        => CreateBase(context, AthenaQueryDefinition.Create(table, map), entityType);

    internal static AthenaQueryDefinition CreateBase(IResolverContext context, AthenaQueryDefinition seed, Type entityType)
        => context.Services.GetServices<IAthenaQueryInterceptor>().Aggregate(
            seed with { FullScanConsented = AthenaClientArguments.Consents(context) },
            (query, interceptor) => interceptor.Apply(entityType, query, context.Services));

    // Each interceptor sees what the one before it made of the query.
    internal static AthenaQueryDefinition ApplyFinal(IResolverContext context, Type entityType, AthenaQueryDefinition query)
    {
        var interceptors = context.Services.GetServices<IAthenaQueryInterceptor>().ToArray();

        if (interceptors.Length == 0)
        {
            return query;
        }

        var principal = context.RequestServices.GetService<AthenaRequestScope>()?.Principal;

        return interceptors.Aggregate(query, (current, interceptor) => interceptor.ApplyFinal(new AthenaFinalQuery(entityType, current, context, principal)));
    }

    // The global options with the settings of the entity and of the field on top.
    internal static AthenaOptions GetOptions(IResolverContext context, Type entityType)
        => AthenaSettings.Resolve(context.Services.GetRequiredService<IOptions<AthenaOptions>>().Value, entityType, context);

    internal static AthenaColumnGuard CreateGuard(IResolverContext context, Type entityType)
        => new(
            context.Services.GetService<IAthenaColumnAuthorizer>(),
            entityType,
            context.Services.GetServices<IAthenaColumnMasker>());

    private static AthenaPrestoExecutable<T> CreateExecutable<T>(
        IResolverContext context,
        AthenaQueryDefinition query,
        AthenaOptions options,
        AthenaColumnGuard? guard = null)
        where T : class
    {
        // Query fields get a service scope of their own, the statistics belong to the whole request.
        var scope = context.RequestServices.GetService<AthenaRequestScope>();

        if (scope is not null)
        {
            // The statistics listener finds the scope of the request here.
            context.ContextData[AthenaRequestScope.ContextDataKey] = scope;
            scope.ReadLimits(context);
        }

        return new AthenaPrestoExecutable<T>(
            context.Services.GetRequiredService<IAthenaQueryRunner>(),
            options,
            // One moment for every query of the request (SRC-17), unless the query reads another one.
            AthenaConsistentReads.Pin(context, options, query),
            scope,
            // The context is reused once the request is over: what the audit needs is copied now.
            // The audit, the idempotency key (the path of the field), the field and the operation of the metrics, the log scopes (OBS-09) and the log of slow queries (OBS-08) need to know where the query came from.
            scope is { IsAudited: true } or { IdempotencyKey: not null } or { ExplainAsked: true } or { LogScopesEnabled: true } || options.Attribution != AthenaAttribution.None || AthenaStatisticsDecision.Shown(context.ContextData)
                || (options.MetricDimensions & (AthenaMetricDimensions.Field | AthenaMetricDimensions.Operation)) != 0
                || options.SlowQueries.IsActive
                ? AthenaAuditOrigin.From(context)
                : null,
            guard);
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
        => GetSelectedColumns(context, map, entityType, guard, context.GetSelectedField(), out undeclaredField);

    /// <summary>
    /// The columns the fields below <paramref name="root"/> need: the field that is being resolved, or a related
    /// entity that is read together with it.
    /// </summary>
    internal static IReadOnlyList<AthenaColumn>? GetSelectedColumns(
        IResolverContext context,
        AthenaEntityMap map,
        Type entityType,
        AthenaColumnGuard? guard,
        ISelectedField root,
        out string? undeclaredField)
    {
        var columns = new List<AthenaColumn>();
        undeclaredField = null;

        foreach (var selectedField in GetEntityFields(context.Schema, root, entityType, depth: 0))
        {
            // The type whose field it is: the entity, or a subtype of it (GQL-10).
            var owner = (selectedField.Field as ObjectField)?.DeclaringType is ObjectType declaring ? declaring.RuntimeType : null;

            if (selectedField.Field is ObjectField field && map.FindByMember(field.Member) is { } column)
            {
                columns.Add(column);
            }
            else if (selectedField.Field is ObjectField { Member: { } member }
                && member.GetCustomAttribute<AthenaRelationAttribute>() is { } relation
                && relation.ParentKeys.Select(name => map.FindByProperty(name, owner)).ToArray() is { } parentKeys
                && parentKeys.All(key => key is not null))
            {
                // The related rows are loaded by the key of this row, and from its partition when the relation says so.
                foreach (var parentKey in parentKeys)
                {
                    columns.Add(Unmasked(parentKey!, guard, selectedField.Field.Name));
                }

                if (relation.ParentPartition is { } partition
                    && map.FindByProperty(partition, owner) is { } parentPartition)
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
                    columns.Add(map.FindByProperty(property, owner)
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

        // A field of the base type is selected under every subtype: the column is read once.
        return columns.DistinctBy(c => c.Name).ToArray();
    }

    // The key of a relation is read to find the related rows: with a masked key they would not be found,
    // and with the real key the client could read it from the same object.
    private static AthenaColumn Unmasked(AthenaColumn key, AthenaColumnGuard? guard, string field)
        => guard is null || !guard.Mask(key).IsMasked
            ? key
            : throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage($"The field `{field}` cannot be read: `{key.Property.Name}`, which it is loaded by, is masked.")
                .SetCode(AthenaErrorCodes.ColumnForbidden)
                .Build());

    // The entity is selected directly or below the wrappers of a paging type: items, nodes, edges { node }.
    internal static IEnumerable<ISelectedField> GetEntityFields(
        ISchemaDefinition schema,
        ISelectedField parent,
        Type entityType,
        int depth)
    {
        var named = parent.Type.NamedType();

        // An interface or a union (GQL-10): the fields the client selects of each type the entity can be.
        if (named is InterfaceType or UnionType)
        {
            foreach (var possible in schema.GetPossibleTypes((ITypeDefinition)named).OfType<ObjectType>())
            {
                if (entityType.IsAssignableFrom(possible.RuntimeType))
                {
                    foreach (var child in parent.GetFields(possible, false))
                    {
                        yield return child;
                    }
                }
            }

            yield break;
        }

        if (named is not ObjectType type)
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
                foreach (var field in GetEntityFields(schema, child, entityType, depth + 1))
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
        if (!HasFilterArgument(context) || FilterContextOf(context) is not { } filter)
        {
            return query;
        }

        // The filter is translated to SQL, the default middleware must not apply it again.
        filter.Handled(true);

        var sql = TranslateFilter(context, map, filter, guard, options, query.IsDerived ? null : query.Table);

        return sql.IsEmpty
            ? query with { ClientFilterColumns = sql.MentionedColumns }
            : query.AddPredicate(sql.GetSql(), sql.RestrictedColumns, sql.EqualityColumns, sql.RangeBounds, sql.EqualityValueCounts)
                with
                {
                    ClientFilterColumns = sql.MentionedColumns,
                    SubqueryScanBytes = query.SubqueryScanBytes + sql.SubqueryScanBytes,
                    RelatedTables = [.. query.RelatedTables, .. sql.SubqueryTables]
                };
    }

    internal static PrestoSqlContext TranslateFilter(
        IResolverContext context,
        AthenaEntityMap map,
        IFilterContext filter,
        AthenaColumnGuard guard,
        AthenaOptions options,
        string? parentTable = null)
    {
        var limits = AthenaFilterLimits.For(context, options);
        var sql = new PrestoSqlContext
        {
            ColumnUsed = column => guard.Demand(column, AthenaColumnUsage.Filter),
            ColumnMapper = guard.Mask,
            Limits = limits,
            NegationMatchesNull = options.NegationMatchesNull,
            FilterOperators = options.FilterOperators.Count == 0 ? null : (IReadOnlyDictionary<string, bool>)options.FilterOperators
        };

        // Conditions on related tables are subqueries of the statement; where there is none (the filter of an
        // aggregate function) they have no place.
        if (parentTable is not null)
        {
            sql.RelationFilter = new AthenaRelationFilters(context, limits, AthenaTable.LastPart(parentTable), (subqueryTable, bytes) =>
                {
                    sql.SubqueryTables.Add(subqueryTable);
                    sql.SubqueryScanBytes += bytes;
                }).Build;
        }

        var visitor = context.Services.GetService<PrestoFilterVisitor>() ?? PrestoFilterVisitor.Default;
        visitor.Visit(filter, map, sql);

        return sql;
    }

    private static List<AthenaSortItem> GetOrderBy(
        IResolverContext context,
        AthenaEntityMap map,
        bool allowIgnoreCase,
        AthenaColumnGuard? guard = null,
        IReadOnlyList<AthenaJoin>? joins = null,
        bool allowRows = true)
    {
        var items = new List<AthenaSortItem>();

        if (!HasSortArgument(context) || context.GetSortingContext() is not { } sorting)
        {
            return items;
        }

        sorting.Handled(true);

        foreach (var field in sorting.GetFields().SelectMany(fields => fields))
        {
            // A column of the related row of a joined relation (SRC-13).
            if (field.Field.Member is PropertyInfo relation && relation.IsDefined(typeof(AthenaRelationAttribute)))
            {
                items.AddRange(AthenaRelationJoins.SortKeysOf(field).Select(key => AthenaRelationJoins.SortItem(context, key, joins ?? [], allowIgnoreCase)));
                continue;
            }

            var column = map.FindByMember(field.Field.Member)
                ?? throw AthenaException.Create($"The field `{field.Field.Name}` is not mapped to an Athena column.");

            if (field.Value is null)
            {
                throw AthenaException.Create($"Sorting by the nested object `{field.Field.Name}` is not supported for Athena.");
            }

            // The fields of a row (MIX-01) belong to the column that holds it, which is the column the rights and the masks apply to.
            if (field.Value is ISortingInfo nested && allowRows)
            {
                guard?.Demand(column, AthenaColumnUsage.Sort);
                items.AddRange(AthenaNestedSort.Items(column, guard?.Mask(column) ?? column, field.Field.Name, nested, allowIgnoreCase));
                continue;
            }

            var choice = AthenaSortOperations.Read(field.Value, field.Field.Name);

            AthenaSortOperations.Check(choice.IgnoreCase, column, field.Field.Name, allowIgnoreCase);
            guard?.Demand(column, AthenaColumnUsage.Sort);
            items.Add(new AthenaSortItem(guard?.Mask(column) ?? column, choice.Descending)
            {
                NullsFirst = choice.NullsFirst,
                IgnoreCase = choice.IgnoreCase,
                IsOfSubtype = column.Property.DeclaringType is { } owner && !owner.IsAssignableFrom(map.Type)
            });
        }

        return items;
    }

    // Hot Chocolate finds no filter in an argument that cannot be null (GQL-12), and what is not translated would read
    // every row: the context of such an argument is made here.
    internal static IFilterContext? FilterContextOf(IResolverContext context)
        => context.Selection.Field.Arguments.FirstOrDefault(a => a.Type is NonNullType && a.Type.NamedType() is IFilterInputType) is { } required
            ? new FilterContext(
                context,
                required.Type.NamedType(),
                context.ArgumentLiteral<IValueNode>(required.Name),
                context.Services.GetRequiredService<InputParser>())
            : context.GetFilterContext();

    // The filter and the sort argument are recognized by their type: their names come from the conventions
    // of Hot Chocolate and may have been changed there.
    internal static bool HasFilterArgument(IResolverContext context)
        => context.Selection.Field.Arguments.Any(argument => argument.Type.NamedType() is IFilterInputType);

    internal static bool HasSortArgument(IResolverContext context)
        => context.Selection.Field.Arguments.Any(argument => argument.Type.NamedType() is ISortInputType);

    private static bool HasArgument(IResolverContext context, string name)
        => context.Selection.Field.Arguments.ContainsField(name);
}
