using System.Collections;
using System.Reflection;
using GreenDonut;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Data.Filters;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Descriptors;
using HotChocolate.Types.Pagination;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Declares a relation to another table. The related rows of all parents of a page are read with one
/// query; the selection set, <c>where</c> and <c>order</c> of the field shape that query.
/// A collection property is a to-many relation, any other property a to-one relation.
/// The declaring class is an entity, or the type of the result of an aggregate (<c>AthenaAggregate&lt;TSource, TResult&gt;</c>):
/// the key of a group, or a value a function computes, then leads to the related rows (MIX-09).
/// </summary>
/// <param name="tableName">
/// The table of the related entity, optionally qualified: <c>zoo_db.animals</c>. With <see cref="Database"/>
/// set it is the bare table name and is not split at dots.
/// </param>
/// <param name="parentKey">
/// The property of the declaring class that holds the key; in the result of an aggregate a key of the groups or a value of a function.
/// A key of several columns names them all, separated by commas:
/// <c>"Region,Number"</c>.
/// </param>
/// <param name="childKey">
/// The property of the related entity that refers to <paramref name="parentKey"/>; for a key of several columns the properties
/// in the same order: <c>"Region,Number"</c>. A related row belongs to a parent when all of them are equal.
/// </param>
[AttributeUsage(AttributeTargets.Property)]
public class AthenaRelationAttribute(string tableName, string parentKey, string childKey)
    : ObjectFieldDescriptorAttribute
{
    public string TableName { get; } = tableName;

    public string ParentKey { get; } = parentKey;

    public string ChildKey { get; } = childKey;

    /// <summary>The properties of the key, one for a simple key.</summary>
    internal string[] ParentKeys => Names(ParentKey);

    /// <summary>The properties of the key of the related entity, in the order of <see cref="ParentKeys"/>.</summary>
    internal string[] ChildKeys => Names(ChildKey);

    private static string[] Names(string list) => [.. list.Split(',', StringSplitOptions.TrimEntries)];

    /// <summary>The database of the table, for names that contain a dot.</summary>
    public string? Database { get; set; }

    /// <summary>The catalog of the table, e.g. <c>s3tablescatalog/my-bucket</c>. Needs <see cref="Database"/>.</summary>
    public string? Catalog { get; set; }

    internal AthenaTable Table
        => Database is null && Catalog is null ? AthenaTable.Parse(TableName) : new AthenaTable(TableName, Database, Catalog);

    /// <summary>Lets the relation read a partitioned child table without a partition predicate.</summary>
    public bool AllowFullScan { get; set; }

    /// <summary>
    /// The property of the declaring class whose value is the partition of the related rows. Set together with
    /// <see cref="ChildPartition"/>: the related rows are then read from the partitions of the parents only
    /// (<c>WHERE day IN (...) AND fk IN (...)</c>), and a row belongs to a parent when both the key and the
    /// partition value are equal.
    /// </summary>
    public string? ParentPartition { get; set; }

    /// <summary>The partition property of the related entity that <see cref="ParentPartition"/> is compared with.</summary>
    public string? ChildPartition { get; set; }

    /// <summary>
    /// The most related rows a parent gets, <c>0</c> for no limit. With the arguments <c>skip</c> and <c>take</c>
    /// (<see cref="UseAthenaArgumentsAttribute"/> with <see cref="AthenaArguments.Paging"/>) the client may ask for
    /// fewer, never for more. The rows are counted in the order of the <c>order</c> argument, without one by the
    /// property <c>Id</c> of the related entity when it has one.
    /// </summary>
    public int MaxPerParent { get; set; }

    /// <summary>
    /// Whether a client may filter the parents by the related rows: <c>zones(where: { logs: { some: … } })</c>. With
    /// <c>false</c> the relation is not in the filter type of the parent, so the schema does not offer it. How many such
    /// conditions one filter may have is <see cref="AthenaFilterLimits.MaxRelationFilters"/>.
    /// </summary>
    public bool Filterable { get; set; } = true;

    /// <summary>
    /// Whether a client may sort the parents by a column of the related row: <c>zones(order: [{ keeper: { name: ASC } }])</c>
    /// (SRC-13). Only a to-one relation that is read by a join (<see cref="Join"/>) can be sorted by; every other relation is
    /// not in the sort type of the parent. With <c>false</c> this one is not either.
    /// </summary>
    public bool Sortable { get; set; } = true;

    /// <summary>
    /// A condition on the related rows that the server sets, SQL over the columns of the related table (SRC-29):
    /// <c>"deleted" = false</c>. It holds wherever the related rows are read — the query of the relation, a join, the subquery
    /// of a filter by it — and the client cannot weaken it. Trusted text of the server, never input of a client. It does not
    /// narrow the partitions of the related table. The way to narrow the batch of a relation, or to change its window, is
    /// <c>[AthenaSettings]</c> on the property.
    /// </summary>
    public string? Predicate { get; set; }

    internal AthenaQueryDefinition Restrict(AthenaQueryDefinition query)
        => string.IsNullOrWhiteSpace(Predicate) ? query : query.AddPredicate($"({Predicate})");

    /// <summary>
    /// The keys of a relation are compared as the values of their properties, which a converter would change (TYPE-05).
    /// </summary>
    internal void RequirePlainKeys(Type parent, Type child)
    {
        var converted = ParentKeys.Select(name => (Type: parent, Name: name))
            .Concat(ParentPartition is null ? [] : [(Type: parent, Name: ParentPartition)])
            .Concat(ChildKeys.Select(name => (Type: child, Name: name)))
            .Concat(ChildPartition is null ? [] : [(Type: child, Name: ChildPartition)])
            .FirstOrDefault(key => key.Type.GetProperty(key.Name) is { } property
                && (property.IsDefined(typeof(AthenaConverterAttribute)) || property.GetCustomAttribute<AthenaColumnAttribute>() is { Uuid: true }));

        if (converted.Type is not null)
        {
            throw new InvalidOperationException(
                $"`{converted.Type.Name}.{converted.Name}` has a converter and is a key of a relation: the keys are compared as they are stored, so a column that is read through a converter cannot be one.");
        }
    }

    /// <summary>
    /// Reads a to-one relation together with its parent: the statement of the parent <c>LEFT JOIN</c>s the related
    /// table, so the related rows cost no query of their own (SRC-09). The related table is read whole, with the
    /// conditions of its row filters, and joined by the engine: use it for small tables, such as dictionaries. A field
    /// that has arguments, a related table whose partition the query does not narrow, and a request of a server that
    /// turned <see cref="AthenaOptions.JoinRelations"/> off are read the usual way, by a query of their own; so is a relation of the
    /// groups of an aggregate, which have no statement of a parent to join into (MIX-09).
    /// </summary>
    public bool Join { get; set; }

    /// <summary>
    /// The key of the related table is unique, so the join needs no care for a repeated key. Without it the first related
    /// row of a key is chosen (<c>row_number()</c>), which is what the query of its own does too; with it a repeated key
    /// repeats the parent row. Only with <see cref="Join"/>.
    /// </summary>
    public bool UniqueKey { get; set; }

    protected override void OnConfigure(
        IDescriptorContext context,
        IObjectFieldDescriptor descriptor,
        MemberInfo? member)
    {
        var property = member as PropertyInfo
            ?? throw new InvalidOperationException("[AthenaRelation] can only be applied to a property.");

        CheckDeclaration(property);

        var childType = GetElementType(property.PropertyType) ?? property.PropertyType;
        var isMany = childType != property.PropertyType;

        // A property of type Connection<T> is read as pages: every parent gets its own page of the related rows (HC-06).
        var isConnection = IsConnection(property.PropertyType);

        IAthenaRelationResolver resolver;

        try
        {
            resolver = (IAthenaRelationResolver)Activator.CreateInstance(
                typeof(AthenaRelationResolver<>).MakeGenericType(childType),
                this,
                property.DeclaringType!,
                isMany,
                isConnection,
                false)!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException reason)
        {
            // The schema error says what is wrong with the relation, not that a constructor failed.
            throw new SchemaException(SchemaErrorBuilder.New().SetMessage(reason.Message).Build());
        }

        descriptor.Resolve(new FieldResolverDelegate(resolver.ResolveAsync));

        // A parent of a to-one relation has one related row: there is nothing to skip or to take.
        descriptor.Extend().OnBeforeCompletion((_, field) =>
        {
            if (!isMany && field.Arguments.Any(argument => argument.Name is "skip" or "take"))
            {
                throw new SchemaException(SchemaErrorBuilder.New()
                    .SetMessage(
                        $"The relation `{property.DeclaringType!.Name}.{property.Name}` reads one row: it cannot have the arguments "
                        + "`skip` and `take`. Remove AthenaArguments.Paging from the relation.")
                    .Build());
            }

            if (isConnection)
            {
                CheckConnection(property, field.Arguments.Select(argument => argument.Name));
            }
        });

        if ((Join || UniqueKey) && (isMany || !Join))
        {
            throw new SchemaException(SchemaErrorBuilder.New()
                .SetMessage(
                    isMany
                        ? $"The relation `{property.DeclaringType!.Name}.{property.Name}` reads many rows: {nameof(Join)} and {nameof(UniqueKey)} are for a to-one relation."
                        : $"{nameof(UniqueKey)} of the relation `{property.DeclaringType!.Name}.{property.Name}` has a meaning with {nameof(Join)} only.")
                .Build());
        }

        if (Join && (ParentPartition is not null || ChildPartition is not null))
        {
            // A join reads the whole related table: it is not narrowed by the partitions of the parents.
            throw new SchemaException(SchemaErrorBuilder.New()
                .SetMessage($"The relation `{property.DeclaringType!.Name}.{property.Name}` is read by a join, which does not narrow the related table by the partitions of the parents: drop {nameof(ParentPartition)} and {nameof(ChildPartition)}.")
                .Build());
        }

        if (!isMany && MaxPerParent > 0)
        {
            throw new SchemaException(SchemaErrorBuilder.New()
                .SetMessage($"The relation `{property.DeclaringType!.Name}.{property.Name}` reads one row: {nameof(MaxPerParent)} has no meaning there.")
                .Build());
        }
    }

    /// <summary>What a relation of any kind needs: a table that can be named, keys that match, a limit that is not negative.</summary>
    internal void CheckDeclaration(PropertyInfo property)
    {
        // A wrong name fails the schema, not the first request.
        _ = Table;

        if (ParentKeys.Concat(ChildKeys).Any(string.IsNullOrEmpty) || ParentKeys.Length != ChildKeys.Length)
        {
            throw new SchemaException(SchemaErrorBuilder.New()
                .SetMessage(
                    $"The keys of the relation `{property.DeclaringType!.Name}.{property.Name}` do not match: `{ParentKey}` and `{ChildKey}` "
                    + "have to name the same number of properties, separated by commas.")
                .Build());
        }

        if (MaxPerParent < 0)
        {
            throw new SchemaException(SchemaErrorBuilder.New()
                .SetMessage($"{nameof(MaxPerParent)} of the relation `{property.DeclaringType!.Name}.{property.Name}` must not be negative.")
                .Build());
        }
    }

    // A connection is read by the arguments of its pages: the offset and the removal of equal rows have no meaning there.
    private static void CheckConnection(PropertyInfo property, IEnumerable<string> arguments)
    {
        var names = arguments.ToArray();
        var name = $"`{property.DeclaringType!.Name}.{property.Name}`";

        if (!names.Contains("first"))
        {
            throw new SchemaException(SchemaErrorBuilder.New()
                .SetMessage($"The relation {name} is a connection: it needs [UsePaging], which gives it the arguments `first` and `after`.")
                .Build());
        }

        if (names.FirstOrDefault(argument => argument is "skip" or "take" or "distinct") is { } offending)
        {
            throw new SchemaException(SchemaErrorBuilder.New()
                .SetMessage(
                    $"The relation {name} is a connection: it pages by `first`, `after`, `last` and `before`, so it cannot have the argument `{offending}`. "
                    + "Remove it from [UseAthenaArguments].")
                .Build());
        }
    }

    internal static bool IsConnection(Type type)
        => type is { IsGenericType: true } && type.GetGenericTypeDefinition() == typeof(Connection<>);

    /// <summary>The type of the related rows of a to-many relation: the element of a collection or of a connection.</summary>
    internal static Type? GetElementType(Type type)
        => type == typeof(string)
            ? null
            : IsConnection(type)
                ? type.GetGenericArguments()[0]
                : type.IsArray
                    ? type.GetElementType()
                    : type.GetInterfaces().Append(type)
                        .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                        ?.GetGenericArguments()[0];
}

internal interface IAthenaRelationResolver
{
    ValueTask<object?> ResolveAsync(IResolverContext context);
}

internal sealed class AthenaRelationResolver<TChild> : IAthenaRelationResolver where TChild : class
{
    private readonly AthenaRelationAttribute _relation;
    private readonly PropertyInfo[] _parentKeys;
    private readonly AthenaColumn[] _childKeys;
    private readonly PropertyInfo? _parentPartition;
    private readonly AthenaColumn? _childPartition;
    private readonly bool _isMany;
    private readonly bool _isConnection;
    private readonly bool _isAggregate;
    private readonly Type _parentType;

    // The columns of the entity the keys are, when the parent is a group of a client-shaped aggregation (MIX-10).
    private AthenaColumn[]? _groupKeys;
    private AthenaColumn? _groupPartition;

    public AthenaRelationResolver(AthenaRelationAttribute relation, Type parentType, bool isMany, bool isConnection, bool isAggregate)
    {
        _relation = relation;
        _parentType = parentType;
        _isMany = isMany;
        _isConnection = isConnection;
        _isAggregate = isAggregate;

        relation.RequirePlainKeys(parentType, typeof(TChild));

        _parentKeys =[.. relation.ParentKeys.Select(name => parentType.GetProperty(name)
            ?? throw new InvalidOperationException($"`{parentType.Name}` has no property `{name}`."))];

        _childKeys = [.. relation.ChildKeys.Select(name => AthenaEntityMap.For<TChild>().Columns.FirstOrDefault(c => c.Property.Name == name)
            ?? throw new InvalidOperationException($"`{typeof(TChild).Name}` has no mapped property `{name}`."))];

        for (var i = 0; i < _parentKeys.Length; i++)
        {
            EnsureComparable(parentType, _parentKeys[i], _childKeys[i]);
        }

        if (!string.IsNullOrWhiteSpace(relation.Predicate))
        {
            try
            {
                AthenaExpressionReads.Find(relation.Predicate, AthenaEntityMap.For<TChild>().FindByColumn);
            }
            catch (GraphQLException ex)
            {
                throw new InvalidOperationException(
                    $"The predicate of the relation to `{typeof(TChild).Name}` is not a single SQL expression: {ex.Message}");
            }
        }

        if (relation.ParentPartition is null && relation.ChildPartition is null)
        {
            return;
        }

        if (relation.ParentPartition is null || relation.ChildPartition is null)
        {
            throw new InvalidOperationException(
                $"The relation to `{typeof(TChild).Name}` needs both {nameof(AthenaRelationAttribute.ParentPartition)} "
                + $"and {nameof(AthenaRelationAttribute.ChildPartition)}.");
        }

        _parentPartition = parentType.GetProperty(relation.ParentPartition)
            ?? throw new InvalidOperationException($"`{parentType.Name}` has no property `{relation.ParentPartition}`.");

        _childPartition = AthenaEntityMap.For<TChild>().Columns.FirstOrDefault(c => c.Property.Name == relation.ChildPartition)
            ?? throw new InvalidOperationException($"`{typeof(TChild).Name}` has no mapped property `{relation.ChildPartition}`.");

        EnsureComparable(parentType, _parentPartition, _childPartition);
    }

    // Values that can never be equal fail the schema, not the first request.
    private static void EnsureComparable(Type parentType, PropertyInfo parent, AthenaColumn child)
    {
        var parentKeyType = Unwrap(parent.PropertyType);
        var childKeyType = Unwrap(child.Property.PropertyType);

        if (parentKeyType != childKeyType
            && !(parentKeyType == typeof(string) && AthenaRowMapper.GetKind(childKeyType) == AthenaColumnKind.Scalar)
            && !(childKeyType == typeof(string) && (IsNumber(parentKeyType) || parentKeyType == typeof(Guid)))
            && !(IsNumber(parentKeyType) && IsNumber(childKeyType)))
        {
            throw new InvalidOperationException(
                $"The keys of a relation cannot be compared: `{parentType.Name}.{parent.Name}` ({parentKeyType.Name}) "
                + $"and `{typeof(TChild).Name}.{child.Property.Name}` ({childKeyType.Name}).");
        }
    }

    private static Type Unwrap(Type type) => Nullable.GetUnderlyingType(type) ?? type;

    private static bool IsNumber(Type type)
        => type.IsPrimitive && type != typeof(bool) && type != typeof(char) || type == typeof(decimal);

    public async ValueTask<object?> ResolveAsync(IResolverContext context)
    {
        try
        {
            return await LoadAsync(context);
        }
        catch (GraphQLException ex)
        {
            // A batch that was refused has its entry already; a loader that could not be made has none.
            AthenaResolverContextExtensions.RecordRefusal(context, typeof(TChild), _relation.Table, ex);
            throw;
        }
    }

    private async ValueTask<object?> LoadAsync(IResolverContext context)
    {
        // The filter is part of the batched query, the default middleware must not apply it per parent.
        if (AthenaResolverContextExtensions.HasFilterArgument(context))
        {
            AthenaResolverContextExtensions.FilterContextOf(context)?.Handled(true);
        }

        var parent = context.Parent<object>();

        // The statement of the parent read it together with the row (SRC-09): there is nothing to load.
        if (context.Selection.Field is ObjectField { Member: PropertyInfo joined } && AthenaJoinedRelations.IsJoined(parent, joined))
        {
            return joined.GetValue(parent);
        }

        var (keys, partition) = parent is AthenaAggregateRow group
            ? ReadGroup(group)
            : (_parentKeys.Select(key => key.GetValue(parent)).ToArray(), _parentPartition?.GetValue(parent));

        var scope = context.RequestServices.GetRequiredService<AthenaRequestScope>();

        // A parent without a key, or without the partition its rows are in, has no related rows.
        if (keys.Any(key => key is null) || (_parentPartition is not null && partition is null))
        {
            // The aggregate of no rows is read like that of any parent: it counts none (MIX-03).
            if (_isAggregate)
            {
                return await scope.GetOrAddLoader(context.Selection, () => CreateAggregateLoader(context))
                    .LoadAsync(AggregateLoader.NoKey, context.RequestAborted);
            }

            return _isConnection
                ? new Connection<TChild>([], new ConnectionPageInfo(false, false, null, null), 0)
                : _isMany ? new List<TChild>() : null;
        }

        var key = NormalizeKey(keys);
        var loaderKey = partition is null
            ? key
            : (key, Normalize(partition, _parentPartition!, _childPartition!));

        // The aggregates of the related rows of every parent are read with one query (MIX-03).
        if (_isAggregate)
        {
            return await scope.GetOrAddLoader(context.Selection, () => CreateAggregateLoader(context))
                .LoadAsync(loaderKey, context.RequestAborted);
        }

        // Every parent of the page resolves the same selection and shares its loader.
        if (_isConnection)
        {
            return await scope.GetOrAddLoader(context.Selection, () => CreateConnectionLoader(context))
                .LoadAsync(loaderKey, context.RequestAborted);
        }

        var loader = scope.GetOrAddLoader(context.Selection, () => CreateLoader(context));
        var children = await loader.LoadAsync(loaderKey, context.RequestAborted) ?? [];

        return _isMany ? children.ToList() : children.FirstOrDefault();
    }

    // A group of a client-shaped aggregation has the keys it was grouped by as values of its result columns; a key the request did
    // not group by is not there, and the group has no related rows (MIX-10).
    private (object?[] Keys, object? Partition) ReadGroup(AthenaAggregateRow group)
    {
        var map = AthenaEntityMap.For(_parentType);

        _groupKeys ??= [.. _relation.ParentKeys.Select(name => map.Columns.First(c => c.Property.Name == name && c.RowField is null))];
        _groupPartition ??= _relation.ParentPartition is { } partition
            ? map.Columns.First(c => c.Property.Name == partition && c.RowField is null)
            : null;

        object? Read(AthenaColumn column) => group.GetValue(AthenaAggregateSchema.KeyAlias(column), AthenaAggregateSchema.KeyType(column));

        return ([.. _groupKeys.Select(Read)], _groupPartition is null ? null : Read(_groupPartition));
    }

    // One column is the value itself, several are a tuple that is compared by value.
    private object NormalizeKey(object?[] values)
        => _parentKeys.Length == 1
            ? Normalize(values[0]!, _parentKeys[0], _childKeys[0])
            : new AthenaKeyTuple([.. values.Select((value, i) => Normalize(value!, _parentKeys[i], _childKeys[i]))]);

    // The query of the batch: what the field asks for of the related rows, with the keys they are matched to the parents by.
    private AthenaPrestoExecutable<TChild> CreateBatchQuery(IResolverContext context)
    {
        var query = context.AthenaQuery<TChild>(_relation.Table);

        // The rows are matched to their parents by the real key, which the client could then read from them.
        if (_childKeys.Append(_childPartition).FirstOrDefault(c => c is not null && query.MaskedColumns.ContainsKey(c.Name)) is { } masked)
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage($"The field `{context.Selection.Field.Name}` cannot be read: `{masked.Property.Name}`, which it is loaded by, is masked.")
                .SetCode(AthenaErrorCodes.ColumnForbidden)
                .Build());
        }

        foreach (var childKey in _childKeys)
        {
            query = query.Include(childKey);
        }

        // The condition of the server on the related rows holds for the batch too (SRC-29).
        query = query.Revise(_relation.Restrict);

        if (_childPartition is not null)
        {
            query = query.Include(_childPartition);
        }

        if (_relation.AllowFullScan)
        {
            query = query.AllowFullScan();
        }

        return query;
    }

    private ConnectionLoader CreateConnectionLoader(IResolverContext context)
    {
        var query = CreateBatchQuery(context);
        var options = query.Options;

        return new ConnectionLoader(
            query,
            query.ReadGroupPageRequest(context, _relation.MaxPerParent > 0 ? _relation.MaxPerParent : null),
            _childKeys,
            _childPartition,
            options.MaxLimit,
            new AthenaBatchScheduler(options.RelationBatchWindow));
    }

    private RelationLoader CreateLoader(IResolverContext context)
    {
        var query = CreateBatchQuery(context);

        // `skip` and `take` of the field count the rows of each parent, the batch is limited below.
        query = query.LimitPerGroup(
            _childPartition is null ? _childKeys : [.. _childKeys, _childPartition],
            _relation.MaxPerParent > 0 ? _relation.MaxPerParent : null,
            AthenaEntityMap.For<TChild>().Keys);

        // The settings of the child entity and of the relation field.
        var options = query.Options;

        return new RelationLoader(
            query,
            _childKeys,
            _childPartition,
            options.MaxLimit,
            new AthenaBatchScheduler(options.RelationBatchWindow));
    }

    // The values of both sides are compared as the type of the child property.
    private static object Normalize(object key, PropertyInfo parent, AthenaColumn child)
    {
        var type = Unwrap(child.Property.PropertyType);

        if (key.GetType() == type)
        {
            return key;
        }

        try
        {
            // Text is read the way the values of a column are read; numbers are widened or narrowed.
            return key is string text
                ? AthenaRowMapper.ConvertValue(text, type)
                : type == typeof(string)
                    ? Convert.ToString(key, System.Globalization.CultureInfo.InvariantCulture)!
                    : Convert.ChangeType(key, type, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (AthenaRowMapper.IsConversionError(ex))
        {
            throw AthenaRowMapper.InvalidValue(parent.Name, type, ex);
        }
    }

    private sealed class RelationLoader(
        AthenaPrestoExecutable<TChild> query,
        AthenaColumn[] childKeys,
        AthenaColumn? childPartition,
        int maxRows,
        IBatchScheduler scheduler)
        : GroupedDataLoader<object, TChild>(scheduler, new DataLoaderOptions())
    {
        protected override async Task<ILookup<object, TChild>> LoadGroupedBatchAsync(
            IReadOnlyList<object> keys,
            CancellationToken cancellationToken)
        {
            if (childPartition is not null)
            {
                return await LoadFromPartitionsAsync(keys.Cast<(object Key, object Partition)>().ToArray(), cancellationToken);
            }

            var children = await WhereKeys(query, childKeys, keys)
                // The rows are grouped by the key right below.
                .GroupedByInList()
                .Take(maxRows)
                .RequireComplete()
                .ToListAsync(cancellationToken);

            return children
                .Where(child => KeyOf(child, childKeys) is not null)
                .ToLookup(child => KeyOf(child, childKeys)!);
        }

        // The partitions of the parents come first: without them the whole child table is scanned for the keys.
        private async Task<ILookup<object, TChild>> LoadFromPartitionsAsync(
            (object Key, object Partition)[] keys,
            CancellationToken cancellationToken)
        {
            var children = await WhereKeys(
                    query.WhereIn(childPartition!, keys.Select(k => k.Partition).Distinct()),
                    childKeys,
                    keys.Select(k => k.Key).Distinct().ToArray())
                .GroupedByInList()
                .Take(maxRows)
                .RequireComplete()
                .ToListAsync(cancellationToken);

            // A row belongs to the parent with both its key and its partition.
            return children
                .Where(child => KeyOf(child, childKeys) is not null && childPartition!.Property.GetValue(child) is not null)
                .ToLookup(child => (object)(KeyOf(child, childKeys)!, childPartition!.Property.GetValue(child)!));
        }
    }

    // The aggregate of the related rows of each parent (MIX-03): the rows of all parents of the batch are grouped by the key of
    // the relation in one statement.
    private AggregateLoader CreateAggregateLoader(IResolverContext context)
    {
        var aggregation = context.AthenaAggregation<TChild>(_relation.Table).Revise(_relation.Restrict);

        if (_relation.AllowFullScan)
        {
            aggregation = aggregation.AllowFullScan();
        }

        var options = AthenaResolverContextExtensions.GetOptions(context, typeof(TChild));

        return new AggregateLoader(
            aggregation,
            _childKeys,
            _childPartition,
            options.MaxLimit,
            new AthenaBatchScheduler(options.RelationBatchWindow));
    }

    private sealed class AggregateLoader(
        AthenaAggregationQuery<TChild> query,
        AthenaColumn[] childKeys,
        AthenaColumn? childPartition,
        int maxRows,
        IBatchScheduler scheduler)
        : BatchDataLoader<object, AthenaAggregateRow>(scheduler, new DataLoaderOptions())
    {
        /// <summary>The key of a parent that has none: it has no related rows, and this is what its aggregate counts.</summary>
        public static readonly object NoKey = new();

        private const string KeyAlias = "athena_pk";
        private const string PartitionAlias = "athena_pp";

        protected override async Task<IReadOnlyDictionary<object, AthenaAggregateRow>> LoadBatchAsync(
            IReadOnlyList<object> keys,
            CancellationToken cancellationToken)
        {
            var real = keys.Where(key => !ReferenceEquals(key, NoKey)).ToArray();
            var found = new Dictionary<object, AthenaAggregateRow>();

            if (real.Length > 0)
            {
                foreach (var row in await Source(real).ExecuteAsync(
                    executable => executable.Take(maxRows).RequireComplete(),
                    cancellationToken))
                {
                    if (GroupOf(row) is { } group)
                    {
                        found.TryAdd(group, row);
                    }
                }
            }

            // A parent with no related rows is a group of no rows: the counts are 0, the rest is null.
            var empty = query.EmptyRow();

            return keys.ToDictionary(key => key, key => found.GetValueOrDefault(key) ?? empty);
        }

        // The rows of the keys, one group of each; of the partitions of the parents when the relation says so.
        private AthenaAggregationQuery<TChild> Source(object[] keys)
        {
            var columns = childPartition is null ? childKeys : [.. childKeys, childPartition];
            var aliases = columns.Select((_, i) => i == childKeys.Length ? PartitionAlias : KeyAlias + i).ToArray();
            var source = query;
            IReadOnlyCollection<object> values = keys;

            if (childPartition is not null)
            {
                var pairs = keys.Select(key => ((object Key, object Partition))key).ToArray();

                source = source.WhereIn(childPartition, [.. pairs.Select(pair => pair.Partition).Distinct()]);
                values = [.. pairs.Select(pair => pair.Key).Distinct()];
            }

            source = childKeys.Length == 1
                ? source.WhereIn(childKeys[0], [.. values])
                : source.WhereInTuples(childKeys, [.. values.Cast<AthenaKeyTuple>()]);

            return source.PerGroup(columns, aliases);
        }

        // The key of the parent the row of the group belongs to, as the parents are looked up by it.
        private object? GroupOf(AthenaAggregateRow row)
        {
            var values = childKeys
                .Select((column, i) => row.GetValue(KeyAlias + i, Unwrap(column.Property.PropertyType)))
                .ToArray();

            if (values.Any(value => value is null))
            {
                return null;
            }

            object key = childKeys.Length == 1 ? values[0]! : new AthenaKeyTuple(values!);

            if (childPartition is null)
            {
                return key;
            }

            return row.GetValue(PartitionAlias, Unwrap(childPartition.Property.PropertyType)) is { } partition
                ? (key, partition)
                : null;
        }
    }

    // A connection per parent (HC-06): the pages of all parents of the batch are read with one query.
    private sealed class ConnectionLoader(
        AthenaPrestoExecutable<TChild> query,
        AthenaGroupPageRequest request,
        AthenaColumn[] childKeys,
        AthenaColumn? childPartition,
        int maxRows,
        IBatchScheduler scheduler)
        : BatchDataLoader<object, Connection<TChild>>(scheduler, new DataLoaderOptions())
    {
        protected override async Task<IReadOnlyDictionary<object, Connection<TChild>>> LoadBatchAsync(
            IReadOnlyList<object> keys,
            CancellationToken cancellationToken)
        {
            // The partitions of the parents come first: without them the whole child table is scanned for the keys.
            AthenaPrestoExecutable<TChild> ForKeys(AthenaPrestoExecutable<TChild> source, IReadOnlyCollection<object> parents)
                => childPartition is null
                    ? WhereKeys(source, childKeys, parents)
                    : WhereKeys(
                        source.WhereIn(childPartition, parents.Select(key => ((object Key, object Partition))key).Select(k => k.Partition).Distinct()),
                        childKeys,
                        parents.Select(key => ((object Key, object Partition))key).Select(k => k.Key).Distinct().ToArray());

            // A row belongs to the parent with both its key and its partition.
            object? GroupOf(TChild child)
                => KeyOf(child, childKeys) is { } key
                    ? childPartition is null
                        ? key
                        : childPartition.Property.GetValue(child) is { } partition ? (key, partition) : null
                    : null;

            return await query.ReadGroupedConnectionsAsync(
                request,
                ForKeys,
                childPartition is null ? childKeys : [.. childKeys, childPartition],
                GroupOf,
                keys,
                maxRows,
                cancellationToken);
        }
    }

    // One column is compared with `IN`, several as tuples: `(a, b) IN ((1, 'x'), (2, 'y'))`.
    private static AthenaPrestoExecutable<TChild> WhereKeys(
        AthenaPrestoExecutable<TChild> source,
        AthenaColumn[] childKeys,
        IReadOnlyCollection<object> keys)
        => childKeys.Length == 1
            ? source.WhereIn(childKeys[0], keys)
            : source.WhereInTuples(childKeys, [.. keys.Cast<AthenaKeyTuple>()]);

    // The key of a related row as the parents are looked up by it; `null` when a part of it is missing.
    private static object? KeyOf(TChild child, AthenaColumn[] childKeys)
    {
        var values = childKeys.Select(key => key.Property.GetValue(child)).ToArray();

        return values.Any(value => value is null)
            ? null
            : childKeys.Length == 1 ? values[0] : new AthenaKeyTuple(values);
    }
}
