using System.Collections.Immutable;
using System.Linq.Expressions;
using System.Reflection;
using GreenDonut.Data;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;

namespace HotChocolate.Data.Athena;

// HC-05: QueryContext<T>, PagingArguments and Page<T> of GreenDonut.Data.
public sealed partial class AthenaPrestoExecutable<T>
{
    /// <summary>
    /// Applies what Hot Chocolate knows of the field that asked for the rows (<c>GreenDonut.Data</c>): the columns of its
    /// selection set, the condition of its <c>where</c> and the order of its <c>order</c>. It is how a DataLoader reads the rows
    /// the way its field wants them: <c>loader.With(queryContext)</c> hands the context over, and the fetch applies it with
    /// <c>query.With(context.GetQueryContext())</c>.
    /// <list type="bullet">
    /// <item>The selector narrows the columns to those of its properties; columns the user may not read are not added,
    /// and what the server reads for itself (the discriminator of a hierarchy) stays. <see cref="Include{TValue}"/> adds what
    /// the loader needs, such as the key it groups the rows by. A selector that does not name properties (<c>x =&gt; x</c>)
    /// leaves the columns as they are.</item>
    /// <item>The predicate is a condition of the client: the user must be allowed to filter by its columns, a masked column
    /// is compared as the user sees it, and the limits of <see cref="AthenaOptions.FilterLimits"/> apply. It has the
    /// translations of <see cref="Where(Expression{Func{T, bool}})"/>, so a condition on a related table has none.</item>
    /// <item>The sorting replaces the order the client gave; the user must be allowed to sort by its columns. Without
    /// sorting the order stays, and so do the order of the server and the key of the pages.</item>
    /// </list>
    /// </summary>
    /// <param name="context">The context; <c>null</c> and an empty one change nothing.</param>
    /// <exception cref="GraphQLException">The user may not use a column, or the condition is over the limits.</exception>
    /// <exception cref="NotSupportedException">A part of the condition has no translation into SQL.</exception>
    public AthenaPrestoExecutable<T> With(QueryContext<T>? context)
    {
        if (context is null)
        {
            return this;
        }

        var map = AthenaEntityMap.For<T>();
        var query = _query;

        if (context.Selector is { } selector)
        {
            query = Narrow(query, map, selector);
        }

        if (context.Predicate is { } predicate)
        {
            query = FilterBy(query, map, predicate);
        }

        if (context.Sorting is { Operations.Length: > 0 } sorting)
        {
            query = SortBy(query, map, sorting);
        }

        return With(query);
    }

    /// <summary>
    /// Reads the page that <paramref name="arguments"/> ask for, with keyset pagination, as a <see cref="Page{T}"/>: what a
    /// field with <c>[UsePaging]</c> and a DataLoader of pages work with. The rows are ordered as the query says and then by the
    /// key of the entity (the properties with <see cref="AthenaKeyAttribute"/>, or <c>Id</c>). A cursor is the one of
    /// <see cref="ToConnectionAsync(int?, string?, int?, string?, bool, bool, CancellationToken)"/>: it is valid for the order
    /// and the condition it was made for, and is signed when <see cref="AthenaOptions.CursorSigningKey"/> is set.
    /// </summary>
    /// <remarks>
    /// <see cref="PagingArguments.IncludeTotalCount"/> reads the total count; a count capped by
    /// <see cref="AthenaOptions.MaxTotalCount"/> is the cap, and a page cannot say so. Where NULL goes is the place of the order
    /// (<c>nullsFirst</c>), not <see cref="PagingArguments.NullOrdering"/>.
    /// </remarks>
    /// <exception cref="NotSupportedException"><see cref="PagingArguments.EnableRelativeCursors"/> is set: the pages follow a key, not a number.</exception>
    /// <exception cref="InvalidOperationException">The entity has no key.</exception>
    public async Task<Page<T>> ToPageAsync(PagingArguments arguments, CancellationToken cancellationToken = default)
    {
        if (arguments.EnableRelativeCursors)
        {
            throw new NotSupportedException(
                "Relative cursors need the number of a page; the pages of Athena follow the key of the last row. "
                + "Leave EnableRelativeCursors off.");
        }

        var connection = await ReadConnectionAsync(
            EntityKeys,
            arguments.First,
            arguments.After,
            arguments.Last,
            arguments.Before,
            includeItems: true,
            includeTotalCount: arguments.IncludeTotalCount,
            deferred: false,
            cancellationToken);

        var edges = connection.Edges ?? [];
        var cursors = new Dictionary<T, string>(ReferenceEqualityComparer.Instance);

        foreach (var edge in edges)
        {
            cursors[edge.Node] = edge.Cursor;
        }

        return Page<T>.Create(
            [.. edges.Select(edge => edge.Node)],
            connection.Info.HasNextPage,
            connection.Info.HasPreviousPage,
            item => cursors[item],
            arguments.IncludeTotalCount ? connection.TotalCount : null);
    }

    // The columns the selector reads. What the query reads and is not a column of the entity (a slice of an array, a computed
    // value) stays: the selector cannot ask for less than it. A column the user may not read is not in the query to begin with.
    private AthenaQueryDefinition Narrow(AthenaQueryDefinition query, AthenaEntityMap map, Expression<Func<T, T>> selector)
    {
        // `x => new T { A = x.A }` names its properties, `x => new T()` none; `x => x` is the whole row.
        IReadOnlyList<MemberBinding>? bindings = selector.Body switch
        {
            MemberInitExpression init => init.Bindings,
            NewExpression => Array.Empty<MemberBinding>(),
            _ => null
        };

        if (bindings is null)
        {
            return query;
        }

        var wanted = bindings
            .OfType<MemberAssignment>()
            .Select(binding => map.FindByMember(binding.Member))
            .OfType<AthenaColumn>()
            .Select(column => column.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // The type of each row is told by the discriminator, whatever the selector says.
        if (map.Hierarchy is { IsPolymorphic: true } && map.Discriminator is { } discriminator)
        {
            wanted.Add(discriminator.Name);
        }

        var dropped = map.RowColumns
            .Where(column => !wanted.Contains(column.Name))
            .Select(column => (query.MaskedColumns.GetValueOrDefault(column.Name) ?? column).SelectSql)
            .ToHashSet(StringComparer.Ordinal);

        var columns = query.Columns.Where(column => !dropped.Contains(column)).ToArray();

        // A row has at least one column, as when only __typename is selected: the first one the user may read.
        return query with { Columns = columns.Length == 0 ? query.Columns.Take(1).ToArray() : columns };
    }

    private AthenaQueryDefinition FilterBy(AthenaQueryDefinition query, AthenaEntityMap map, Expression<Func<T, bool>> predicate)
    {
        AthenaExpressionLimits.Check(predicate, _options.FilterLimits);

        var mentioned = new HashSet<string>(query.ClientFilterColumns, StringComparer.OrdinalIgnoreCase);

        var filtered = AthenaPredicateTranslator.Apply(
            query,
            predicate,
            map,
            column =>
            {
                _guard?.Demand(column, AthenaColumnUsage.Filter);
                mentioned.Add(column.Name);

                return _guard?.Mask(column) ?? query.MaskedColumns.GetValueOrDefault(column.Name) ?? column;
            });

        // The default conditions of the server (GQL-13) yield to a column the client filters by.
        return filtered with { ClientFilterColumns = mentioned };
    }

    private AthenaQueryDefinition SortBy(AthenaQueryDefinition query, AthenaEntityMap map, SortDefinition<T> sorting)
    {
        var items = new List<AthenaSortItem>();

        foreach (var operation in sorting.Operations)
        {
            var body = operation.KeySelector.Body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert
                ? convert.Operand
                : operation.KeySelector.Body;

            // x => x.Address.City: a field of a row (MIX-01) is the chain of properties down to the parameter.
            var members = new List<MemberInfo>();
            var expression = body;

            while (expression is MemberExpression chain)
            {
                members.Insert(0, chain.Member);
                expression = chain.Expression;
            }

            var column = members.Count > 0 && expression == operation.KeySelector.Parameters[0]
                ? map.FindByMember(members[0])
                : null;

            if (column is null)
            {
                throw new NotSupportedException($"`{operation.KeySelector}` sorts by something that is not a mapped property of `{typeof(T).Name}`.");
            }

            _guard?.Demand(column, AthenaColumnUsage.Sort);

            items.Add(members.Count == 1
                ? query.ServerSortItem(_guard?.Mask(column) ?? column, descending: !operation.Ascending)
                : AthenaNestedSort.Item(
                    column,
                    _guard?.Mask(column) ?? column,
                    members.Skip(1).ToArray(),
                    members.Select(member => member.Name).ToArray(),
                    descending: !operation.Ascending,
                    nullsFirst: false));
        }

        return query with { OrderBy = items };
    }
}
