using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Antlr4.Runtime;
using HotChocolate.Data.Athena.Antlr;
using HotChocolate.Data.Athena.Grammar;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena;

/// <summary>A named query (a saved query) as Athena stores it.</summary>
/// <param name="Id">The id of the named query.</param>
/// <param name="Name">The name; Athena does not make it unique.</param>
/// <param name="Sql">The text of the query as saved, with its comments and its closing <c>;</c>.</param>
/// <param name="Database">The database the query was saved for, the default of the console; the gateway does not use it.</param>
/// <param name="WorkGroup">The workgroup that holds the named query.</param>
/// <param name="Description">The description.</param>
public sealed record AthenaNamedQuery(string Id, string Name, string Sql, string? Database, string? WorkGroup, string? Description);

/// <summary>
/// What a runner needs to read named queries (API-27); <see cref="AthenaQueryRunner"/> implements it. Every call goes through the
/// calls of the gateway to the API: the limit (<see cref="AthenaApiCall.Other"/>), the policy of the application and the events of throttling.
/// </summary>
public interface IAthenaNamedQueryRunner
{
    /// <summary>
    /// Reads a named query by its id (<c>GetNamedQuery</c>); <c>null</c> when Athena says there is no such named query.
    /// <paramref name="principal"/> picks the client, see <see cref="AthenaStatement.Principal"/>.
    /// </summary>
    Task<AthenaNamedQuery?> GetNamedQueryAsync(string namedQueryId, string? principal, CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds the named queries of a workgroup that are called <paramref name="name"/> (<c>ListNamedQueries</c> for every page, then
    /// <c>BatchGetNamedQuery</c>): Athena has no lookup by name, so this reads the whole workgroup. <c>null</c> for the workgroup
    /// is the one Athena calls <c>primary</c>.
    /// </summary>
    Task<IReadOnlyList<AthenaNamedQuery>> FindNamedQueriesAsync(string name, string? workGroup, string? principal, CancellationToken cancellationToken = default);
}

/// <summary>
/// A named query of Athena the gateway may run (API-27, <see cref="AthenaOptions.NamedQueries"/>). The text of a named query is
/// written by whoever may edit it in Athena, not by the developer of the gateway, so the server says exactly which named queries
/// it runs and what their text may do. A named query is run as a statement of the gateway: the workgroup, the limits, the budget and the
/// audit are those of the gateway, whatever the named query was saved with.
/// </summary>
public sealed class AthenaNamedQueryOptions
{
    /// <summary>
    /// The name of the named query in Athena. Without <see cref="Name"/> and <see cref="Id"/> it is the name this declaration has in
    /// <see cref="AthenaOptions.NamedQueries"/>. Athena cannot look a named query up by name: the gateway reads the named queries of
    /// the workgroup to find it, and refuses it when two have that name. Not with <see cref="Id"/>.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// The id of the named query: one call to Athena, and the name is not looked at. A named query that is deleted and made again has
    /// another id. Not with <see cref="Name"/>.
    /// </summary>
    public string? Id { get; set; }

    /// <summary>
    /// The workgroup the named query is saved in: where <see cref="Name"/> is looked for, and where a named query that Athena says is
    /// saved elsewhere is refused. <see cref="AthenaOptions.WorkGroup"/> when not set; with neither a named query of any workgroup is
    /// found by <see cref="Id"/> and the workgroup <c>primary</c> is searched for <see cref="Name"/>. The queries run in the workgroup
    /// of the gateway whatever this says.
    /// </summary>
    public string? WorkGroup { get; set; }

    /// <summary>
    /// The tables the text may read, written as the text writes them (<c>sales.orders</c>; quotes and case do not matter). The text that
    /// reads another table, or a table function, is refused with <see cref="AthenaErrorCodes.InvalidSql"/>. Required unless
    /// <see cref="Sha256"/> pins the text: an approved text reads what its reviewer saw.
    /// </summary>
    public IList<string> Tables { get; } = [];

    /// <summary>
    /// The approved texts, each as the SHA-256 of the text exactly as Athena stores it (UTF-8, comments and whitespace included), in
    /// hexadecimal; <see cref="AthenaNamedQueryText.Sha256Of"/> computes it. A named query with another text is refused with
    /// <see cref="AthenaErrorCodes.NamedQueryChanged"/> and is not run: editing it in Athena changes nothing until the server approves the new
    /// text. Several values let the old text run while the new one is rolled out. Empty: any text that passes the checks runs.
    /// </summary>
    public IList<string> Sha256 { get; } = [];

    /// <summary>
    /// How long the text that was read is kept before Athena is asked again; <see cref="AthenaOptions.NamedQueryCacheTime"/> when not
    /// set, zero for every query. A refusal is kept for the same time.
    /// </summary>
    public TimeSpan? CacheTime { get; set; }
}

/// <summary>A named query whose text passed the checks of the gateway, ready to be the source of a query.</summary>
/// <param name="Name">The name the server gave the declaration (<see cref="AthenaOptions.NamedQueries"/>).</param>
/// <param name="NamedQueryId">The id of the named query in Athena.</param>
/// <param name="Sql">
/// The statement as the gateway runs it: rendered from the tokens of the text, so the comments and the closing <c>;</c> are gone.
/// </param>
/// <param name="Sha256">The SHA-256 of the text as Athena stores it (<see cref="AthenaNamedQueryOptions.Sha256"/>).</param>
/// <param name="Tables">The tables the text reads, lower case, as it writes them.</param>
/// <param name="ReadAt">When the text was read from Athena; the text may be kept for <see cref="AthenaNamedQueryOptions.CacheTime"/> after that.</param>
/// <param name="WorkGroup">The workgroup Athena says holds the named query.</param>
/// <param name="Database">The database the named query was saved for; unqualified tables of the text are read in the database of the gateway.</param>
public sealed record AthenaNamedQueryText(
    string Name,
    string NamedQueryId,
    string Sql,
    string Sha256,
    IReadOnlyList<string> Tables,
    DateTimeOffset ReadAt,
    string? WorkGroup,
    string? Database)
{
    /// <summary>The SHA-256 of a text in hexadecimal, lower case: the value <see cref="AthenaNamedQueryOptions.Sha256"/> holds.</summary>
    public static string Sha256Of(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }
}

/// <summary>
/// The named queries of Athena the server declared (<see cref="AthenaOptions.NamedQueries"/>), read and checked (API-27). Only a declared
/// named query can be asked for, by the name of its declaration: the gateway never lists the named queries of the account to anybody.
/// </summary>
public interface IAthenaNamedQueries
{
    /// <summary>
    /// Reads the text of a declared named query, or takes it from the memory of the gateway
    /// (<see cref="AthenaNamedQueryOptions.CacheTime"/>), and checks it: the workgroup, the approved text, one single query, no <c>?</c>
    /// placeholders and only the tables that were declared. The text is the source of a query:
    /// <c>factory.Sql&lt;T&gt;(text.Sql)</c>, <c>context.AthenaSql&lt;T&gt;(text.Sql)</c> or <c>context.AthenaNamedQueryAsync&lt;T&gt;(name)</c>.
    /// </summary>
    /// <param name="name">The name of a declaration of <see cref="AthenaOptions.NamedQueries"/>.</param>
    /// <param name="cancellationToken">The token of the caller: it stops the wait, not the read that other callers wait for.</param>
    /// <exception cref="InvalidOperationException">The name is not declared.</exception>
    /// <exception cref="GraphQLException">
    /// <see cref="AthenaErrorCodes.NamedQueryNotFound"/>, <see cref="AthenaErrorCodes.NamedQueryChanged"/> or <see cref="AthenaErrorCodes.InvalidSql"/>.
    /// </exception>
    Task<AthenaNamedQueryText> GetAsync(string name, CancellationToken cancellationToken = default);
}

internal sealed class AthenaNamedQueries(AthenaNamedQueryStore store, AthenaRequestScope? scope = null) : IAthenaNamedQueries
{
    public Task<AthenaNamedQueryText> GetAsync(string name, CancellationToken cancellationToken = default)
        => store.GetAsync(name, scope?.Principal, cancellationToken);
}

/// <summary>Reads the named queries, checks them and keeps what it read for a while; one for the whole application.</summary>
internal sealed class AthenaNamedQueryStore(
    IAthenaQueryRunner runner,
    IOptions<AthenaOptions> options,
    TimeProvider? time = null,
    ILogger<AthenaNamedQueryStore>? logger = null)
{
    private static readonly TimeSpan s_sweepInterval = TimeSpan.FromSeconds(1);

    private readonly AthenaOptions _options = options.Value;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ILogger _logger = logger ?? NullLogger<AthenaNamedQueryStore>.Instance;
    private readonly object _sync = new();
    private readonly Dictionary<(string? Principal, string Name), Entry> _entries = [];
    private readonly ConcurrentDictionary<string, string> _seen = new(StringComparer.Ordinal);
    private DateTimeOffset _lastSweep;

    /// <summary>The entries in the memory, for tests.</summary>
    internal int Count
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    public async Task<AthenaNamedQueryText> GetAsync(string name, string? principal, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        if (!_options.NamedQueries.TryGetValue(name, out var registration))
        {
            throw new InvalidOperationException(
                $"The named query \"{name}\" is not declared in {nameof(AthenaOptions)}.{nameof(AthenaOptions.NamedQueries)} (AddAthenaNamedQuery): the gateway runs no other.");
        }

        var cacheTime = registration.CacheTime ?? _options.NamedQueryCacheTime;

        // Not kept: every query asks Athena and nobody shares the answer.
        if (cacheTime <= TimeSpan.Zero)
        {
            return Unpack(await LoadAsync(name, registration, principal, cancellationToken), name);
        }

        TaskCompletionSource<Outcome>? own = null;
        Entry entry;

        lock (_sync)
        {
            var now = _time.GetUtcNow();

            Sweep(now);

            if (!_entries.TryGetValue((principal, name), out entry!) || entry.Expires <= now)
            {
                own = new TaskCompletionSource<Outcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                entry = new Entry(own.Task, now + cacheTime);
                _entries[(principal, name)] = entry;
            }
        }

        if (own is not null)
        {
            // The read is for everybody who waits for it: the caller that started it may leave without ending it.
            _ = ReadAsync(name, registration, principal, entry, own);
        }

        return Unpack(await entry.Task.WaitAsync(cancellationToken), name);
    }

    private async Task ReadAsync(string name, AthenaNamedQueryOptions registration, string? principal, Entry entry, TaskCompletionSource<Outcome> completion)
    {
        try
        {
            completion.SetResult(await LoadAsync(name, registration, principal, CancellationToken.None));
        }
        catch (Exception ex)
        {
            // A failure of the call is no answer: the next caller asks again.
            lock (_sync)
            {
                if (_entries.TryGetValue((principal, name), out var current) && ReferenceEquals(current, entry))
                {
                    _entries.Remove((principal, name));
                }
            }

            completion.SetException(ex);
        }
    }

    private void Sweep(DateTimeOffset now)
    {
        if (now - _lastSweep < s_sweepInterval)
        {
            return;
        }

        _lastSweep = now;

        foreach (var key in _entries.Where(e => e.Value.Task.IsCompleted && e.Value.Expires <= now).Select(e => e.Key).ToArray())
        {
            _entries.Remove(key);
        }
    }

    private static AthenaNamedQueryText Unpack(Outcome outcome, string name)
        => outcome.Text ?? throw AthenaException.Create(outcome.Refusal ?? throw new InvalidOperationException($"The named query \"{name}\" has neither a text nor a refusal."));

    private async Task<Outcome> LoadAsync(string name, AthenaNamedQueryOptions registration, string? principal, CancellationToken cancellationToken)
    {
        var api = runner as IAthenaNamedQueryRunner
            ?? throw new NotSupportedException($"{runner.GetType().Name} cannot read named queries: it does not implement {nameof(IAthenaNamedQueryRunner)}.");
        var expectedWorkGroup = registration.WorkGroup ?? _options.WorkGroup;
        AthenaNamedQuery? found;

        if (registration.Id is { } id)
        {
            found = await api.GetNamedQueryAsync(id, principal, cancellationToken);
        }
        else
        {
            var matches = await api.FindNamedQueriesAsync(registration.Name ?? name, expectedWorkGroup, principal, cancellationToken);

            if (matches.Count > 1)
            {
                return Refuse(
                    AthenaErrorCodes.NamedQueryNotFound,
                    name,
                    $"The named query \"{name}\" cannot be told from others",
                    $"{matches.Count} named queries are called \"{registration.Name ?? name}\" in the workgroup {expectedWorkGroup ?? "primary"}: declare the one to run by its id.");
            }

            found = matches.SingleOrDefault();
        }

        if (found is null)
        {
            return Refuse(AthenaErrorCodes.NamedQueryNotFound, name, $"The named query \"{name}\" was not found", reason: null);
        }

        // Where Athena keeps it is not where it runs: the gateway runs every statement in its own workgroup. It must be the place the server meant.
        if (expectedWorkGroup is not null && found.WorkGroup is not null && !string.Equals(found.WorkGroup, expectedWorkGroup, StringComparison.Ordinal))
        {
            return Refuse(
                AthenaErrorCodes.NamedQueryNotFound,
                name,
                $"The named query \"{name}\" was not found",
                $"it is saved in the workgroup {found.WorkGroup}, not in {expectedWorkGroup}: set {nameof(AthenaNamedQueryOptions)}.{nameof(AthenaNamedQueryOptions.WorkGroup)}.");
        }

        var hash = AthenaNamedQueryText.Sha256Of(found.Sql);

        if (registration.Sha256.Count > 0 && !registration.Sha256.Contains(hash, StringComparer.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                "The text of the named query {Name} ({NamedQueryId}) is not an approved one: its SHA-256 is {Sha256}, the approved are {Approved}",
                name,
                found.Id,
                hash,
                string.Join(", ", registration.Sha256));

            return Refuse(
                AthenaErrorCodes.NamedQueryChanged,
                name,
                $"The named query \"{name}\" has a text the server did not approve",
                $"its SHA-256 is {hash}.");
        }

        AthenaNamedQueryGuard.Checked checkedText;

        try
        {
            checkedText = AthenaNamedQueryGuard.Check(found.Sql);
        }
        catch (GraphQLException ex) when (ex.Errors.Count > 0)
        {
            // The text is not the server's: what the parser says quotes it, so the client is not told.
            return Refuse(AthenaErrorCodes.InvalidSql, name, $"The named query \"{name}\" is not a single query the gateway may run", ex.Errors[0].Message);
        }

        if (checkedText.HasPlaceholders)
        {
            return Refuse(
                AthenaErrorCodes.InvalidSql,
                name,
                $"The named query \"{name}\" is not a single query the gateway may run",
                "it has `?` placeholders, and the gateway gives a named query no values.");
        }

        if (registration.Tables.Count > 0 && Foreign(registration, checkedText) is { } foreign)
        {
            return Refuse(
                AthenaErrorCodes.InvalidSql,
                name,
                $"The named query \"{name}\" reads what the server did not allow",
                foreign);
        }

        if (_seen.TryGetValue(name, out var before) && !string.Equals(before, hash, StringComparison.Ordinal))
        {
            _logger.LogWarning(
                "The text of the named query {Name} ({NamedQueryId}) has changed: its SHA-256 was {Before}, now it is {Sha256}",
                name,
                found.Id,
                before,
                hash);
        }

        _seen[name] = hash;

        return new Outcome(
            new AthenaNamedQueryText(name, found.Id, checkedText.Sql, hash, checkedText.Tables, _time.GetUtcNow(), found.WorkGroup, found.Database),
            Refusal: null);
    }

    // What the text reads that the declaration does not name.
    private static string? Foreign(AthenaNamedQueryOptions registration, AthenaNamedQueryGuard.Checked text)
    {
        var allowed = registration.Tables
            .Select(table => AthenaSqlSources.Normalize(AthenaTable.Parse(table)))
            .ToHashSet(StringComparer.Ordinal);

        if (text.Tables.FirstOrDefault(table => !allowed.Contains(table)) is { } foreign)
        {
            return $"it reads the table `{foreign}`, which is not one of {nameof(AthenaNamedQueryOptions)}.{nameof(AthenaNamedQueryOptions.Tables)}.";
        }

        return text.TableFunctions.Count > 0 ? $"it reads from the table function `{text.TableFunctions[0]}`." : null;
    }

    private Outcome Refuse(string code, string name, string message, string? reason)
    {
        var error = ErrorBuilder.New()
            .SetMessage(_options.IncludeErrorDetails && reason is not null ? $"{message}: {reason}" : $"{message}.")
            .SetCode(code)
            .SetExtension("namedQuery", name);

        if (reason is not null)
        {
            error.SetException(new AthenaQueryException(reason));
        }

        _logger.LogWarning("The named query {Name} is refused ({Code}): {Reason}", name, code, reason ?? message);

        return new Outcome(Text: null, error.Build());
    }

    private sealed record Outcome(AthenaNamedQueryText? Text, IError? Refusal);

    private sealed record Entry(Task<Outcome> Task, DateTimeOffset Expires);
}

/// <summary>The checks the text of a named query passes before it is a source: the guard of the gateway, applied to a text nobody on the team wrote.</summary>
internal static class AthenaNamedQueryGuard
{
    /// <summary>What a text that passed reads.</summary>
    /// <param name="Sql">The statement rendered from the tokens of the text.</param>
    /// <param name="Tables">The tables it reads, normalized.</param>
    /// <param name="TableFunctions">The table functions it reads from.</param>
    /// <param name="HasPlaceholders">The text has a <c>?</c> where a value belongs.</param>
    public sealed record Checked(string Sql, IReadOnlyList<string> Tables, IReadOnlyList<string> TableFunctions, bool HasPlaceholders);

    /// <summary>
    /// The text has to be exactly one query (<c>SELECT</c>, <c>WITH ... SELECT</c>): the guard that every statement of the gateway passes.
    /// A <c>;</c> at its end, and what follows it, are left off; any other <c>;</c> is a second statement.
    /// </summary>
    /// <exception cref="GraphQLException"><see cref="AthenaErrorCodes.InvalidSql"/>.</exception>
    public static Checked Check(string text)
    {
        AthenaSqlSources? sources = null;
        var finder = new PlaceholderFinder();

        var sql = PrestoSqlAntlrProcessor.ValidateAndOptimize(
            WithoutClosingSemicolons(text),
            inspect: statement =>
            {
                sources = AthenaSqlSources.Read(statement);
                finder.Visit(statement);
            });

        return new Checked(sql, [.. sources!.Tables.Order(StringComparer.Ordinal)], [.. sources.TableFunctions.Order(StringComparer.Ordinal)], finder.Found);
    }

    // A query is often saved with its `;`: one at the end is no second statement.
    private static string WithoutClosingSemicolons(string text)
    {
        var lexer = new TrinoLexer(new AntlrInputStream(text));
        lexer.RemoveErrorListeners();
        lexer.AddErrorListener(AthenaAntlrErrorListener.Instance);

        var tokens = lexer.GetAllTokens();
        var end = text.Length;

        for (var i = tokens.Count - 1; i >= 0; i--)
        {
            if (tokens[i].Channel != TokenConstants.DefaultChannel)
            {
                continue;
            }

            if (tokens[i].Type != TrinoLexer.SEMICOLON_)
            {
                break;
            }

            end = tokens[i].StartIndex;
        }

        return text[..end];
    }

    private sealed class PlaceholderFinder : TrinoParserBaseVisitor<object?>
    {
        public bool Found { get; private set; }

        public override object? VisitParameter(TrinoParser.ParameterContext context)
        {
            Found = true;
            return base.VisitParameter(context);
        }

        // LIMIT ? and OFFSET ?
        public override object? VisitRowCount(TrinoParser.RowCountContext context)
        {
            Found |= context.QUESTION_MARK_() is not null;
            return base.VisitRowCount(context);
        }
    }
}
