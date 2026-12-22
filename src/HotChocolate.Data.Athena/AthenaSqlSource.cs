using System.Text;
using HotChocolate.Data.Athena.Antlr;
using HotChocolate.Data.Athena.Metadata;
using HotChocolate.Data.Athena.Sql;

namespace HotChocolate.Data.Athena;

/// <summary>
/// A <c>SELECT</c> that the server wrote, read as the table of a query (SRC-11): the columns it returns are the columns
/// of the entity, and everything the client asks for goes on top of it, <c>SELECT … FROM (the select) WHERE … ORDER BY … LIMIT</c>.
/// </summary>
internal static class AthenaSqlSource
{
    /// <summary>
    /// Puts <paramref name="values"/> into the places <c>{0}</c>, <c>{1}</c> of <paramref name="sql"/> as literals of their types,
    /// escaped: a value is never a part of the text of the query. With values, <c>{{</c> and <c>}}</c> are the braces themselves;
    /// without any the text is taken as it is.
    /// </summary>
    /// <exception cref="ArgumentException">A place has no value, or a value has no place.</exception>
    public static string Format(string sql, IReadOnlyList<object?> values)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);

        // Without values there is nothing to put in: the text is the query as it stands, braces included.
        if (values.Count == 0)
        {
            return sql;
        }

        var text = new StringBuilder(sql.Length);
        var used = new HashSet<int>();

        for (var i = 0; i < sql.Length; i++)
        {
            var c = sql[i];

            if ((c == '{' || c == '}') && i + 1 < sql.Length && sql[i + 1] == c)
            {
                text.Append(c);
                i++;
            }
            else if (c == '{')
            {
                var end = sql.IndexOf('}', i);

                if (end < 0 || !int.TryParse(sql.AsSpan(i + 1, end - i - 1), out var index) || index < 0)
                {
                    throw new ArgumentException($"The place at position {i} of the SQL is not `{{0}}`, `{{1}}`, …; write `{{{{` for a brace.", nameof(sql));
                }

                if (index >= values.Count)
                {
                    throw new ArgumentException($"The SQL has a place `{{{index}}}`, but only {values.Count} value(s) were given.", nameof(values));
                }

                used.Add(index);
                text.Append(PrestoSqlFormatter.FormatValue(values[index]));
                i = end;
            }
            else if (c == '}')
            {
                throw new ArgumentException($"A stray `}}` at position {i} of the SQL; write `}}}}` for a brace.", nameof(sql));
            }
            else
            {
                text.Append(c);
            }
        }

        if (Enumerable.Range(0, values.Count).FirstOrDefault(i => !used.Contains(i), -1) is var unused and >= 0)
        {
            throw new ArgumentException($"The value {{{unused}}} has no place in the SQL.", nameof(values));
        }

        return text.ToString();
    }

    /// <summary>
    /// The query as a source: it has to be a single query of its own, which then stands in parentheses where a table does.
    /// Returns the tables it reads, which the check of the sources lets the statement read.
    /// </summary>
    /// <exception cref="GraphQLException">The text is not a single valid query.</exception>
    public static (string Source, IReadOnlyList<string> Tables) Read(string sql)
    {
        // On its own, so that nothing in it can close the parenthesis it will stand in or comment it out.
        var sources = AthenaSqlSources.Read(sql);

        return ($"({sql.Trim().TrimEnd(';')})", [.. sources.Tables]);
    }

    /// <summary>The seed of a query over a source: the columns of the entity, the partitions the entity declares.</summary>
    public static AthenaQueryDefinition Seed(string sql, IReadOnlyList<object?> values, AthenaEntityMap map)
    {
        var (source, tables) = Read(Format(sql, values));

        return AthenaQueryDefinition.FromSource(source, map) with { RelatedTables = tables };
    }

    /// <summary>
    /// The seed of a query over the rows of several tables of one entity (SRC-20): the columns of the entity of each table, one
    /// <c>UNION ALL</c> after the other, as the source the client's query is put on top of. The columns are named, not
    /// <c>*</c>: the tables may keep them in another order.
    /// </summary>
    /// <exception cref="ArgumentException">No table, or a table twice (its rows would be read twice).</exception>
    /// <exception cref="InvalidOperationException">The entity has a column that is no column of the table.</exception>
    public static AthenaQueryDefinition SeedUnion(IReadOnlyList<AthenaTable> tables, AthenaEntityMap map)
    {
        ArgumentNullException.ThrowIfNull(tables);

        if (tables.Count == 0)
        {
            throw new ArgumentException("A union reads at least one table.", nameof(tables));
        }

        if (tables.Select(AthenaSqlSources.Normalize).Distinct(StringComparer.Ordinal).Count() != tables.Count)
        {
            throw new ArgumentException("A table is named twice: its rows would be read twice.", nameof(tables));
        }

        // One table is the table.
        if (tables.Count == 1)
        {
            return AthenaQueryDefinition.Create(tables[0], map);
        }

        if (map.Unnest is not null)
        {
            throw new InvalidOperationException($"`{map.Type.Name}` unnests an array: the tables of a union give the columns of the entity as they are.");
        }

        if (map.RowColumns.FirstOrDefault(c => c.Expression is not null) is { } computed)
        {
            throw new InvalidOperationException(
                $"`{map.Type.Name}.{computed.Property.Name}` is computed, not a column of the tables: the tables of a union give the columns of the entity as they are.");
        }

        var columns = string.Join(", ", map.RowColumns.Select(c => c.Alias));

        return Seed(string.Join(" UNION ALL ", tables.Select(table => $"SELECT {columns} FROM {table.ToSql()}")), [], map);
    }
}
