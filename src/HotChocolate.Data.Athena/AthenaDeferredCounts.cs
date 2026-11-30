using System.Runtime.CompilerServices;
using HotChocolate.Configuration;
using HotChocolate.Data.Projections.Context;
using HotChocolate.Execution.Processing;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Descriptors.Configurations;

namespace HotChocolate.Data.Athena;

/// <summary>
/// The <c>totalCount</c> that a client asks for with <c>@defer</c> (GQL-11): the page is returned without it, and the rows are
/// counted when the deferred part of the response is made. The page types of Hot Chocolate hold the count as a number, so the
/// page carries the way to get it and the field reads that.
/// </summary>
internal static class AthenaDeferredCounts
{
    private static readonly ConditionalWeakTable<object, Count> s_counts = new();

    /// <summary>The schema reads a deferred count of its pages, see <c>AddAthenaDefer</c>.</summary>
    internal sealed class Marker;

    /// <summary>Counts once, for the first field that asks; <c>totalCount</c> and <c>totalCountCapped</c> share the answer.</summary>
    internal sealed class Count(Func<CancellationToken, Task<(int Count, bool Capped)>> read)
    {
        private readonly object _sync = new();
        private Task<(int Count, bool Capped)>? _task;

        public Task<(int Count, bool Capped)> GetAsync(CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                return _task ??= read(cancellationToken);
            }
        }
    }

    /// <summary>Gives <paramref name="page"/> the way to count its rows later; returns it.</summary>
    public static TPage Later<TPage>(TPage page, Func<CancellationToken, Task<(int Count, bool Capped)>> read)
        where TPage : class
    {
        s_counts.AddOrUpdate(page, new Count(read));
        return page;
    }

    public static Count? Of(object? page) => page is not null && s_counts.TryGetValue(page, out var count) ? count : null;

    /// <summary>
    /// Every selection of the count of the page that the field being resolved returns is deferred, and the schema can read it
    /// later. A count that is also selected without <c>@defer</c> is part of the page.
    /// </summary>
    public static bool IsDeferred(IResolverContext context)
    {
        if (context.Selection.Field.Type.NamedType() is not ObjectType page
            || !page.Fields.TryGetField("totalCount", out var field)
            || field.Features.Get<Marker>() is null)
        {
            return false;
        }

        var flags = context.Operation.CreateDeferFlags(context.Variables);

        if (flags == 0)
        {
            return false;
        }

        // The part of the response the page belongs to; a field of it is deferred when it comes after that part.
        var own = context.Selection.GetPrimaryDeferUsage(flags);

        var selections = context.GetSelectedField().GetFields()
            .Where(f => f.Field.Name is "totalCount" or AthenaTotalCountTypes.FieldName)
            .ToArray();

        return selections.Length > 0 && selections.All(f => f.Selection.IsDeferred(flags, own));
    }
}

/// <summary>Lets <c>totalCount</c> of the page types read a count that was put off, see <see cref="AthenaDeferredCounts"/>.</summary>
internal sealed class AthenaDeferredCountTypes : TypeInterceptor
{
    public override void OnBeforeCompleteType(ITypeCompletionContext completionContext, TypeSystemConfiguration configuration)
    {
        if (configuration is not ObjectTypeConfiguration { RuntimeType: { } runtimeType } type
            || !AthenaTotalCountTypes.IsPage(runtimeType)
            || type.Fields.FirstOrDefault(f => f.Name == "totalCount") is not { PureResolver: { } held } field)
        {
            return;
        }

        // The field of Hot Chocolate reads a number of the page without a task; a count that was put off is waited for.
        // A middleware does not do here: the field has no resolver it could be wrapped around.
        field.Resolver = async context => AthenaDeferredCounts.Of(context.Parent<object>()) is { } count
            ? (await count.GetAsync(context.RequestAborted)).Count
            : held(context);
        field.PureResolver = null;
        // Without it Hot Chocolate 16 never calls an asynchronous resolver in a deferred fragment, and the response never ends.
        field.IsParallelExecutable = true;
        field.Features.Set(new AthenaDeferredCounts.Marker());
    }
}
