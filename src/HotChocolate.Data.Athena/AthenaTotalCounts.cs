using System.Runtime.CompilerServices;
using HotChocolate.Configuration;
using HotChocolate.Language;
using HotChocolate.Types;
using HotChocolate.Types.Descriptors;
using HotChocolate.Types.Descriptors.Configurations;
using HotChocolate.Types.Pagination;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Remembers which pages were counted only up to <see cref="AthenaOptions.MaxTotalCount"/>. The page types of Hot
/// Chocolate have <c>totalCount</c> and nowhere to say that it is a lower bound, so the page object itself carries the mark.
/// </summary>
internal static class AthenaTotalCounts
{
    private static readonly ConditionalWeakTable<object, object> s_capped = new();

    /// <summary>Marks <paramref name="page"/> when its count stopped at the limit; returns it.</summary>
    public static TPage Mark<TPage>(TPage page, bool capped)
        where TPage : class
    {
        if (capped)
        {
            s_capped.TryAdd(page, page);
        }

        return page;
    }

    public static bool IsCapped(object? page) => page is not null && s_capped.TryGetValue(page, out _);
}

/// <summary>
/// Adds <c>totalCountCapped: Boolean!</c> beside <c>totalCount</c> to the page types of Hot Chocolate
/// (<c>CollectionSegment</c> and <c>Connection</c>): <c>true</c> says that the rows are more than <c>totalCount</c>,
/// which then is the limit of <see cref="AthenaOptions.MaxTotalCount"/>.
/// </summary>
internal sealed class AthenaTotalCountTypes : TypeInterceptor
{
    public const string FieldName = "totalCountCapped";

    public override void OnBeforeCompleteType(ITypeCompletionContext completionContext, TypeSystemConfiguration configuration)
    {
        if (configuration is not ObjectTypeConfiguration { RuntimeType: { } runtimeType } type
            || !IsPage(runtimeType)
            || !type.Fields.Any(f => f.Name == "totalCount")
            || type.Fields.Any(f => f.Name == FieldName))
        {
            return;
        }

        type.Fields.Add(new ObjectFieldConfiguration(
            FieldName,
            "True when the rows are more than totalCount: the count stopped at its limit.",
            TypeReference.Create(new NonNullTypeNode(new NamedTypeNode("Boolean"))),
            resolver: null,
            pureResolver: context => AthenaTotalCounts.IsCapped(context.Parent<object>())));
    }

    // The page types of Hot Chocolate: the runtime type of the schema type is the page itself or its base class.
    private static bool IsPage(Type runtimeType)
    {
        for (var type = runtimeType; type is not null; type = type.BaseType)
        {
            if (type.Namespace == typeof(Connection<>).Namespace
                && (type.Name is "Connection" or "CollectionSegment" || type.Name is "Connection`1" or "CollectionSegment`1"))
            {
                return true;
            }
        }

        return false;
    }
}
