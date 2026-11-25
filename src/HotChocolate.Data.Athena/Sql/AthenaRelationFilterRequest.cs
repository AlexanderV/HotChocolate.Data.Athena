using System.Linq.Expressions;
using System.Reflection;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Filters;

namespace HotChocolate.Data.Athena.Sql;

/// <summary>Which related rows make a parent match.</summary>
public enum AthenaRelationMatch
{
    /// <summary>At least one related row satisfies the condition; without a condition, there is one.</summary>
    Some,

    /// <summary>No related row satisfies the condition; without a condition, there is none.</summary>
    None,

    /// <summary>Every related row satisfies the condition: no related row fails it, or has a condition that is unknown.</summary>
    All
}

/// <summary>
/// A condition on the related rows of a parent that the filter visitor hands to the part that knows the
/// related table.
/// </summary>
/// <param name="Field">The name of the field in the filter, which the client knows the relation by.</param>
/// <param name="Property">The property of the parent that declares the relation.</param>
/// <param name="Relation">The declaration.</param>
/// <param name="Match">Which related rows make a parent match.</param>
/// <param name="Condition">The condition on a related row, <c>null</c> for none.</param>
/// <param name="ParentKeys">The columns of the parent that hold the key, as the user may use them.</param>
/// <param name="ParentPartition">The column of the parent that holds the partition of the related rows, if the relation has one.</param>
internal sealed record AthenaRelationFilterRequest(
    string Field,
    PropertyInfo Property,
    AthenaRelationAttribute Relation,
    AthenaRelationMatch Match,
    IFilterInfo? Condition,
    IReadOnlyList<AthenaColumn> ParentKeys,
    AthenaColumn? ParentPartition)
{
    /// <summary>The condition a developer wrote in C# (<see cref="AthenaRelationQueryExtensions"/>) instead of <see cref="Condition"/>.</summary>
    public LambdaExpression? Expression { get; init; }
}
