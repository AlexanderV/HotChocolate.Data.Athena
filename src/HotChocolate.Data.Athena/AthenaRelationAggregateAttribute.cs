using System.Reflection;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Descriptors;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Declares the aggregates of the related rows of a parent (MIX-03): the number of related rows and what the functions of
/// <see cref="AthenaAggregateFunctions"/> make of their columns, for each parent of a page, <c>zones { name logStats { count
/// sum { weight } } }</c>. The rows of all the parents of a page are grouped by the key of the relation in one statement, not
/// counted by a statement of their own for each. The field is the aggregate of <typeparamref name="TChild"/> as
/// <see cref="UseAthenaAggregationAttribute{T}"/> offers it, without the groups: the client chooses the functions and the
/// columns by the selection set, the rows they see by <c>where</c>. A parent that has no related rows has the count 0 and the
/// other functions null.
/// </summary>
/// <remarks>
/// The property that has it is of type <see cref="AthenaAggregateRow"/> and no column of the entity. Everything that
/// <see cref="AthenaRelationAttribute"/> says of the keys, the partitions, the condition of the server (<c>Predicate</c>) and
/// the table holds here, but <c>Join</c>, <c>UniqueKey</c> and <c>MaxPerParent</c>, which are for the related rows themselves.
/// </remarks>
/// <typeparam name="TChild">The entity of the related rows.</typeparam>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AthenaRelationAggregateAttribute<TChild> : AthenaRelationAttribute where TChild : class
{
    private readonly AthenaAggregationSettings _settings = new();

    public AthenaRelationAggregateAttribute(string tableName, string parentKey, string childKey)
        : base(tableName, parentKey, childKey)
    {
        // The parents are not filtered by an aggregate; sorting by a relation needs a join, which is refused here.
        Filterable = false;
    }

    /// <summary>
    /// The prefix of the generated types, <c>ZoneLogStats</c> for the property <c>LogStats</c> of <c>Zone</c> when not set. Two
    /// fields that allow different things need different names.
    /// </summary>
    public string? Name
    {
        get => _settings.Name;
        set => _settings.Name = value;
    }

    /// <inheritdoc cref="AthenaAggregationSettings.Functions"/>
    public AthenaAggregateFunctions Functions
    {
        get => _settings.Functions;
        set => _settings.Functions = value;
    }

    /// <inheritdoc cref="AthenaAggregationSettings.AggregateFields"/>
    public string[]? AggregateFields
    {
        get => _settings.AggregateFields;
        set => _settings.AggregateFields = value;
    }

    /// <inheritdoc cref="AthenaAggregationSettings.MaxCollected"/>
    public int MaxCollected
    {
        get => _settings.MaxCollected;
        set => _settings.MaxCollected = value;
    }

    /// <inheritdoc cref="AthenaAggregationSettings.FieldFilters"/>
    public bool FieldFilters
    {
        get => _settings.FieldFilters;
        set => _settings.FieldFilters = value;
    }

    /// <inheritdoc cref="AthenaAggregationSettings.MaxFieldFilters"/>
    public int MaxFieldFilters
    {
        get => _settings.MaxFieldFilters;
        set => _settings.MaxFieldFilters = value;
    }

    protected override void OnConfigure(
        IDescriptorContext context,
        IObjectFieldDescriptor descriptor,
        MemberInfo? member)
    {
        var property = member as PropertyInfo
            ?? throw new InvalidOperationException("[AthenaRelationAggregate] can only be applied to a property.");

        var name = $"`{property.DeclaringType!.Name}.{property.Name}`";

        CheckDeclaration(property);

        if (property.PropertyType != typeof(AthenaAggregateRow))
        {
            throw AthenaAggregationTypes.Error(
                $"The property {name} is the aggregate of a relation: its type has to be `{nameof(AthenaAggregateRow)}`, not `{property.PropertyType.Name}`.");
        }

        if (Join || UniqueKey || MaxPerParent > 0)
        {
            throw AthenaAggregationTypes.Error(
                $"The relation {name} aggregates the related rows: {nameof(Join)}, {nameof(UniqueKey)} and {nameof(MaxPerParent)} are for the rows themselves.");
        }

        IAthenaRelationResolver resolver;

        try
        {
            resolver = new AthenaRelationResolver<TChild>(this, property.DeclaringType!, isMany: false, isConnection: false, isAggregate: true);
        }
        catch (InvalidOperationException ex)
        {
            // The schema error says what is wrong with the relation.
            throw AthenaAggregationTypes.Error(ex.Message);
        }

        descriptor.Resolve(new FieldResolverDelegate(resolver.ResolveAsync));

        AthenaAggregationField.ConfigureRelation<TChild>(descriptor, context, _settings, $"{property.DeclaringType.Name}{property.Name}", Table);
    }
}
