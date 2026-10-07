using HotChocolate.Data;
using HotChocolate.Data.Athena;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;

namespace Athena.Gateway;

public class Query
{
    // where, order, skip, take and distinct come from the request.
    [UseAthenaArguments]
    [UseFiltering]
    [UseSorting]
    public IExecutable<AnimalLog> GetZooLogs(IResolverContext context)
        => context.AthenaQuery<AnimalLog>("zoo_db.analytics_logs");

    // Keyset pagination for deep paging.
    [UsePaging(IncludeTotalCount = true)]
    [UseFiltering]
    [UseSorting]
    public Task<Connection<AnimalLog>> GetZooLogConnection(IResolverContext context, CancellationToken cancellationToken)
        => context.AthenaQuery<AnimalLog>("zoo_db.analytics_logs").ToConnectionAsync(context, l => l.Id, cancellationToken);

    // groupBy, the aggregate functions, having and order come from the request.
    [UseAthenaAggregation<AnimalLog>]
    public Task<IReadOnlyList<AthenaAggregateRow>> GetZooLogsAggregate(
        IResolverContext context,
        CancellationToken cancellationToken)
        => context.AthenaAggregation<AnimalLog>("zoo_db.analytics_logs").ExecuteAsync(cancellationToken);
}
