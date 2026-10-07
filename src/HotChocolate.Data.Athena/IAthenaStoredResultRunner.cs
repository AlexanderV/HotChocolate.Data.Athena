namespace HotChocolate.Data.Athena;

/// <summary>
/// Runs a statement once and reads its rows from Athena page by page: Athena keeps the result of a query,
/// reading it again starts no query and scans nothing.
/// </summary>
public interface IAthenaStoredResultRunner
{
    /// <summary>
    /// Runs <paramref name="statement"/> to its end and leaves the rows in Athena.
    /// </summary>
    Task<AthenaQueryStatistics> StartAsync(AthenaStatement statement, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads rows of the query <paramref name="queryExecutionId"/>.
    /// </summary>
    /// <param name="queryExecutionId">The query whose result is read.</param>
    /// <param name="pageToken">
    /// <see cref="AthenaResultPage.NextToken"/> of the page before, or <c>null</c> to read from the first row.
    /// </param>
    /// <param name="maxRows">The number of rows to read, up to <see cref="AthenaResultPage.MaxRows"/>.</param>
    /// <param name="principal">
    /// The principal that reads, see <see cref="AthenaStatement.Principal"/>: the result is read with its client.
    /// </param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="GraphQLException">Athena does not have the result or does not accept the token.</exception>
    Task<AthenaResultPage> ReadAsync(
        string queryExecutionId,
        string? pageToken,
        int maxRows,
        string? principal = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// A part of the rows of a query, without the header row.
/// </summary>
/// <param name="Result">The rows that were read.</param>
/// <param name="NextToken">Continues after these rows, <c>null</c> when they were the last ones.</param>
public sealed record AthenaResultPage(AthenaResultSet Result, string? NextToken)
{
    /// <summary>
    /// The most rows one call reads: <c>GetQueryResults</c> returns up to 1000 rows, the header row included.
    /// </summary>
    public const int MaxRows = 999;
}
