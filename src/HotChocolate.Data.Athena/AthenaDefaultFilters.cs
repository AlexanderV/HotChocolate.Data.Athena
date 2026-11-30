using System.Linq.Expressions;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena;

/// <summary>
/// A condition of the server for what the client says nothing about (GQL-13), see
/// <c>AddAthenaDefaultFilter</c>.
/// </summary>
internal interface IAthenaDefaultFilter
{
    AthenaQueryDefinition Apply(Type entityType, AthenaQueryDefinition query, IServiceProvider services);
}

internal sealed class AthenaDefaultFilter<T>(Func<IServiceProvider, Expression<Func<T, bool>>> predicate) : IAthenaDefaultFilter
{
    public AthenaQueryDefinition Apply(Type entityType, AthenaQueryDefinition query, IServiceProvider services)
        // The default of a base type holds for the types of its hierarchy over one table too (GQL-10).
        => entityType == typeof(T) || (AthenaHierarchy.For(entityType) is not null && typeof(T).IsAssignableFrom(entityType))
            ? query.WhereByDefault(predicate(services))
            : query;
}

internal static class AthenaDefaultFilters
{
    /// <summary>The registered defaults of the entity, unless the settings of the entity or the field turn them off.</summary>
    public static AthenaQueryDefinition Apply(IResolverContext context, Type entityType, AthenaQueryDefinition query, AthenaOptions options)
        => options.DefaultFilters
            ? context.Services.GetServices<IAthenaDefaultFilter>().Aggregate(query, (current, filter) => filter.Apply(entityType, current, context.Services))
            : query;

    /// <summary>The columns of the entity that <paramref name="predicate"/> reads.</summary>
    public static IReadOnlySet<string> ColumnsOf(LambdaExpression predicate, AthenaEntityMap map)
    {
        var reads = new Reads(predicate.Parameters[0], map);
        reads.Visit(predicate.Body);

        return reads.Columns;
    }

    private sealed class Reads(ParameterExpression row, AthenaEntityMap map) : ExpressionVisitor
    {
        public HashSet<string> Columns { get; } = new(StringComparer.OrdinalIgnoreCase);

        protected override Expression VisitMember(MemberExpression node)
        {
            var owner = node.Expression;

            while (owner is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.TypeAs } cast)
            {
                owner = cast.Operand;
            }

            if (owner == row && map.FindByMember(node.Member) is { } column)
            {
                Columns.Add(column.Name);
            }

            return base.VisitMember(node);
        }
    }
}
