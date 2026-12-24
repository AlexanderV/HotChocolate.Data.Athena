using HotChocolate.Configuration;
using HotChocolate.Data.Athena.Metadata;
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

    /// <summary><c>ASC_IGNORE_CASE</c>: <c>ORDER BY lower("column")</c> (FLT-20).</summary>
    public const int AscendingIgnoreCase = 1004;

    /// <summary><c>DESC_IGNORE_CASE</c></summary>
    public const int DescendingIgnoreCase = 1005;

    /// <summary><c>ASC_NULLS_FIRST_IGNORE_CASE</c></summary>
    public const int AscendingNullsFirstIgnoreCase = 1006;

    /// <summary><c>ASC_NULLS_LAST_IGNORE_CASE</c></summary>
    public const int AscendingNullsLastIgnoreCase = 1007;

    /// <summary><c>DESC_NULLS_FIRST_IGNORE_CASE</c></summary>
    public const int DescendingNullsFirstIgnoreCase = 1008;

    /// <summary><c>DESC_NULLS_LAST_IGNORE_CASE</c></summary>
    public const int DescendingNullsLastIgnoreCase = 1009;

    internal static readonly (int Id, string Name)[] All =
    [
        (AscendingNullsFirst, "ASC_NULLS_FIRST"),
        (AscendingNullsLast, "ASC_NULLS_LAST"),
        (DescendingNullsFirst, "DESC_NULLS_FIRST"),
        (DescendingNullsLast, "DESC_NULLS_LAST")
    ];

    /// <summary>The values of <see cref="All"/> that sort text without regard to case, which the schema offers unless the server leaves them out.</summary>
    internal static readonly (int Id, string Name)[] IgnoreCase =
    [
        (AscendingIgnoreCase, "ASC_IGNORE_CASE"),
        (DescendingIgnoreCase, "DESC_IGNORE_CASE"),
        (AscendingNullsFirstIgnoreCase, "ASC_NULLS_FIRST_IGNORE_CASE"),
        (AscendingNullsLastIgnoreCase, "ASC_NULLS_LAST_IGNORE_CASE"),
        (DescendingNullsFirstIgnoreCase, "DESC_NULLS_FIRST_IGNORE_CASE"),
        (DescendingNullsLastIgnoreCase, "DESC_NULLS_LAST_IGNORE_CASE")
    ];

    // The value the client chose, as the direction, the place of NULL and whether the case is ignored. The names of the enum values
    // may have been changed by a convention, so the operation behind the value decides.
    internal static AthenaSortChoice Read(ISortingValueNode value, string field)
    {
        if (value.ValueNode is not EnumValueNode node)
        {
            throw AthenaException.Create($"Sorting by the nested object `{field}` is not supported for Athena.");
        }

        var operation = value.Type.NamedType() is SortEnumType type ? type.ParseSortLiteral(node).Operation : -1;

        return Decode(operation) ?? new AthenaSortChoice(node.Value.StartsWith("DESC", StringComparison.Ordinal), NullsFirst: false, IgnoreCase: false);
    }

    /// <summary>What the operation of a value of the sort enum asks for, <c>null</c> for one that is not known.</summary>
    internal static AthenaSortChoice? Decode(int operation)
        => operation switch
        {
            DefaultSortOperations.Ascending or AscendingNullsLast => new AthenaSortChoice(false, false, false),
            DefaultSortOperations.Descending or DescendingNullsLast => new AthenaSortChoice(true, false, false),
            AscendingNullsFirst => new AthenaSortChoice(false, true, false),
            DescendingNullsFirst => new AthenaSortChoice(true, true, false),
            AscendingIgnoreCase or AscendingNullsLastIgnoreCase => new AthenaSortChoice(false, false, true),
            DescendingIgnoreCase or DescendingNullsLastIgnoreCase => new AthenaSortChoice(true, false, true),
            AscendingNullsFirstIgnoreCase => new AthenaSortChoice(false, true, true),
            DescendingNullsFirstIgnoreCase => new AthenaSortChoice(true, true, true),
            _ => null
        };

    /// <summary>
    /// Turns the choice of <c>ASC_IGNORE_CASE</c> into a refusal where the server does not allow it or the column is not text (FLT-20).
    /// Nothing happens for a choice that keeps the case.
    /// </summary>
    /// <param name="ignoreCase">What the client chose.</param>
    /// <param name="column">The column, or the field of a row, that is sorted by.</param>
    /// <param name="field">The name the client knows it by, for the message.</param>
    /// <param name="allowed">The server allows sorting ignoring case here (<see cref="AthenaOptions.SortIgnoreCase"/>).</param>
    /// <exception cref="GraphQLException">The server does not allow it, or the column is not text.</exception>
    internal static void Check(bool ignoreCase, AthenaColumn column, string field, bool allowed)
    {
        if (!ignoreCase)
        {
            return;
        }

        if (!allowed)
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage($"Sorting `{field}` ignoring case is not available here.")
                .SetCode(AthenaErrorCodes.SortIgnoreCaseDisabled)
                .Build());
        }

        if (!IsText(column))
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage($"`{field}` is not text: only text can be sorted ignoring case.")
                .SetCode(AthenaErrorCodes.InvalidSort)
                .Build());
        }
    }

    /// <summary>The column holds text, the only kind of value that has a case.</summary>
    internal static bool IsText(AthenaColumn column)
        => column.Kind == AthenaColumnKind.Scalar && (Nullable.GetUnderlyingType(column.StoredType) ?? column.StoredType) == typeof(string);
}

/// <summary>What a value of the sort enum asks for: the direction, where <c>NULL</c> stands and whether the case is ignored (FLT-20).</summary>
internal readonly record struct AthenaSortChoice(bool Descending, bool NullsFirst, bool IgnoreCase);

// Hot Chocolate wants a handler for every operation of the enum; the order itself is turned into SQL.
internal sealed class AthenaSortOperationHandler : SortOperationHandler<QueryableSortContext, QueryableSortOperation>
{
    public override bool CanHandle(
        ITypeCompletionContext context,
        EnumTypeConfiguration typeConfiguration,
        SortEnumValueConfiguration valueConfiguration)
        => valueConfiguration.Operation is >= AthenaSortOperations.AscendingNullsFirst and <= AthenaSortOperations.DescendingNullsLastIgnoreCase;
}
