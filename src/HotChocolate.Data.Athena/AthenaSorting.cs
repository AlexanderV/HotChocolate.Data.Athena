using HotChocolate.Configuration;
using HotChocolate.Data.Sorting;
using HotChocolate.Data.Sorting.Expressions;
using HotChocolate.Language;
using HotChocolate.Types;
using HotChocolate.Types.Descriptors.Configurations;

namespace HotChocolate.Data.Athena;

/// <summary>
/// The values <c>AddAthenaSorting</c> adds to the sort enum (GQL-15). Athena puts <c>NULL</c> last in both directions, so
/// <c>ASC</c> and <c>ASC_NULLS_LAST</c> are the same order.
/// </summary>
public static class AthenaSortOperations
{
    /// <summary><c>ASC_NULLS_FIRST</c></summary>
    public const int AscendingNullsFirst = 1000;

    /// <summary><c>ASC_NULLS_LAST</c></summary>
    public const int AscendingNullsLast = 1001;

    /// <summary><c>DESC_NULLS_FIRST</c></summary>
    public const int DescendingNullsFirst = 1002;

    /// <summary><c>DESC_NULLS_LAST</c></summary>
    public const int DescendingNullsLast = 1003;

    internal static readonly (int Id, string Name)[] All =
    [
        (AscendingNullsFirst, "ASC_NULLS_FIRST"),
        (AscendingNullsLast, "ASC_NULLS_LAST"),
        (DescendingNullsFirst, "DESC_NULLS_FIRST"),
        (DescendingNullsLast, "DESC_NULLS_LAST")
    ];

    // The value the client chose, as the direction and the place of NULL. The names of the enum values may have been changed by a
    // convention, so the operation behind the value decides.
    internal static (bool Descending, bool NullsFirst) Read(ISortingValueNode value, string field)
    {
        if (value.ValueNode is not EnumValueNode node)
        {
            throw new GraphQLException($"Sorting by the nested object `{field}` is not supported for Athena.");
        }

        var operation = value.Type.NamedType() is SortEnumType type ? type.ParseSortLiteral(node).Operation : -1;

        return operation switch
        {
            DefaultSortOperations.Ascending or AscendingNullsLast => (false, false),
            DefaultSortOperations.Descending or DescendingNullsLast => (true, false),
            AscendingNullsFirst => (false, true),
            DescendingNullsFirst => (true, true),
            _ => (node.Value.StartsWith("DESC", StringComparison.Ordinal), false)
        };
    }
}

// Hot Chocolate wants a handler for every operation of the enum; the order itself is turned into SQL.
internal sealed class AthenaSortOperationHandler : SortOperationHandler<QueryableSortContext, QueryableSortOperation>
{
    public override bool CanHandle(
        ITypeCompletionContext context,
        EnumTypeConfiguration typeConfiguration,
        SortEnumValueConfiguration valueConfiguration)
        => valueConfiguration.Operation is >= AthenaSortOperations.AscendingNullsFirst and <= AthenaSortOperations.DescendingNullsLast;
}
