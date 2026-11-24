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
    /// Creates a query that selects the mapped columns of <paramref name="table"/> the registered
    /// <see cref="IAthenaColumnAuthorizer"/> lets the current user read. The properties of the other columns
    /// keep their default values; <c>.Include(...)</c> reads one of them for the server itself.
    /// </summary>
    AthenaPrestoExecutable<T> Query<T>(AthenaTable table) where T : class, new();
}

internal sealed class AthenaQueryFactory(
    IAthenaQueryRunner runner,
    IOptions<AthenaOptions> options,
    IServiceProvider services,
    IEnumerable<IAthenaQueryInterceptor> interceptors,
    AthenaRequestScope? scope = null,
    IAthenaColumnAuthorizer? authorizer = null,
    IEnumerable<IAthenaColumnMasker>? maskers = null) : IAthenaQueryFactory
{
    public AthenaPrestoExecutable<T> Query<T>(AthenaTable table) where T : class, new()
    {
        var map = AthenaEntityMap.For<T>();
        var guard = new AthenaColumnGuard(authorizer, typeof(T), maskers);

        // The same rule as for a field whose resolver needs the entity: what the user may not read is left out.
        var columns = map.Columns.Where(c => guard.IsAllowed(c, AthenaColumnUsage.Select)).ToArray();

        // Outside of a resolver there is no field: the settings of the entity apply.
        var settings = AthenaSettings.Resolve(
            options.Value,
            typeof(T),
            fieldKey: null,
            fieldMember: null,
            user: AthenaUserLayer.For(services, typeof(T), fieldKey: null, operationHash: null));

        if (columns.Length == 0)
        {
            var refused = new GraphQLException(ErrorBuilder.New()
                .SetMessage($"None of the fields of `{typeof(T).Name}` may be read.")
                .SetCode(AthenaErrorCodes.ColumnForbidden)
                .Build());

            scope?.RecordRefusal(refused, settings.AuditDetail, origin: null, table.ToSql());
            throw refused;
        }

        return new(
            runner,
            settings,
            interceptors.Aggregate(
                (AthenaQueryDefinition.Create(table, map) with
                {
                    Columns = columns.Select(c => guard.Mask(c).SelectSql).ToArray(),
                    MaskedColumns = guard.Masked
                }).WithServerOrder(settings.DefaultOrder, settings.ForcedOrder, typeof(T)),
                (query, interceptor) => interceptor.Apply(typeof(T), query, services)),
            scope);
    }
}
