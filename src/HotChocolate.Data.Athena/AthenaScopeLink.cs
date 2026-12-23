using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena;

/// <summary>
/// The <see cref="AthenaRequestScope"/> of the GraphQL request for the services of a field. Hot Chocolate gives a field of the
/// query type a service scope of its own, and what is created there - the factory, the jobs, the partitions - would count the
/// queries and the scanned bytes of a request of its own, past the limits of the request.
/// </summary>
internal sealed class AthenaScopeLink(IServiceProvider services)
{
    private AthenaRequestScope? _request;

    /// <summary>The scope of the request, or that of these services outside of a GraphQL field.</summary>
    public AthenaRequestScope Scope => _request ?? services.GetRequiredService<AthenaRequestScope>();

    public void Join(AthenaRequestScope request) => _request = request;
}

/// <summary>Tells the services of a field which request they belong to.</summary>
internal sealed class AthenaScopeInitializer : IServiceScopeInitializer
{
    public void Initialize(IMiddlewareContext context, IServiceProvider requestScope, IServiceProvider resolverScope)
    {
        if (resolverScope.GetService<AthenaScopeLink>() is { } link && requestScope.GetService<AthenaRequestScope>() is { } request)
        {
            link.Join(request);
            request.ReadWarmup(context.ContextData);
            request.ReadManifest(context.ContextData);
        }
    }
}
