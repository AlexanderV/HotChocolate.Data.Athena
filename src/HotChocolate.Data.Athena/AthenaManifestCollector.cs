namespace HotChocolate.Data.Athena;

/// <summary>What the manifest keeps of one statement of an operation (SEC-16).</summary>
/// <param name="Path">The path of the field that made the statement, <c>null</c> for a statement of a factory (<see cref="IAthenaQueryFactory"/>).</param>
/// <param name="Sql">The SQL as the access of the request shows it: with the values, or with every value replaced by <c>?</c>.</param>
/// <param name="Parameters">The execution parameters; only when the manifest shows values.</param>
/// <param name="WorkGroup">The workgroup the statement would run in, <c>null</c> for the default one.</param>
/// <param name="Tables">The tables the statement reads.</param>
/// <param name="PartitionColumns">The partition columns of the table the query reads, as declared.</param>
/// <param name="RestrictedPartitionColumns">The partition columns the filter of the query narrows.</param>
/// <param name="FullScan">The query was allowed to scan every partition (<c>fullScan</c>, GQL-26).</param>
/// <param name="EstimatedScanBytes">The bytes the statement is expected to scan, from what the developer declared about the partitions; <c>null</c> when nothing is declared.</param>
internal sealed record AthenaManifestStatementRecord(
    string? Path,
    string Sql,
    IReadOnlyList<string> Parameters,
    string? WorkGroup,
    IReadOnlyList<string> Tables,
    IReadOnlyList<string> PartitionColumns,
    IReadOnlyList<string> RestrictedPartitionColumns,
    bool FullScan,
    long? EstimatedScanBytes);

/// <summary>
/// Collects the statements of one request that makes the manifest of an operation (SEC-16). It travels in the global state of the
/// request, which a client cannot write: the statements are kept instead of being sent.
/// </summary>
internal sealed class AthenaManifestCollector(bool values)
{
    private readonly object _sync = new();
    private readonly List<AthenaManifestStatementRecord> _statements = [];
    private AthenaRequestScope? _scope;

    /// <summary>The statements show the values of filters, row filters and masks, and the execution parameters.</summary>
    public bool Values { get; } = values;

    /// <summary>The scope of the request, which knows the budget of the operation.</summary>
    public AthenaRequestScope? Scope
    {
        get
        {
            lock (_sync)
            {
                return _scope;
            }
        }
    }

    public void Attach(AthenaRequestScope scope)
    {
        lock (_sync)
        {
            _scope ??= scope;
        }
    }

    public void Add(AthenaManifestStatementRecord statement)
    {
        lock (_sync)
        {
            _statements.Add(statement);
        }
    }

    public IReadOnlyList<AthenaManifestStatementRecord> Statements
    {
        get
        {
            lock (_sync)
            {
                return [.. _statements];
            }
        }
    }
}
