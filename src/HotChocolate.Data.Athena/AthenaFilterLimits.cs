using System.Reflection;
using HotChocolate.Resolvers;
using HotChocolate.Types;

namespace HotChocolate.Data.Athena;

/// <summary>
/// The size of the <c>where</c> argument a client may send. A filter beyond a limit is refused before
/// Athena sees it; <c>null</c> lifts a limit.
/// </summary>
public sealed class AthenaFilterLimits
{
    /// <summary>The number of conditions: every operator of every field, also inside of <c>some</c> / <c>all</c> / <c>none</c>.</summary>
    public int? MaxPredicates { get; set; } = 100;

    /// <summary>How deep <c>and</c> / <c>or</c> / <c>some</c> / <c>all</c> / <c>none</c> may be nested into each other.</summary>
    public int? MaxDepth { get; set; } = 8;

    /// <summary>The number of values of one <c>in</c> / <c>nin</c> list.</summary>
    public int? MaxListSize { get; set; } = 1000;

    /// <summary>The length of the text of <c>contains</c>, <c>startsWith</c>, <c>endsWith</c>, <c>matches</c> and their variants.</summary>
    public int? MaxPatternLength { get; set; } = 256;

    /// <summary>
    /// How many conditions on a related table (<c>where: { logs: { some: … } }</c>) one filter may have. Each is a
    /// subquery that reads the related table, <c>0</c> turns the filter by relations off.
    /// </summary>
    public int? MaxRelationFilters { get; set; } = 4;

    internal static AthenaException TooComplex(string message)
        => AthenaException.Create(ErrorBuilder.New().SetMessage(message).SetCode(AthenaErrorCodes.FilterTooComplex).Build());

    // The limits of the field that is being resolved: its attribute replaces what it sets.
    internal static AthenaFilterLimits For(IResolverContext context, AthenaOptions options)
    {
        var limits = options.FilterLimits;

        return context.Selection.Field is ObjectField field
            && (field.ResolverMember ?? field.Member)?.GetCustomAttribute<AthenaFilterLimitsAttribute>() is { } attribute
                ? attribute.Apply(limits)
                : limits;
    }
}

/// <summary>
/// Replaces limits of <see cref="AthenaOptions.FilterLimits"/> for the filter of one field.
/// What is not set stays as configured; <see cref="Unlimited"/> lifts a limit.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Property)]
public sealed class AthenaFilterLimitsAttribute : Attribute
{
    public const int Unlimited = int.MaxValue;

    private const int NotSet = -1;

    /// <inheritdoc cref="AthenaFilterLimits.MaxPredicates"/>
    public int MaxPredicates { get; set; } = NotSet;

    /// <inheritdoc cref="AthenaFilterLimits.MaxDepth"/>
    public int MaxDepth { get; set; } = NotSet;

    /// <inheritdoc cref="AthenaFilterLimits.MaxListSize"/>
    public int MaxListSize { get; set; } = NotSet;

    /// <inheritdoc cref="AthenaFilterLimits.MaxPatternLength"/>
    public int MaxPatternLength { get; set; } = NotSet;

    /// <inheritdoc cref="AthenaFilterLimits.MaxRelationFilters"/>
    public int MaxRelationFilters { get; set; } = NotSet;

    internal AthenaFilterLimits Apply(AthenaFilterLimits limits)
        => new()
        {
            MaxPredicates = Pick(MaxPredicates, limits.MaxPredicates),
            MaxDepth = Pick(MaxDepth, limits.MaxDepth),
            MaxListSize = Pick(MaxListSize, limits.MaxListSize),
            MaxPatternLength = Pick(MaxPatternLength, limits.MaxPatternLength),
            MaxRelationFilters = Pick(MaxRelationFilters, limits.MaxRelationFilters)
        };

    private static int? Pick(int value, int? configured)
        => value switch { NotSet => configured, Unlimited => null, _ => value };
}
