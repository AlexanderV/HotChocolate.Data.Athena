using System.Reflection;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Data.Projections.Context;
using HotChocolate.Data.Sorting;
using HotChocolate.Language;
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

    /// <summary>
    /// The joins of the relations the field selects and those the rows are sorted by (SRC-13), and what they read of the related
    /// tables. A relation that is selected more than once is joined once, with the columns of all its selections.
    /// </summary>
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

        var selections = AthenaResolverContextExtensions.GetEntityFields(context.Schema, context.GetSelectedField(), entityType, depth: 0)
            .Where(f => f.Field is ObjectField { Member: PropertyInfo property }
                && property.GetCustomAttribute<AthenaRelationAttribute>() is { Join: true }
                // A relation of a subtype (GQL-10) is not joined: the rows of the other types have no such property.
                && property.DeclaringType!.IsAssignableFrom(entityType)
                // The related rows of several types are told apart by a query of their own.
                && AthenaHierarchy.For(property.PropertyType) is not { IsPolymorphic: true })
            // A relation of the base type is selected under each subtype: it is one property.
            .GroupBy(f => AthenaJoinedRelations.Plain((PropertyInfo)((ObjectField)f.Field).Member!))
            .ToDictionary(g => g.Key, g => (IReadOnlyList<ISelectedField>)[.. g]);

        var sorted = SortKeys(context)
            .Where(key => key.Declaration.Join && AthenaHierarchy.For(key.ChildType) is not { IsPolymorphic: true })
            .GroupBy(key => AthenaJoinedRelations.Plain(key.Relation))
            .ToDictionary(g => g.Key, g => (IReadOnlyList<AthenaColumn>)[.. g.Select(key => key.Column).Distinct()]);

        // The entity itself, or any of the subtypes it is seen as.
        var entityObject = context.Schema.Types.OfType<ObjectType>().FirstOrDefault(t => t.RuntimeType == entityType)
            ?? (AthenaHierarchy.For(entityType) is null
                ? null
                : context.Schema.Types.OfType<ObjectType>().FirstOrDefault(t => entityType.IsAssignableFrom(t.RuntimeType)));
        var joins = new List<AthenaJoin>();
        long scanned = 0;

        foreach (var property in selections.Keys.Union(sorted.Keys))
        {
            var relation = property.GetCustomAttribute<AthenaRelationAttribute>()!;

            // Arguments shape the query of the relation; a join reads the related table whole.
            if (entityObject?.Fields.FirstOrDefault(f => f.Member is PropertyInfo member && AthenaJoinedRelations.Plain(member) == property)?.Arguments.Count is > 0)
            {
                continue;
            }

            var result = ((AthenaJoin Join, long Scan)?)s_create.MakeGenericMethod(property.PropertyType).Invoke(
                null,
                BindingFlags.DoNotWrapExceptions,
                binder: null,
                [
                    context,
                    selections.GetValueOrDefault(property) ?? [],
                    sorted.GetValueOrDefault(property) ?? [],
                    property,
                    relation,
                    map,
                    guard,
                    joins.Count + 1
                ],
                culture: null);

            if (result is { } planned)
            {
                joins.Add(planned.Join);
                scanned += planned.Scan;
            }
        }

        return (joins, scanned);
    }

    /// <summary>The columns of the related rows the client sorts by: <c>order: [{ keeper: { name: ASC } }]</c>.</summary>
    public static IReadOnlyList<AthenaJoinedSort> SortKeys(IResolverContext context)
    {
        if (!AthenaResolverContextExtensions.HasSortArgument(context) || context.GetSortingContext() is not { } sorting)
        {
            return [];
        }

        return [.. sorting.GetFields().SelectMany(fields => fields).SelectMany(SortKeysOf)];
    }

    /// <summary>The columns of the related row one field of the order names, none for a field of the row itself.</summary>
    public static IEnumerable<AthenaJoinedSort> SortKeysOf(ISortingFieldInfo field)
    {
        if (field.Field.Member is not PropertyInfo relation || relation.GetCustomAttribute<AthenaRelationAttribute>() is not { } declaration)
        {
            yield break;
        }

        var childType = relation.PropertyType;
        var childMap = AthenaEntityMap.For(childType);

        if (field.Value?.ValueNode is not ObjectValueNode nested || field.Field.Type.NamedType() is not ISortInputType childSort)
        {
            throw AthenaException.Create($"The field `{field.Field.Name}` is sorted by the fields of the related row.");
        }

        foreach (var item in nested.Fields)
        {
            var column = (childSort.Fields.FirstOrDefault(f => f.Name == item.Name.Value) as ISortField)?.Member is { } member ? childMap.FindByMember(member) : null;

            if (column is null || item.Value is not EnumValueNode direction)
            {
                throw AthenaException.Create($"Sorting by `{field.Field.Name}.{item.Name.Value}` is not supported: only the columns of the related row are sorted by.");
            }

            var enumType = childSort.Fields.First(f => f.Name == item.Name.Value).Type.NamedType() as SortEnumType;
            var choice = enumType?.ParseSortLiteral(direction).Operation is { } operation ? AthenaSortOperations.Decode(operation) ?? default : default;

            yield return new AthenaJoinedSort(relation, declaration, childType, column, choice.Descending)
            {
                NullsFirst = choice.NullsFirst,
                IgnoreCase = choice.IgnoreCase,
                Name = $"{field.Field.Name}.{item.Name.Value}"
            };
        }
    }

    /// <summary>
    /// The sort item of a column of a joined relation: it stands for the name the column has in the join.
    /// </summary>
    /// <exception cref="GraphQLException">The relation is not joined, or the user may not sort by the column.</exception>
    public static AthenaSortItem SortItem(IResolverContext context, AthenaJoinedSort key, IReadOnlyList<AthenaJoin> joins, bool allowIgnoreCase = true)
    {
        var column = joins.FirstOrDefault(j => j.Property == key.Relation)?.Columns.FirstOrDefault(c => c.Column == key.Column)
            ?? throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage(
                    $"The rows cannot be sorted by `{key.Relation.Name}`: the relation has to be read together with them "
                    + "(`Join = true`, and a join the query allows).")
                .SetCode(AthenaErrorCodes.ArgumentNotAllowed)
                .Build());

        AthenaSortOperations.Check(key.IgnoreCase, key.Column, key.Name ?? key.Column.Property.Name, allowIgnoreCase);
        AthenaResolverContextExtensions.CreateGuard(context, key.ChildType).Demand(key.Column, AthenaColumnUsage.Sort);

        // The select item of the join holds the value as the user sees it, a masked one included.
        // A row without a related one has NULL here, whatever the column of the related table allows.
        return new AthenaSortItem(key.Column with { Expression = column.Alias, Encoding = null, IsMasked = false, IsNullable = true }, key.Descending)
        {
            IsJoined = true,
            NullsFirst = key.NullsFirst,
            IgnoreCase = key.IgnoreCase
        };
    }

    private static (AthenaJoin Join, long Scan)? CreateFor<TChild>(
        IResolverContext context,
        IReadOnlyList<ISelectedField> selections,
        IReadOnlyList<AthenaColumn> sortColumns,
        PropertyInfo property,
        AthenaRelationAttribute relation,
        AthenaEntityMap parentMap,
        AthenaColumnGuard parentGuard,
        int number)
        where TChild : class
    {
        var childMap = AthenaEntityMap.For<TChild>();
        var guard = AthenaResolverContextExtensions.CreateGuard(context, typeof(TChild));
        var options = AthenaResolverContextExtensions.GetOptions(context, typeof(TChild));

        relation.RequirePlainKeys(property.DeclaringType!, typeof(TChild));

        var parentKeys =relation.ParentKeys.Select(name => parentMap.Columns.FirstOrDefault(c => c.Property.Name == name)
            ?? throw new InvalidOperationException($"`{property.DeclaringType?.Name}` has no mapped property `{name}`.")).ToArray();
        var childKeys = relation.ChildKeys.Select(name => childMap.Columns.FirstOrDefault(c => c.Property.Name == name)
            ?? throw new InvalidOperationException($"`{typeof(TChild).Name}` has no mapped property `{name}`.")).ToArray();

        // The query of its own tells the user why a key cannot be read.
        if (parentKeys.Any(key => parentGuard.Mask(key).IsMasked) || childKeys.Any(key => guard.Mask(key).IsMasked))
        {
            return null;
        }

        // What every selection of the relation reads; one that needs the whole entity makes it all.
        var read = new List<AthenaColumn>();
        var wholeEntity = false;

        // Of a row column only the fields some selection asks for (TYPE-03); a column no selection cuts is read whole.
        var parts = new Dictionary<AthenaColumn, AthenaNestedSelection?>();

        foreach (var selected in selections)
        {
            if (AthenaResolverContextExtensions.GetSelectedColumns(context, childMap, typeof(TChild), guard, selected, out _) is { } selectedColumns)
            {
                read.AddRange(selectedColumns);

                var cut = AthenaNestedSelection.Read(
                    childMap,
                    AthenaResolverContextExtensions.GetEntityFields(context.Schema, selected, typeof(TChild), depth: 0));

                foreach (var column in selectedColumns)
                {
                    var part = cut.GetValueOrDefault(column);

                    parts[column] = parts.TryGetValue(column, out var before) ? AthenaNestedSelection.Union(before, part) : part;
                }
            }
            else
            {
                wholeEntity = true;
            }
        }

        if (wholeEntity)
        {
            read.AddRange(childMap.Columns.Where(c => guard.IsAllowed(c, AthenaColumnUsage.Select)));
            parts.Clear();
        }

        // The values of the arguments of a column belong to the selection of the field; the query of its own has it.
        if (read.Any(column => column.Arguments is not null))
        {
            return null;
        }

        foreach (var column in read.Distinct())
        {
            guard.Demand(column, AthenaColumnUsage.Select);
        }

        // The columns the rows are sorted by are read for the order, not for the client.
        foreach (var column in sortColumns)
        {
            guard.Demand(column, AthenaColumnUsage.Sort);
        }

        var columns = read.Concat(sortColumns).Concat(childKeys).Distinct().ToArray();

        // Row filters and interceptors of the related table: what the user may not see of it is not joined.
        var query = AthenaResolverContextExtensions.ApplyFinal(
            context,
            typeof(TChild),
            // The defaults of the related entity, as the query of its own would have them (GQL-13).
            AthenaDefaultFilters.Apply(
                context,
                typeof(TChild),
                AthenaResolverContextExtensions.CreateBase(context, relation.Table, childMap, typeof(TChild)),
                options));

        // The condition of the server on the related rows (SRC-29).
        query = relation.Restrict(query);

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
        var inner = $"SELECT {string.Join(", ", columns.Select(c => guard.Mask(c).SelectSqlOf(parts.GetValueOrDefault(c))))}{ranked} FROM {query.Table}{AthenaConsistentReads.Clause(context, options)}{where}";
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

/// <summary>A column of a related row the client sorts by, see <see cref="AthenaRelationJoins.SortKeys"/>.</summary>
internal sealed record AthenaJoinedSort(
    PropertyInfo Relation,
    AthenaRelationAttribute Declaration,
    Type ChildType,
    AthenaColumn Column,
    bool Descending)
{
    /// <summary>The rows without a value, those without a related row too, come first (GQL-15).</summary>
    public bool NullsFirst { get; init; }

    /// <summary>The text of the column is sorted without regard to case (FLT-20).</summary>
    public bool IgnoreCase { get; init; }

    /// <summary>The name the client wrote it by, <c>keeper.name</c>, for the messages.</summary>
    public string? Name { get; init; }
}
