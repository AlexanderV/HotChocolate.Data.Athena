using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Creates queries outside of a field resolver, e.g. in a DataLoader.
/// </summary>
public interface IAthenaQueryFactory
{
    /// <summary>
    /// Creates a query that selects all mapped columns of <paramref name="tableName"/>.
    /// </summary>
    AthenaPrestoExecutable<T> Query<T>(string tableName) where T : class, new();
}

internal sealed class AthenaQueryFactory(
    IAthenaQueryRunner runner,
    IOptions<AthenaOptions> options,
    IServiceProvider services,
    IEnumerable<IAthenaQueryInterceptor> interceptors,
    AthenaRequestScope? scope = null) : IAthenaQueryFactory
{
    public AthenaPrestoExecutable<T> Query<T>(string tableName) where T : class, new()
        => new(
            runner,
            options.Value,
            interceptors.Aggregate(
                AthenaQueryDefinition.Create(tableName, AthenaEntityMap.For<T>()),
                (query, interceptor) => interceptor.Apply(typeof(T), query, services)),
            scope);
}
