using System.Collections;
using System.Text;

namespace HotChocolate.Data.Athena.Testing;

/// <summary>Which method of the runner a statement arrived by.</summary>
public enum FakeAthenaCallKind
{
    /// <summary><see cref="IAthenaQueryRunner.ExecuteAsync"/>: run and read the rows.</summary>
    Execute,

    /// <summary><see cref="IAthenaStoredResultRunner.StartAsync"/>: run, read the rows later (streams, stored results).</summary>
    Start,

    /// <summary><see cref="IAthenaJobRunner.BeginAsync"/>: start in the background.</summary>
    Begin
}

/// <summary>
/// A statement the fake runner was given, and what became of it. The statement is written down when it arrives; the outcome when
/// the fake has answered (<see cref="IsCompleted"/>).
/// </summary>
public sealed class RecordedAthenaStatement
{
    private readonly object _sync = new();
    private AthenaResultSet? _result;
    private Exception? _exception;
    private bool _completed;

    internal RecordedAthenaStatement(int index, AthenaStatement statement, FakeAthenaCallKind kind)
    {
        Index = index;
        Statement = statement;
        Kind = kind;
    }

    /// <summary>The place of the statement in the list, from 0, in the order the statements arrived.</summary>
    public int Index { get; }

    /// <summary>The statement as the runner got it, with every property the gateway set.</summary>
    public AthenaStatement Statement { get; }

    /// <summary>The method the statement arrived by.</summary>
    public FakeAthenaCallKind Kind { get; }

    /// <summary>The text of the statement, with <c>?</c> where the values of <see cref="Parameters"/> go.</summary>
    public string Sql => Statement.Sql;

    /// <summary>The values of the <c>?</c> placeholders, as SQL literals.</summary>
    public IReadOnlyList<string> Parameters => Statement.Parameters;

    /// <summary>The principal the statement runs for, see <see cref="AthenaStatement.Principal"/>.</summary>
    public string? Principal => Statement.Principal;

    /// <summary>The workgroup the statement names, see <see cref="AthenaStatement.WorkGroup"/>.</summary>
    public string? WorkGroup => Statement.WorkGroup;

    /// <summary>The fake has answered: with <see cref="Result"/> or with <see cref="Exception"/>.</summary>
    public bool IsCompleted
    {
        get
        {
            lock (_sync)
            {
                return _completed;
            }
        }
    }

    /// <summary>The result the fake gave; <c>null</c> while the statement waits and when it failed.</summary>
    public AthenaResultSet? Result
    {
        get
        {
            lock (_sync)
            {
                return _result;
            }
        }
    }

    /// <summary>What the fake threw for the statement (a failure, or the cancellation of the caller); <c>null</c> while it waits and when it succeeded.</summary>
    public Exception? Exception
    {
        get
        {
            lock (_sync)
            {
                return _exception;
            }
        }
    }

    /// <summary>The statement ended with <see cref="Exception"/>.</summary>
    public bool Failed => Exception is not null;

    /// <summary>Whether the text of the statement holds <paramref name="sqlFragment"/>, whatever the spaces and the case.</summary>
    public bool Matches(string sqlFragment) => AthenaSqlText.Contains(Sql, sqlFragment);

    internal void Complete(AthenaResultSet result)
    {
        lock (_sync)
        {
            _result = result;
            _completed = true;
        }
    }

    internal void Fail(Exception exception)
    {
        lock (_sync)
        {
            _exception = exception;
            _completed = true;
        }
    }

    /// <inheritdoc />
    public override string ToString()
        => Parameters.Count == 0 ? Sql : $"{Sql} [parameters: {string.Join(", ", Parameters)}]";
}

/// <summary>
/// The statements the fake runner was given, in the order they arrived: the view a test asserts on. The list is safe to read while
/// statements arrive; every read gives the statements that were there at that moment.
/// </summary>
public sealed class RecordedAthenaStatements : IReadOnlyList<RecordedAthenaStatement>
{
    private readonly object _sync = new();
    private readonly List<RecordedAthenaStatement> _items = [];

    internal RecordedAthenaStatements()
    {
    }

    /// <summary>The number of statements.</summary>
    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _items.Count;
            }
        }
    }

    /// <summary>The statement at <paramref name="index"/>, from 0.</summary>
    public RecordedAthenaStatement this[int index]
    {
        get
        {
            lock (_sync)
            {
                return _items[index];
            }
        }
    }

    /// <summary>The text of every statement, in order: <c>Assert.Equal(expected, fake.Statements.Sql)</c>.</summary>
    public IReadOnlyList<string> Sql => Snapshot().Select(s => s.Sql).ToArray();

    /// <summary>The statement that arrived last, <c>null</c> when none did.</summary>
    public RecordedAthenaStatement? Last
    {
        get
        {
            lock (_sync)
            {
                return _items.Count == 0 ? null : _items[^1];
            }
        }
    }

    /// <summary>The only statement.</summary>
    /// <exception cref="InvalidOperationException">There is no statement or there are several; the message lists what was recorded.</exception>
    public RecordedAthenaStatement Single()
    {
        var items = Snapshot();

        return items.Length == 1
            ? items[0]
            : throw new InvalidOperationException($"Expected one statement. {Describe(items)}");
    }

    /// <summary>The only statement whose text holds <paramref name="sqlFragment"/>, whatever the spaces and the case.</summary>
    /// <exception cref="InvalidOperationException">No statement or several hold it; the message lists what was recorded.</exception>
    public RecordedAthenaStatement Single(string sqlFragment)
    {
        var items = Snapshot();
        var found = items.Where(s => s.Matches(sqlFragment)).ToArray();

        return found.Length == 1
            ? found[0]
            : throw new InvalidOperationException($"Expected one statement with `{sqlFragment}`, but {found.Length} have it. {Describe(items)}");
    }

    /// <summary>The statements whose text holds <paramref name="sqlFragment"/>, whatever the spaces and the case.</summary>
    public IReadOnlyList<RecordedAthenaStatement> Matching(string sqlFragment)
        => Snapshot().Where(s => s.Matches(sqlFragment)).ToArray();

    /// <summary>Whether a statement holds <paramref name="sqlFragment"/>, whatever the spaces and the case.</summary>
    public bool Contains(string sqlFragment) => Snapshot().Any(s => s.Matches(sqlFragment));

    /// <summary>Forgets the statements; the rules of the fake stay.</summary>
    public void Clear()
    {
        lock (_sync)
        {
            _items.Clear();
        }
    }

    /// <inheritdoc />
    public IEnumerator<RecordedAthenaStatement> GetEnumerator() => ((IEnumerable<RecordedAthenaStatement>)Snapshot()).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>The statements, numbered, one to a line: for the message of a failed assertion.</summary>
    public override string ToString() => Describe(Snapshot());

    internal RecordedAthenaStatement Add(AthenaStatement statement, FakeAthenaCallKind kind)
    {
        lock (_sync)
        {
            var recorded = new RecordedAthenaStatement(_items.Count, statement, kind);
            _items.Add(recorded);

            return recorded;
        }
    }

    private RecordedAthenaStatement[] Snapshot()
    {
        lock (_sync)
        {
            return [.. _items];
        }
    }

    private static string Describe(RecordedAthenaStatement[] items)
    {
        if (items.Length == 0)
        {
            return "No statements were recorded.";
        }

        var text = new StringBuilder().Append(items.Length == 1 ? "1 statement was recorded:" : $"{items.Length} statements were recorded:");

        for (var i = 0; i < items.Length; i++)
        {
            text.AppendLine().Append(i + 1).Append(". ").Append(items[i]);
        }

        return text.ToString();
    }
}

internal static class AthenaSqlText
{
    // The spaces between the words and the case carry no meaning for a person who looks for a table or a clause.
    public static bool Contains(string sql, string fragment)
    {
        ArgumentNullException.ThrowIfNull(fragment);

        return Normalize(sql).Contains(Normalize(fragment), StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalize(string text)
    {
        var builder = new StringBuilder(text.Length);
        var space = false;

        foreach (var c in text.Trim())
        {
            if (char.IsWhiteSpace(c))
            {
                space = true;
                continue;
            }

            if (space)
            {
                builder.Append(' ');
                space = false;
            }

            builder.Append(c);
        }

        return builder.ToString();
    }
}
