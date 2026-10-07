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
/// <param name="tableName">The table of the related entity.</param>
/// <param name="parentKey">The property of the declaring class that holds the key.</param>
/// <param name="childKey">The property of the related entity that refers to <paramref name="parentKey"/>.</param>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AthenaRelationAttribute(string tableName, string parentKey, string childKey)
    : ObjectFieldDescriptorAttribute
{
    public string TableName { get; } = tableName;

    public string ParentKey { get; } = parentKey;

    public string ChildKey { get; } = childKey;

    /// <summary>Lets the relation read a partitioned child table without a partition predicate.</summary>
    public bool AllowFullScan { get; set; }

    protected override void OnConfigure(
        IDescriptorContext context,
        IObjectFieldDescriptor descriptor,
        MemberInfo? member)
    {
        var property = member as PropertyInfo
            ?? throw new InvalidOperationException("[AthenaRelation] can only be applied to a property.");

        var childType = GetElementType(property.PropertyType) ?? property.PropertyType;
        var isMany = childType != property.PropertyType;

        var resolver = (IAthenaRelationResolver)Activator.CreateInstance(
            typeof(AthenaRelationResolver<>).MakeGenericType(childType),
            this,
            property.DeclaringType!,
            isMany)!;

        descriptor.Resolve(new FieldResolverDelegate(resolver.ResolveAsync));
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
    }

    public async ValueTask<object?> ResolveAsync(IResolverContext context)
    {
        // The filter is part of the batched query, the default middleware must not apply it per parent.
        if (context.Selection.Field.Arguments.ContainsField("where"))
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
        var query = context.AthenaQuery<TChild>(_relation.TableName).Include(_childKey);

        if (_relation.AllowFullScan)
        {
            query = query.AllowFullScan();
        }

        return new RelationLoader(
            query,
            _childKey,
            context.Services.GetRequiredService<IOptions<AthenaOptions>>().Value.MaxLimit,
            context.Services.GetRequiredService<IBatchScheduler>());
    }

    // The keys of both sides are compared as the type of the child key.
    private object Normalize(object key)
    {
        var type = Nullable.GetUnderlyingType(_childKey.Property.PropertyType) ?? _childKey.Property.PropertyType;
        return key.GetType() == type ? key : Convert.ChangeType(key, type, System.Globalization.CultureInfo.InvariantCulture);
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
                .Take(maxRows)
                .RequireComplete()
                .ToListAsync(cancellationToken);

            return children
                .Where(child => childKey.Property.GetValue(child) is not null)
                .ToLookup(child => childKey.Property.GetValue(child)!);
        }
    }
}
