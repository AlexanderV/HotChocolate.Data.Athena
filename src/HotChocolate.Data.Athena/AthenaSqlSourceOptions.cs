using Antlr4.Runtime.Tree;
using HotChocolate.Data.Athena.Antlr;

namespace HotChocolate.Data.Athena;

/// <summary>
/// What the generated SQL may read and call, see <see cref="AthenaOptions.SqlSources"/>. The SQL is built
/// by the library, but parts of it are written by the server: <c>[AthenaExpression]</c>,
/// <c>AthenaColumnMask.Sql(...)</c>, a filter visitor of its own. This is the last check before Athena.
/// </summary>
public sealed class AthenaSqlSourceOptions
{
    /// <summary>
    /// A statement may read only the table of its query and <see cref="AllowedTables"/>. On by default:
    /// a subquery to another table inside of an expression is refused.
    /// </summary>
    public bool RestrictTables { get; set; } = true;

    /// <summary>
    /// The tables a statement may read besides the table of its query, written like the table of a query:
    /// <c>zoo_db.species</c>. For expressions that look something up in another table.
    /// </summary>
    public IList<string> AllowedTables { get; } = [];

    /// <summary>
    /// The functions a statement may call besides <see cref="AthenaSqlSources.BuiltInFunctions"/>.
    /// <c>null</c>, the default, allows any function.
    /// </summary>
    public IList<string>? AllowedFunctions { get; set; }

    /// <summary>The functions no statement may call, whatever <see cref="AllowedFunctions"/> says.</summary>
    public IList<string> DeniedFunctions { get; } = [];
}

/// <summary>
/// Compares the sources of one statement with <see cref="AthenaSqlSourceOptions"/>.
/// </summary>
internal sealed class AthenaSqlSourcePolicy(string table, AthenaSqlSourceOptions options, IEnumerable<string>? related = null)
{
    /// <exception cref="GraphQLException">The statement reads or calls something it must not.</exception>
    public void Check(IParseTree statement)
    {
        var allowed = options.AllowedFunctions;

        if (!options.RestrictTables && allowed is null && options.DeniedFunctions.Count == 0)
        {
            return;
        }

        var sources = AthenaSqlSources.Read(statement);

        if (options.RestrictTables)
        {
            var tables = options.AllowedTables
                .Select(name => AthenaSqlSources.Normalize(AthenaTable.Parse(name)))
                // The tables a query of the server reads are in `related`, the query itself is no table.
                .Concat(table.StartsWith('(') ? [] : [AthenaSqlSources.Normalize(AthenaTable.Parse(table))])
                // The tables the filter by relations of the query reads: the library put them there itself.
                .Concat((related ?? []).Select(name => AthenaSqlSources.Normalize(AthenaTable.Parse(name))))
                .ToHashSet(StringComparer.Ordinal);

            if (sources.Tables.FirstOrDefault(name => !tables.Contains(name)) is { } foreign)
            {
                throw Invalid(
                    $"it reads the table `{foreign}`, which is neither the table of the query nor one of "
                    + $"{nameof(AthenaOptions.SqlSources)}.{nameof(AthenaSqlSourceOptions.AllowedTables)}.");
            }

            if (sources.TableFunctions.FirstOrDefault() is { } tableFunction)
            {
                throw Invalid($"it reads from the table function `{tableFunction}`.");
            }
        }

        if (sources.Functions.FirstOrDefault(name => options.DeniedFunctions.Contains(name, StringComparer.OrdinalIgnoreCase)) is { } denied)
        {
            throw Invalid($"it calls the function `{denied}`, which {nameof(AthenaSqlSourceOptions.DeniedFunctions)} forbids.");
        }

        if (allowed is not null
            && sources.Functions.FirstOrDefault(name
                => !AthenaSqlSources.BuiltInFunctions.Contains(name) && !allowed.Contains(name, StringComparer.OrdinalIgnoreCase)) is { } unknown)
        {
            throw Invalid($"it calls the function `{unknown}`, which is not one of {nameof(AthenaSqlSourceOptions.AllowedFunctions)}.");
        }
    }

    private static AthenaException Invalid(string reason)
        => AthenaException.Create(ErrorBuilder.New()
            .SetMessage($"The generated Presto SQL is not allowed: {reason}")
            .SetCode(AthenaErrorCodes.InvalidSql)
            .Build());
}
