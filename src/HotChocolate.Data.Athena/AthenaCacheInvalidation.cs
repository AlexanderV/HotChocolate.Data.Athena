using System.Security.Claims;
using HotChocolate.Resolvers;
using HotChocolate.Types;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Drops what the cache of the gateway holds (PERF-11): the results of one table when its data changed (a load finished, a partition
/// was added) or everything. The results in the memory of this instance are dropped at once; the shared layers
/// (<see cref="IAthenaResultStore"/>, <see cref="IAthenaExecutionIndex"/>) get a mark, <see cref="IAthenaInvalidationMarks"/>, and what they
/// stored before it is no longer read. Other instances keep what they hold in memory until it expires, or until they are asked the same.
/// </summary>
public interface IAthenaCacheInvalidator
{
    /// <summary>
    /// Drops the results of the statements that read <paramref name="table"/>: the name as the statements write it or a shorter one
    /// (<c>orders</c> stands for <c>sales.orders</c> too, <c>sales.orders</c> for <c>awsdatacatalog.sales.orders</c>; not the other way
    /// round), without quotes or with them, in any case. A result that cannot change (<see cref="AthenaStatement.Immutable"/>)
    /// stays: it is a snapshot that was named. A statement that does not know its tables is dropped.
    /// </summary>
    /// <exception cref="ArgumentException">The name is empty.</exception>
    Task<AthenaCacheInvalidation> InvalidateTableAsync(string table, CancellationToken cancellationToken = default);

    /// <summary>Drops the results of every statement, the ones that cannot change too.</summary>
    Task<AthenaCacheInvalidation> ClearAsync(CancellationToken cancellationToken = default);
}

/// <summary>What an invalidation did.</summary>
/// <param name="Entries">The results that were dropped from the memory of this instance.</param>
/// <param name="Shared">A mark was written for the shared layers; <c>false</c> when there are none.</param>
public sealed record AthenaCacheInvalidation(int Entries, bool Shared);

/// <summary>Who asks to invalidate the cache with GraphQL, see <c>AddAthenaCacheAdmin</c>.</summary>
/// <param name="Services">The services of the request.</param>
/// <param name="User">The user of the request, <c>null</c> when there is none.</param>
/// <param name="Principal">The principal of the request (<see cref="IAthenaPrincipalProvider"/>).</param>
/// <param name="Table">The table to invalidate; <c>null</c> when the whole cache is to be cleared.</param>
public sealed record AthenaCacheAdminRequest(IServiceProvider Services, ClaimsPrincipal? User, string? Principal, string? Table);

internal sealed record AthenaCacheAdminPolicy(Func<AthenaCacheAdminRequest, bool> Allow);

/// <summary>
/// The mutations <c>invalidateAthenaTable(table: "sales.orders")</c> and <c>clearAthenaCache</c>, added by <c>AddAthenaCacheAdmin</c>.
/// </summary>
[ExtendObjectType(OperationTypeNames.Mutation)]
internal sealed class AthenaCacheMutations
{
    /// <summary>Drops the results of the table from the cache of the gateway.</summary>
    public async Task<AthenaCacheInvalidation> InvalidateAthenaTableAsync(
        string table,
        IResolverContext context,
        [Service] IAthenaCacheInvalidator invalidator,
        [Service] AthenaCacheAdminPolicy policy,
        CancellationToken cancellationToken)
    {
        Allow(context, policy, table);

        try
        {
            return await invalidator.InvalidateTableAsync(table, cancellationToken);
        }
        catch (ArgumentException)
        {
            throw AthenaException.Create(ErrorBuilder.New().SetMessage("The name of the table is empty or has an empty part.").SetCode(AthenaErrorCodes.InvalidValue).Build());
        }
    }

    /// <summary>Drops everything the cache of the gateway holds.</summary>
    public async Task<AthenaCacheInvalidation> ClearAthenaCacheAsync(
        IResolverContext context,
        [Service] IAthenaCacheInvalidator invalidator,
        [Service] AthenaCacheAdminPolicy policy,
        CancellationToken cancellationToken)
    {
        Allow(context, policy, null);

        return await invalidator.ClearAsync(cancellationToken);
    }

    // Nobody may invalidate the cache of the gateway unless the server says so for this very request.
    private static void Allow(IResolverContext context, AthenaCacheAdminPolicy policy, string? table)
    {
        var user = context.ContextData.TryGetValue("ClaimsPrincipal", out var value) ? value as ClaimsPrincipal : null;
        var principal = context.Services.GetService(typeof(IAthenaPrincipalProvider)) is IAthenaPrincipalProvider provider ? provider.GetPrincipal() : null;

        if (!policy.Allow(new AthenaCacheAdminRequest(context.Services, user, principal, table)))
        {
            throw AthenaException.Create(ErrorBuilder.New()
                .SetMessage("The cache of the gateway may not be invalidated by this request.")
                .SetCode(AthenaErrorCodes.Forbidden)
                .Build());
        }
    }
}
