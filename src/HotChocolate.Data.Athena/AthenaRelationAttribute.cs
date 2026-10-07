using System.Collections;
using System.Reflection;
using GreenDonut;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Filters;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Descriptors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Declares a relation to another table. The related rows of all parents of a page are read with one
/// query; the selection set, <c>where</c> and <c>order</c> of the field shape that query.
/// A collection property is a to-many relation, any other property a to-one relation.
/// </summary>
/// <param name="tableName">
/// The table of the related entity, optionally qualified: <c>zoo_db.animals</c>. With <see cref="Database"/>
/// set it is the bare table name and is not split at dots.
/// </param>
/// <param name="parentKey">The property of the declaring class that holds the key.</param>
/// <param name="childKey">The property of the related entity that refers to <paramref name="parentKey"/>.</param>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AthenaRelationAttribute(string tableName, string parentKey, string childKey)
    : ObjectFieldDescriptorAttribute
{
    public string TableName { get; } = tableName;

    public string ParentKey { get; } = parentKey;

    public string ChildKey { get; } = childKey;

    /// <summary>The database of the table, for names that contain a dot.</summary>
    public string? Database { get; set; }

    /// <summary>The catalog of the table, e.g. <c>s3tablescatalog/my-bucket</c>. Needs <see cref="Database"/>.</summary>
    public string? Catalog { get; set; }

    internal AthenaTable Table
        => Database is null && Catalog is null ? AthenaTable.Parse(TableName) : new AthenaTable(TableName, Database, Catalog);

    /// <summary>Lets the relation read a partitioned child table without a partition predicate.</summary>
    public bool AllowFullScan { get; set; }

    protected override void OnConfigure(
        IDescriptorContext context,
        IObjectFieldDescriptor descriptor,
        MemberInfo? member)
    {
        var property = member as PropertyInfo
            ?? throw new InvalidOperationException("[AthenaRelation] can only be applied to a property.");

        // A wrong name fails the schema, not the first request.
        _ = Table;

        var childType = GetElementType(property.PropertyType) ?? property.PropertyType;
        var isMany = childType != property.PropertyType;

        IAthenaRelationResolver resolver;

        try
        {
            resolver = (IAthenaRelationResolver)Activator.CreateInstance(
                typeof(AthenaRelationResolver<>).MakeGenericType(childType),
                this,
                property.DeclaringType!,
                isMany)!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException reason)
        {
            // The schema error says what is wrong with the relation, not that a constructor failed.
            throw new SchemaException(SchemaErrorBuilder.New().SetMessage(reason.Message).Build());
        }

        descriptor.Resolve(new FieldResolverDelegate(resolver.ResolveAsync));

        // The related rows of all parents come from one query: skip and take would cut that batch, not the
        // rows of each parent. Limits per parent need a different query (SRC-03).
        descriptor.Extend().OnBeforeCompletion((_, field) =>
        {
            if (field.Arguments.Any(argument => argument.Name is "skip" or "take"))
            {
                throw new SchemaException(SchemaErrorBuilder.New()
                    .SetMessage(
                        $"The relation `{property.DeclaringType!.Name}.{property.Name}` cannot have the arguments `skip` and `take`: "
                        + "they would apply to the rows of all parents together. Remove AthenaArguments.Paging from the relation.")
                    .Build());
            }
        });
    }

    internal static Type? GetElementType(Type type)
        => type == typeof(string)
            ? null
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

internal sealed class AthenaRelationResolver<TChild> : IAthenaRelationResolver where TChild : class, new()
{
    private readonly AthenaRelationAttribute _relation;
    private readonly PropertyInfo _parentKey;
    private readonly AthenaColumn _childKey;
    private readonly bool _isMany;

    public AthenaRelationResolver(AthenaRelationAttribute relation, Type parentType, bool isMany)
    {
        _relation = relation;
        _isMany = isMany;

        _parentKey = parentType.GetProperty(relation.ParentKey)
            ?? throw new InvalidOperationException($"`{parentType.Name}` has no property `{relation.ParentKey}`.");

        _childKey = AthenaEntityMap.For<TChild>().Columns.FirstOrDefault(c => c.Property.Name == relation.ChildKey)
            ?? throw new InvalidOperationException($"`{typeof(TChild).Name}` has no mapped property `{relation.ChildKey}`.");

        var parentKeyType = Unwrap(_parentKey.PropertyType);
        var childKeyType = Unwrap(_childKey.Property.PropertyType);

        // Keys that can never be equal fail the schema, not the first request.
        if (parentKeyType != childKeyType
            && !(parentKeyType == typeof(string) && AthenaRowMapper.GetKind(childKeyType) == AthenaColumnKind.Scalar)
            && !(childKeyType == typeof(string) && (IsNumber(parentKeyType) || parentKeyType == typeof(Guid)))
            && !(IsNumber(parentKeyType) && IsNumber(childKeyType)))
        {
            throw new InvalidOperationException(
                $"The keys of a relation cannot be compared: `{parentType.Name}.{_parentKey.Name}` ({parentKeyType.Name}) "
                + $"and `{typeof(TChild).Name}.{_childKey.Property.Name}` ({childKeyType.Name}).");
        }
    }

    private static Type Unwrap(Type type) => Nullable.GetUnderlyingType(type) ?? type;

    private static bool IsNumber(Type type)
        => type.IsPrimitive && type != typeof(bool) && type != typeof(char) || type == typeof(decimal);

    public async ValueTask<object?> ResolveAsync(IResolverContext context)
    {
        // The filter is part of the batched query, the default middleware must not apply it per parent.
        if (AthenaResolverContextExtensions.HasFilterArgument(context))
        {
            context.GetFilterContext()?.Handled(true);
        }

        var key = _parentKey.GetValue(context.Parent<object>());

        if (key is null)
        {
            return _isMany ? new List<TChild>() : null;
        }

        var scope = context.RequestServices.GetRequiredService<AthenaRequestScope>();

        // Every parent of the page resolves the same selection and shares its loader.
        var loader = scope.GetOrAddLoader(context.Selection, () => CreateLoader(context));
        var children = await loader.LoadAsync(Normalize(key), context.RequestAborted) ?? [];

        return _isMany ? children.ToList() : children.FirstOrDefault();
    }

    private RelationLoader CreateLoader(IResolverContext context)
    {
        var query = context.AthenaQuery<TChild>(_relation.Table).Include(_childKey);

        if (_relation.AllowFullScan)
        {
            query = query.AllowFullScan();
        }

        // The settings of the child entity and of the relation field.
        var options = query.Options;

        return new RelationLoader(
            query,
            _childKey,
            options.MaxLimit,
            new AthenaBatchScheduler(options.RelationBatchWindow));
    }

    // The keys of both sides are compared as the type of the child key.
    private object Normalize(object key)
    {
        var type = Unwrap(_childKey.Property.PropertyType);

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
            throw AthenaRowMapper.InvalidValue(_parentKey.Name, type, ex);
        }
    }

    private sealed class RelationLoader(
        AthenaPrestoExecutable<TChild> query,
        AthenaColumn childKey,
        int maxRows,
        IBatchScheduler scheduler)
        : GroupedDataLoader<object, TChild>(scheduler, new DataLoaderOptions())
    {
        protected override async Task<ILookup<object, TChild>> LoadGroupedBatchAsync(
            IReadOnlyList<object> keys,
            CancellationToken cancellationToken)
        {
            var children = await query
                .WhereIn(childKey, keys)
                // The rows are grouped by the key right below.
                .GroupedByInList()
                .Take(maxRows)
                .RequireComplete()
                .ToListAsync(cancellationToken);

            return children
                .Where(child => childKey.Property.GetValue(child) is not null)
                .ToLookup(child => childKey.Property.GetValue(child)!);
        }
    }
}
