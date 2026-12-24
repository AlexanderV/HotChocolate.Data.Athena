namespace HotChocolate.Data.Athena;

/// <summary>
/// Gives the places of <see cref="AthenaOptions.MaxConcurrentQueries"/> to the queries that wait for one, a principal
/// (<see cref="AthenaStatement.Principal"/>) after the other instead of in the order they came: a principal with a
/// hundred waiting queries does not keep the others out. A principal runs at most
/// <see cref="AthenaOptions.MaxConcurrentQueriesPerPrincipal"/> queries, or its own number from
/// <see cref="AthenaOptions.PrincipalConcurrency"/>. Statements without a principal share one turn.
/// A statement with a class (<see cref="AthenaStatement.Priority"/>, PERF-14) stands in the queue of its principal by the rank of the
/// class, and a free place goes to the waiting statement with the smallest rank before the turns of the principals count; a class
/// with <see cref="AthenaPriorityClass.MaxConcurrentQueries"/> never holds more places than that.
/// </summary>
internal sealed class AthenaQueryScheduler(AthenaOptions options)
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Principal> _principals = new(StringComparer.Ordinal);

    // The principals with waiting queries, the one whose turn is next first.
    private readonly LinkedList<Principal> _turns = new();

    // The places the classes hold.
    private readonly Dictionary<string, int> _classRunning = new(StringComparer.OrdinalIgnoreCase);
    private int _running;
    private int _queued;

    /// <summary>Takes a place, waiting for one in the turn of <paramref name="principal"/>, by the rank of the class <paramref name="priority"/>.</summary>
    /// <exception cref="GraphQLException">
    /// <see cref="AthenaErrorCodes.Busy"/>: the queue is full, or no place became free within <see cref="AthenaOptions.QueueTimeout"/>.
    /// </exception>
    public async Task<Place> EnterAsync(string? principal, string? priority, CancellationToken cancellationToken)
    {
        Principal owner;
        Waiter waiter;

        var (_, priorityClass) = AthenaPriorities.Find(options, priority);

        lock (_sync)
        {
            owner = Get(principal ?? string.Empty);

            // Whoever waits is held back by a limit this query would meet too, or by the cap of another class: it runs when it can.
            if (_running < options.MaxConcurrentQueries && owner.Running < Limit(owner) && HasRoom(priority))
            {
                Take(owner, priority);
                return new Place(this, owner, priority);
            }

            if (options.MaxQueuedQueries is { } maxQueued && _queued >= maxQueued)
            {
                Forget(owner);
                throw Busy($"{maxQueued} queries are already waiting.");
            }

            // Behind the waiting queries of its principal of the same rank or a smaller one.
            waiter = new Waiter(priority, priorityClass?.Rank ?? 0);

            var before = owner.Waiters.Last;

            while (before is not null && before.Value.Rank > waiter.Rank)
            {
                before = before.Previous;
            }

            waiter.Node = before is null ? owner.Waiters.AddFirst(waiter) : owner.Waiters.AddAfter(before, waiter);
            owner.Turn ??= _turns.AddLast(owner);
            _queued++;
            AthenaDiagnostics.Waiting.Add(1);
        }

        try
        {
            await waiter.Granted.Task.WaitAsync(options.QueueTimeout ?? Timeout.InfiniteTimeSpan, cancellationToken);
            return new Place(this, owner, priority);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            // The place may have been given while the wait ended: then it is handed on.
            if (!Abandon(owner, waiter))
            {
                Leave(owner, priority);
            }

            if (ex is TimeoutException)
            {
                throw Busy($"No query slot became free within {options.QueueTimeout}.");
            }

            throw;
        }
    }

    private Principal Get(string name)
    {
        if (!_principals.TryGetValue(name, out var principal))
        {
            principal = new Principal(name);
            _principals.Add(name, principal);
        }

        return principal;
    }

    private int Limit(Principal principal)
        => options.PrincipalConcurrency.TryGetValue(principal.Name, out var own)
            ? own
            : options.MaxConcurrentQueriesPerPrincipal ?? int.MaxValue;

    // Called under the lock: the class of the query has a place to give.
    private bool HasRoom(string? priority)
        => priority is null
            || options.PriorityClasses[priority].MaxConcurrentQueries is not { } cap
            || _classRunning.GetValueOrDefault(priority) < cap;

    // Called under the lock.
    private void Take(Principal principal, string? priority)
    {
        principal.Running++;
        _running++;

        if (priority is not null)
        {
            _classRunning[priority] = _classRunning.GetValueOrDefault(priority) + 1;
        }
    }

    // Called under the lock: a principal without queries is not kept.
    private void Forget(Principal principal)
    {
        if (principal.Running == 0 && principal.Waiters.Count == 0)
        {
            _principals.Remove(principal.Name);
        }
    }

    // False when the place was given to the waiter before it could be taken back.
    private bool Abandon(Principal principal, Waiter waiter)
    {
        lock (_sync)
        {
            if (waiter.Node is null)
            {
                return false;
            }

            principal.Waiters.Remove(waiter.Node);
            waiter.Node = null;
            _queued--;
            AthenaDiagnostics.Waiting.Add(-1);

            if (principal.Waiters.Count == 0 && principal.Turn is not null)
            {
                _turns.Remove(principal.Turn);
                principal.Turn = null;
            }

            Forget(principal);
            return true;
        }
    }

    private void Leave(Principal principal, string? priority)
    {
        lock (_sync)
        {
            principal.Running--;
            _running--;

            if (priority is not null)
            {
                _classRunning[priority]--;
            }

            Dispatch();
            Forget(principal);
        }
    }

    // Called under the lock: a free place goes to the waiting query with the smallest rank; among equal ranks the principals take turns,
    // each with its oldest query.
    private void Dispatch()
    {
        while (_running < options.MaxConcurrentQueries)
        {
            LinkedListNode<Principal>? chosenTurn = null;
            Waiter? chosen = null;

            for (var turn = _turns.First; turn is not null; turn = turn.Next)
            {
                var principal = turn.Value;

                // A principal at its own limit lets the next one have the place.
                if (principal.Running >= Limit(principal))
                {
                    continue;
                }

                if (FirstWithRoom(principal) is { } waiter && (chosen is null || waiter.Rank < chosen.Rank))
                {
                    chosen = waiter;
                    chosenTurn = turn;
                }
            }

            if (chosen is null)
            {
                return;
            }

            var owner = chosenTurn!.Value;

            owner.Waiters.Remove(chosen.Node!);
            chosen.Node = null;
            _queued--;
            AthenaDiagnostics.Waiting.Add(-1);
            Take(owner, chosen.Priority);

            // The principal goes to the end of the turns, or leaves them.
            _turns.Remove(chosenTurn);
            owner.Turn = owner.Waiters.Count > 0 ? _turns.AddLast(owner) : null;

            chosen.Granted.TrySetResult();
        }
    }

    // Called under the lock: the queries of a principal stand by rank, so this is the one of the best rank that can run.
    private Waiter? FirstWithRoom(Principal principal)
    {
        foreach (var waiter in principal.Waiters)
        {
            if (HasRoom(waiter.Priority))
            {
                return waiter;
            }
        }

        return null;
    }

    internal static AthenaException Busy(string reason)
        => AthenaException.Create(ErrorBuilder.New()
            .SetMessage($"The gateway is busy, try again later. {reason}")
            .SetCode(AthenaErrorCodes.Busy)
            .Build());

    /// <summary>A taken place; disposing it gives the place to the next query.</summary>
    public sealed class Place
    {
        private readonly AthenaQueryScheduler _scheduler;
        private readonly Principal _principal;
        private readonly string? _priority;
        private int _left;

        internal Place(AthenaQueryScheduler scheduler, Principal principal, string? priority)
        {
            _scheduler = scheduler;
            _principal = principal;
            _priority = priority;
        }

        public void Leave()
        {
            if (Interlocked.Exchange(ref _left, 1) == 0)
            {
                _scheduler.Leave(_principal, _priority);
            }
        }
    }

    internal sealed class Principal(string name)
    {
        public string Name { get; } = name;

        public int Running { get; set; }

        public LinkedList<Waiter> Waiters { get; } = new();

        public LinkedListNode<Principal>? Turn { get; set; }
    }

    internal sealed class Waiter(string? priority, int rank)
    {
        // The class of the query and the rank of the class.
        public string? Priority { get; } = priority;

        public int Rank { get; } = rank;

        public TaskCompletionSource Granted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Null once the waiter has a place or has given up.
        public LinkedListNode<Waiter>? Node { get; set; }
    }
}
