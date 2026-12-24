using HotChocolate.Data.Athena.Sql;
using HotChocolate.Resolvers;

namespace HotChocolate.Data.Athena;

/// <summary>
/// A query at the second stage of the interceptors, <see cref="IAthenaQueryInterceptor.ApplyFinal"/>: after the
/// arguments of the client are applied, with what the server needs to decide about it.
/// </summary>
public sealed class AthenaFinalQuery
{
    internal AthenaFinalQuery(Type entityType, AthenaQueryDefinition query, IResolverContext context, string? principal)
    {
        EntityType = entityType;
        Query = query;
        Context = context;
        Principal = principal;
        Field = $"{context.Selection.DeclaringType.Name}.{context.Selection.Field.Name}";
    }

    /// <summary>The entity whose table is read; for an aggregation, the entity the rows come from.</summary>
    public Type EntityType { get; }

    /// <summary>
    /// The query: the columns, predicates, sorting, <c>Skip</c> / <c>Take</c>, <c>TimeTravel</c>, <c>Sample</c>
    /// and <c>IsDistinct</c> the client's arguments led to, with the row filters of the first stage. Return a changed
    /// copy (<c>Query with { Take = 50 }</c>, <c>Query.WhereEquals(…)</c>) to change it.
    /// </summary>
    public AthenaQueryDefinition Query { get; }

    /// <summary>
    /// The field being resolved: for a relation, the field of the relation. Valid while the interceptor runs,
    /// the context is reused for other requests afterwards.
    /// </summary>
    public IResolverContext Context { get; }

    /// <summary>The GraphQL coordinates of the field: <c>Query.orders</c>.</summary>
    public string Field { get; }

    /// <summary>The services of the field, the user among them (<c>IHttpContextAccessor</c>, the scoped services of the request).</summary>
    public IServiceProvider Services => Context.Services;

    /// <summary>The tenant or user the request runs for (<see cref="IAthenaPrincipalProvider"/>); <c>null</c> for nobody in particular.</summary>
    public string? Principal { get; }

    /// <summary>
    /// The error that refuses the query, with the code <c>ATHENA_QUERY_REFUSED</c>: <c>throw final.Refuse("…")</c>.
    /// The client gets the message, so it must not name anything the client may not know.
    /// </summary>
    public AthenaException Refuse(string message)
        => AthenaException.Create(ErrorBuilder.New().SetMessage(message).SetCode(AthenaErrorCodes.QueryRefused).Build());
}

internal sealed class AthenaFinalQueryInterceptor(Func<AthenaFinalQuery, AthenaQueryDefinition> review) : IAthenaQueryInterceptor
{
    public AthenaQueryDefinition Apply(Type entityType, AthenaQueryDefinition query, IServiceProvider services) => query;

    public AthenaQueryDefinition ApplyFinal(AthenaFinalQuery final) => review(final);
}
