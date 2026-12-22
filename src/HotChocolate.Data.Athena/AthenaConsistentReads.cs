using HotChocolate.Data.Athena.Sql;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Reads the Iceberg tables of one GraphQL request as they were at one moment (SRC-17): the parents and the related rows,
/// the page and its count, the subqueries of a filter by a relation and the joins all say <c>FOR TIMESTAMP AS OF</c> with the
/// same moment, so a write during the request is seen by none of them.
/// </summary>
internal static class AthenaConsistentReads
{
    /// <summary>
    /// The moment the tables of an entity with <paramref name="options"/> are read at, <c>null</c> when the entity does not read
    /// consistently or there is no request to share a moment.
    /// </summary>
    /// <exception cref="GraphQLException">The moment the client named is outside of the policy of the entity.</exception>
    public static DateTimeOffset? Moment(IResolverContext context, AthenaOptions options)
    {
        if (!options.ConsistentRead || context.RequestServices.GetService<AthenaRequestScope>() is not { } scope)
        {
            return null;
        }

        scope.ReadLimits(context);

        var moment = scope.SnapshotAt(out var pinned);

        // A moment of the client is an `asOf` like the argument of a field is: the entity decides how far back it may go.
        if (pinned)
        {
            AthenaClientArguments.CheckMoment(options.Arguments, moment, (context.Services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow());
        }

        return moment;
    }

    /// <summary>The query reads its table at the moment of the request; one that names a moment of its own keeps it.</summary>
    public static AthenaQueryDefinition Pin(IResolverContext context, AthenaOptions options, AthenaQueryDefinition query)
        => query.TimeTravel is null && !query.IsDerived && Moment(context, options) is { } moment
            ? query with { TimeTravel = AthenaQueryDefinition.TimeTravelAt(moment), IsRequestMoment = true }
            : query;

    /// <summary>The clause after the table of a subquery, with its space; empty when the table is not read consistently.</summary>
    public static string Clause(IResolverContext context, AthenaOptions options)
        => Moment(context, options) is { } moment ? $" {AthenaQueryDefinition.TimeTravelAt(moment)}" : string.Empty;
}
