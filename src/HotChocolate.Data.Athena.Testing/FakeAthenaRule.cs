namespace HotChocolate.Data.Athena.Testing;

/// <summary>
/// What the fake runner does with the statements that match: a script of steps, each of which returns a result or throws, once, a
/// number of times or for ever, and may wait first. Made by <see cref="FakeAthenaRunner.When(string)"/> and its overloads.
/// </summary>
/// <remarks>
/// <para>
/// The steps run in the order they were added, each for as many statements as its <c>times</c> says; a step without <c>times</c> goes on
/// for ever, so nothing can follow it. When the last step is used up the rule is spent: its statements go to the older rules and, in the end, to
/// the default of the fake.
/// </para>
/// <example>
/// Throttling twice, then the rows:
/// <code>
/// fake.When("FROM \"zoo_db\".\"animals\"")
///     .Throws(AthenaFailures.Throttled(), times: 2)
///     .Returns(AthenaResults.From(animals));
/// </code>
/// </example>
/// </remarks>
public sealed class FakeAthenaRule
{
    private readonly Func<AthenaStatement, bool> _match;
    private readonly List<Step> _steps = [];
    private int _calls;

    internal FakeAthenaRule(Func<AthenaStatement, bool> match)
    {
        _match = match;
    }

    /// <summary>How many statements the rule has answered.</summary>
    public int Calls => Volatile.Read(ref _calls);

    /// <summary>Answers with <paramref name="result"/>.</summary>
    /// <param name="result">The result; see <see cref="AthenaResults"/>.</param>
    /// <param name="times">For how many statements; <c>null</c> for all that follow.</param>
    /// <param name="delay">How long the fake waits first, on its clock; the wait ends when the caller cancels.</param>
    public FakeAthenaRule Returns(AthenaResultSet result, int? times = null, TimeSpan? delay = null)
    {
        ArgumentNullException.ThrowIfNull(result);

        return Add((_, _) => Task.FromResult(result), times, delay);
    }

    /// <summary>Answers with a result of the entities, see <see cref="AthenaResults.From{T}"/>.</summary>
    public FakeAthenaRule Returns<T>(IEnumerable<T> rows, int? times = null, TimeSpan? delay = null)
        where T : class
        => Returns(AthenaResults.From(rows), times, delay);

    /// <summary>Answers with a result made from the statement.</summary>
    /// <param name="result">Makes the result.</param>
    /// <param name="times">For how many statements; <c>null</c> for all that follow.</param>
    /// <param name="delay">How long the fake waits first.</param>
    public FakeAthenaRule Returns(Func<AthenaStatement, AthenaResultSet> result, int? times = null, TimeSpan? delay = null)
    {
        ArgumentNullException.ThrowIfNull(result);

        return Add((statement, _) => Task.FromResult(result(statement)), times, delay);
    }

    /// <summary>
    /// Answers with a result that is made asynchronously: the place for a gate (<see cref="TaskCompletionSource"/>) that a test opens when
    /// it wants the statement to finish.
    /// </summary>
    /// <param name="result">Makes the result; it gets the token of the caller.</param>
    /// <param name="times">For how many statements; <c>null</c> for all that follow.</param>
    /// <param name="delay">How long the fake waits first.</param>
    public FakeAthenaRule Returns(Func<AthenaStatement, CancellationToken, Task<AthenaResultSet>> result, int? times = null, TimeSpan? delay = null)
    {
        ArgumentNullException.ThrowIfNull(result);

        return Add(result, times, delay);
    }

    /// <summary>
    /// Throws <paramref name="exception"/>. The failures the real runner gives are in <see cref="AthenaFailures"/>; any other exception reaches
    /// the application as it is.
    /// </summary>
    /// <param name="exception">What to throw; the same object every time.</param>
    /// <param name="times">For how many statements; <c>null</c> for all that follow.</param>
    /// <param name="delay">How long the fake waits first, as a query that fails after a while does.</param>
    public FakeAthenaRule Throws(Exception exception, int? times = null, TimeSpan? delay = null)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return Add((_, _) => Task.FromException<AthenaResultSet>(exception), times, delay);
    }

    /// <summary>Throws what <paramref name="create"/> makes of the statement: a new exception for every statement.</summary>
    /// <param name="create">Makes the exception, for example <c>statement => AthenaFailures.QueryFailed($"no table in {statement.Sql}")</c>.</param>
    /// <param name="times">For how many statements; <c>null</c> for all that follow.</param>
    /// <param name="delay">How long the fake waits first.</param>
    public FakeAthenaRule Throws(Func<AthenaStatement, Exception> create, int? times = null, TimeSpan? delay = null)
    {
        ArgumentNullException.ThrowIfNull(create);

        return Add((statement, _) => Task.FromException<AthenaResultSet>(create(statement)), times, delay);
    }

    /// <summary>Forgets the steps and the count of the rule: it matches the same statements and does nothing yet.</summary>
    public FakeAthenaRule Reset()
    {
        lock (_steps)
        {
            _steps.Clear();
            _calls = 0;
        }

        return this;
    }

    // The step that answers the statement, and the use of one of its places; null when the rule does not match or is spent.
    internal Answer? TryTake(AthenaStatement statement)
    {
        if (!_match(statement))
        {
            return null;
        }

        lock (_steps)
        {
            if (_steps.Count == 0)
            {
                return null;
            }

            var step = _steps[0];

            if (step.Remaining is { } remaining)
            {
                if (remaining <= 1)
                {
                    _steps.RemoveAt(0);
                }
                else
                {
                    step.Remaining = remaining - 1;
                }
            }

            _calls++;

            return new Answer(step.Make, step.Delay);
        }
    }

    private FakeAthenaRule Add(Func<AthenaStatement, CancellationToken, Task<AthenaResultSet>> make, int? times, TimeSpan? delay)
    {
        if (times is < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(times), times, "A step answers at least one statement; leave times out for all of them.");
        }

        if (delay is { } wait && wait < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(delay), delay, "A delay is not negative.");
        }

        lock (_steps)
        {
            if (_steps.Count > 0 && _steps[^1].Remaining is null)
            {
                throw new InvalidOperationException(
                    "The last step of the rule has no limit (times), it answers every statement: a step after it would never be reached.");
            }

            _steps.Add(new Step(make, times, delay));
        }

        return this;
    }

    internal sealed record Answer(Func<AthenaStatement, CancellationToken, Task<AthenaResultSet>> Make, TimeSpan? Delay);

    private sealed class Step(Func<AthenaStatement, CancellationToken, Task<AthenaResultSet>> make, int? remaining, TimeSpan? delay)
    {
        public Func<AthenaStatement, CancellationToken, Task<AthenaResultSet>> Make { get; } = make;

        public int? Remaining { get; set; } = remaining;

        public TimeSpan? Delay { get; } = delay;
    }
}
