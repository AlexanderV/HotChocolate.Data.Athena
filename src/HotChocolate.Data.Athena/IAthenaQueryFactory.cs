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
    AthenaPrestoExecutable<T> Query<T>(AthenaTable table) where T : class;

    /// <summary>
    /// Creates a query over <paramref name="sql"/>, a <c>SELECT</c> that the server wrote (SRC-11): its columns are the
    /// columns of <typeparamref name="T"/>. The places <c>{0}</c>, <c>{1}</c> take <paramref name="parameters"/> as escaped
    /// literals. Everything else is as in <see cref="Query{T}"/>.
    /// </summary>
    /// <exception cref="GraphQLException">The text is not a single query.</exception>
    /// <exception cref="ArgumentException">The places and the values do not match.</exception>
    AthenaPrestoExecutable<T> Sql<T>(string sql, params object?[] parameters) where T : class;

    /// <summary>
    /// Creates a query over the rows of several tables that hold one entity, <c>UNION ALL</c> of their columns (SRC-20).
    /// Everything else is as in <see cref="Query{T}"/>.
    /// </summary>
    /// <exception cref="ArgumentException">No table, or a table twice.</exception>
    /// <exception cref="InvalidOperationException">The entity has a computed column.</exception>
    AthenaPrestoExecutable<T> Union<T>(IReadOnlyList<AthenaTable> tables) where T : class;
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
    public AthenaPrestoExecutable<T> Query<T>(AthenaTable table) where T : class
        => Create<T>(AthenaQueryDefinition.Create(table, AthenaEntityMap.For<T>()), table.ToSql());

    public AthenaPrestoExecutable<T> Sql<T>(string sql, params object?[] parameters) where T : class
    {
        var seed = AthenaSqlSource.Seed(sql, parameters, AthenaEntityMap.For<T>());

        return Create<T>(seed, seed.RelatedTables.FirstOrDefault() ?? seed.Table);
    }

    public AthenaPrestoExecutable<T> Union<T>(IReadOnlyList<AthenaTable> tables) where T : class
    {
        var seed = AthenaSqlSource.SeedUnion(tables, AthenaEntityMap.For<T>());

        return Create<T>(seed, tables[0].ToSql());
    }

    private AthenaPrestoExecutable<T> Create<T>(AthenaQueryDefinition seed, string table) where T : class
    {
        var map = AthenaEntityMap.For<T>();
        var guard = new AthenaColumnGuard(authorizer, typeof(T), maskers);

        // The same rule as for a field whose resolver needs the entity: what the user may not read is left out.
        var columns = map.RowColumns.Where(c => guard.IsAllowed(c, AthenaColumnUsage.Select)).ToArray();

        // The type of a row of a hierarchy is told by the discriminator, whatever the user may select (GQL-10).
        if (map.Hierarchy is { IsPolymorphic: true } && columns.All(c => c.Name != map.Discriminator!.Name))
        {
            columns = [.. columns, map.Discriminator!];
        }

        // Outside of a resolver there is no field: the settings of the entity apply.
        var settings = AthenaSettings.Resolve(
            options.Value,
            typeof(T),
            fieldKey: null,
            fieldMember: null,
            user: AthenaUserLayer.For(services, typeof(T), fieldKey: null, operationHash: null));

        try
        {
            guard.DemandDiscriminator(map);
        }
        catch (GraphQLException refused)
        {
            scope?.RecordRefusal(refused, settings.AuditDetail, origin: null, table);
            throw;
        }

        if (columns.Length == 0)
        {
            var refused = AthenaException.Create(ErrorBuilder.New()
                .SetMessage($"None of the fields of `{typeof(T).Name}` may be read.")
                .SetCode(AthenaErrorCodes.ColumnForbidden)
                .Build());

            scope?.RecordRefusal(refused, settings.AuditDetail, origin: null, table);
            throw refused;
        }

        return new(
            runner,
            settings,
            interceptors.Aggregate(
                (seed with
                {
                    Columns = columns.Select(c => guard.Mask(c).SelectSql).ToArray(),
                    MaskedColumns = guard.Masked
                }).WithServerOrder(settings.DefaultOrder, settings.ForcedOrder, typeof(T)),
                (query, interceptor) => interceptor.Apply(typeof(T), query, services)),
            scope,
            origin: null,
            guard);
    }
}
