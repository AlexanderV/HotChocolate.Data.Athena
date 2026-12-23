using System.Globalization;
using System.Text.RegularExpressions;

namespace HotChocolate.Data.Athena.Testing;

/// <summary>
/// A runner for tests that need no AWS: it writes down every statement the gateway sends (<see cref="Statements"/>), answers with the
/// results the test prepared (<see cref="When(string)"/>, <see cref="Returns(AthenaResultSet)"/>) and can fail the way the real runner fails
/// (<see cref="AthenaFailures"/>) once, a number of times or always, and take its time. Put it in the place of the real runner with
/// <c>services.AddFakeAthena(fake)</c>.
/// </summary>
/// <remarks>
/// <para>
/// A statement is answered by the newest rule that matches it and still has a step to give; when none does, by <see cref="Default"/>; when
/// that gives nothing either, by an empty result, or, if <see cref="Strict"/> is on, by an <see cref="InvalidOperationException"/> that lists
/// the statements. The fake does not parse or validate the SQL.
/// </para>
/// <para>
/// It implements <see cref="IAthenaStoredResultRunner"/> and <see cref="IAthenaJobRunner"/> too, so that streams, stored results and
/// background queries work: the query is answered at once, its result is kept, and <see cref="IAthenaStoredResultRunner.ReadAsync"/> gives it
/// in pages. History, partition metadata and the cache are not simulated: the library says so when the application asks for them.
/// </para>
/// </remarks>
public sealed class FakeAthenaRunner : IAthenaQueryRunner, IAthenaStoredResultRunner, IAthenaJobRunner
{
    private readonly TimeProvider _time;
    private readonly object _sync = new();
    private readonly List<FakeAthenaRule> _rules = [];
    private readonly Dictionary<string, Stored> _stored = [];
    private int _queries;

    /// <param name="timeProvider">
    /// The clock of the delays of the rules (<see cref="FakeAthenaRule.Returns(AthenaResultSet, int?, TimeSpan?)"/>); the system clock when
    /// <c>null</c>. A test that must not wait passes a clock it moves itself.
    /// </param>
    public FakeAthenaRunner(TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>The statements the fake was given, in the order they arrived, with what became of each.</summary>
    public RecordedAthenaStatements Statements { get; } = new();

    /// <summary>
    /// The rule asked last, for the statements no other rule answers. Without steps it gives nothing: see <see cref="Strict"/>.
    /// <see cref="Returns(AthenaResultSet)"/> sets its result.
    /// </summary>
    public FakeAthenaRule Default { get; } = new(_ => true);

    /// <summary>
    /// A statement that no rule answers fails with an <see cref="InvalidOperationException"/> instead of getting an empty result: a test
    /// that forgot to prepare rows learns it from the message, which names the statement. Off by default.
    /// </summary>
    public bool Strict { get; set; }

    /// <summary>
    /// Gives a result that came without statistics the statistics of a query (an id like <c>fake-query-1</c>, nothing scanned), as every
    /// result of the real runner has. On by default.
    /// </summary>
    public bool GenerateStatistics { get; set; } = true;

    /// <summary>
    /// The state the queries started in the background (<see cref="IAthenaJobRunner.BeginAsync"/>) are in when they are asked about:
    /// finished by default. A query that is queued or running can be cancelled.
    /// </summary>
    public AthenaJobStatus JobStatus { get; set; } = AthenaJobStatus.Succeeded;

    /// <summary>A rule for the statements <paramref name="match"/> says yes to.</summary>
    public FakeAthenaRule When(Func<AthenaStatement, bool> match)
    {
        ArgumentNullException.ThrowIfNull(match);

        var rule = new FakeAthenaRule(match);

        lock (_sync)
        {
            _rules.Add(rule);
        }

        return rule;
    }

    /// <summary>
    /// A rule for the statements whose text holds <paramref name="sqlFragment"/>, whatever the spaces and the case: a table
    /// (<c>FROM "zoo_db"."animals"</c>), a clause (<c>WHERE "age" &gt; 3</c>).
    /// </summary>
    public FakeAthenaRule When(string sqlFragment)
    {
        ArgumentNullException.ThrowIfNull(sqlFragment);

        return When(statement => AthenaSqlText.Contains(statement.Sql, sqlFragment));
    }

    /// <summary>A rule for the statements whose text the regular expression finds something in.</summary>
    public FakeAthenaRule When(Regex pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);

        return When(statement => pattern.IsMatch(statement.Sql));
    }

    /// <summary>A rule for every statement: newer than the rules before it, so it comes first, until its steps are used up.</summary>
    public FakeAthenaRule WhenAny() => When(_ => true);

    /// <summary>Makes <paramref name="result"/> the answer to the statements no rule answers; a result set before is replaced.</summary>
    public FakeAthenaRunner Returns(AthenaResultSet result)
    {
        Default.Reset().Returns(result);

        return this;
    }

    /// <summary>Makes a result of the entities (<see cref="AthenaResults.From{T}"/>) the answer to the statements no rule answers.</summary>
    public FakeAthenaRunner Returns<T>(IEnumerable<T> rows)
        where T : class
        => Returns(AthenaResults.From(rows));

    /// <inheritdoc />
    public Task<AthenaResultSet> ExecuteAsync(AthenaStatement statement, CancellationToken cancellationToken = default)
        => RunAsync(statement, FakeAthenaCallKind.Execute, cancellationToken);

    /// <inheritdoc />
    async Task<AthenaQueryStatistics> IAthenaStoredResultRunner.StartAsync(AthenaStatement statement, CancellationToken cancellationToken)
        => (await RunAsync(statement, FakeAthenaCallKind.Start, cancellationToken)).Statistics!;

    /// <inheritdoc />
    Task<AthenaResultPage> IAthenaStoredResultRunner.ReadAsync(
        string queryExecutionId,
        string? pageToken,
        int maxRows,
        string? principal,
        CancellationToken cancellationToken)
    {
        if (maxRows is < 1 or > AthenaResultPage.MaxRows)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRows), $"A call reads 1 to {AthenaResultPage.MaxRows} rows.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        var result = Find(queryExecutionId).Result;
        var offset = 0;

        if (pageToken is not null && !(pageToken.StartsWith(TokenPrefix, StringComparison.Ordinal)
            && int.TryParse(pageToken.AsSpan(TokenPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out offset)
            && offset <= result.Rows.Count))
        {
            throw AthenaFailures.RequestFailed("InvalidRequestException", "The token is not one this fake gave.");
        }

        var rows = result.Rows.Skip(offset).Take(maxRows).ToArray();
        var next = offset + rows.Length;

        return Task.FromResult(new AthenaResultPage(
            new AthenaResultSet(result.Columns, rows),
            next < result.Rows.Count ? TokenPrefix + next.ToString(CultureInfo.InvariantCulture) : null));
    }

    /// <inheritdoc />
    async Task<string> IAthenaJobRunner.BeginAsync(AthenaStatement statement, CancellationToken cancellationToken)
        => (await RunAsync(statement, FakeAthenaCallKind.Begin, cancellationToken)).Statistics!.QueryExecutionId;

    /// <inheritdoc />
    Task<AthenaJobState> IAthenaJobRunner.GetStateAsync(string queryExecutionId, string? principal, CancellationToken cancellationToken)
        => Task.FromResult(StateOf(queryExecutionId, Find(queryExecutionId)));

    /// <inheritdoc />
    Task<AthenaJobState> IAthenaJobRunner.CancelAsync(string queryExecutionId, string? principal, CancellationToken cancellationToken)
    {
        var stored = Find(queryExecutionId);

        if (JobStatus is AthenaJobStatus.Queued or AthenaJobStatus.Running)
        {
            stored.Cancelled = true;
        }

        return Task.FromResult(StateOf(queryExecutionId, stored));
    }

    private const string TokenPrefix = "fake-token-";

    private async Task<AthenaResultSet> RunAsync(AthenaStatement statement, FakeAthenaCallKind kind, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(statement);
        cancellationToken.ThrowIfCancellationRequested();

        var record = Statements.Add(statement, kind);

        try
        {
            var result = Finish(await AnswerAsync(statement, cancellationToken), kind);
            record.Complete(result);

            return result;
        }
        catch (Exception exception)
        {
            record.Fail(exception);

            throw;
        }
    }

    private async Task<AthenaResultSet> AnswerAsync(AthenaStatement statement, CancellationToken cancellationToken)
    {
        var answer = Find(statement);

        if (answer is null)
        {
            return Strict
                ? throw new InvalidOperationException($"No rule answers the statement and the fake is strict: {statement.Sql}{Environment.NewLine}{Statements}")
                : AthenaResults.Empty;
        }

        if (answer.Delay is { } delay)
        {
            await Task.Delay(delay, _time, cancellationToken);
        }

        return await answer.Make(statement, cancellationToken);
    }

    // The newest rule that matches and has a step left, then the default.
    private FakeAthenaRule.Answer? Find(AthenaStatement statement)
    {
        FakeAthenaRule[] rules;

        lock (_sync)
        {
            rules = [.. _rules];
        }

        for (var i = rules.Length - 1; i >= 0; i--)
        {
            if (rules[i].TryTake(statement) is { } answer)
            {
                return answer;
            }
        }

        return Default.TryTake(statement);
    }

    // What a query of the real runner has: statistics. A query that is kept for later reading has an id of its own.
    private AthenaResultSet Finish(AthenaResultSet result, FakeAthenaCallKind kind)
    {
        if (kind == FakeAthenaCallKind.Execute)
        {
            return GenerateStatistics && result.Statistics is null
                ? result with { Statistics = Statistics(NextId()) }
                : result;
        }

        var id = NextId();
        var kept = result with { Statistics = (result.Statistics ?? Statistics(id)) with { QueryExecutionId = id } };

        lock (_sync)
        {
            _stored[id] = new Stored(kept);
        }

        return kept;
    }

    private string NextId() => $"fake-query-{Interlocked.Increment(ref _queries).ToString(CultureInfo.InvariantCulture)}";

    private static AthenaQueryStatistics Statistics(string id)
        => new(id, 0, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, false);

    private Stored Find(string queryExecutionId)
    {
        lock (_sync)
        {
            return _stored.TryGetValue(queryExecutionId, out var stored)
                ? stored
                : throw AthenaFailures.RequestFailed("InvalidRequestException", $"QueryExecution {queryExecutionId} was not found: the fake did not start it.");
        }
    }

    private AthenaJobState StateOf(string queryExecutionId, Stored stored)
    {
        var status = stored.Cancelled ? AthenaJobStatus.Cancelled : JobStatus;

        return status switch
        {
            AthenaJobStatus.Failed => new AthenaJobState(queryExecutionId, status, stored.Result.Statistics, AthenaErrorCodes.QueryFailed, "The Athena query failed."),
            AthenaJobStatus.Cancelled => new AthenaJobState(queryExecutionId, status, stored.Result.Statistics, AthenaErrorCodes.QueryCancelled, "The Athena query was cancelled."),
            _ => new AthenaJobState(queryExecutionId, status, stored.Result.Statistics)
        };
    }

    private sealed class Stored(AthenaResultSet result)
    {
        public AthenaResultSet Result { get; } = result;

        public bool Cancelled { get; set; }
    }
}
