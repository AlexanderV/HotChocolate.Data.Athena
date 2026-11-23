namespace HotChocolate.Data.Athena;

/// <summary>
/// Gives the places of <see cref="AthenaOptions.MaxConcurrentQueries"/> to the queries that wait for one, a principal
/// (<see cref="AthenaStatement.Principal"/>) after the other instead of in the order they came: a principal with a
/// hundred waiting queries does not keep the others out. A principal runs at most
/// <see cref="AthenaOptions.MaxConcurrentQueriesPerPrincipal"/> queries, or its own number from
/// <see cref="AthenaOptions.PrincipalConcurrency"/>. Statements without a principal share one turn.
/// </summary>
internal sealed class AthenaQueryScheduler(AthenaOptions options)
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Principal> _principals = new(StringComparer.Ordinal);

    // The principals with waiting queries, the one whose turn is next first.
    private readonly LinkedList<Principal> _turns = new();
    private int _running;
    private int _queued;

    /// <summary>Takes a place, waiting for one in the turn of <paramref name="principal"/>.</summary>
    /// <exception cref="GraphQLException">
    /// <see cref="AthenaErrorCodes.Busy"/>: the queue is full, or no place became free within <see cref="AthenaOptions.QueueTimeout"/>.
    /// </exception>
    public async Task<Place> EnterAsync(string? principal, CancellationToken cancellationToken)
    {
        Principal owner;
        Waiter waiter;

        lock (_sync)
        {
            owner = Get(principal ?? string.Empty);

            // A query of a principal comes after those of it that wait already.
            if (_running < options.MaxConcurrentQueries && owner.Running < Limit(owner) && owner.Waiters.Count == 0)
            {
                Take(owner);
                return new Place(this, owner);
            }

            if (options.MaxQueuedQueries is { } maxQueued && _queued >= maxQueued)
            {
                Forget(owner);
                throw Busy($"{maxQueued} queries are already waiting.");
            }

            waiter = new Waiter();
            waiter.Node = owner.Waiters.AddLast(waiter);
            owner.Turn ??= _turns.AddLast(owner);
            _queued++;
            AthenaDiagnostics.Waiting.Add(1);
        }

        try
        {
            await waiter.Granted.Task.WaitAsync(options.QueueTimeout ?? Timeout.InfiniteTimeSpan, cancellationToken);
            return new Place(this, owner);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            // The place may have been given while the wait ended: then it is handed on.
            if (!Abandon(owner, waiter))
            {
                Leave(owner);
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

    // Called under the lock.
    private void Take(Principal principal)
    {
        principal.Running++;
        _running++;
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

    private void Leave(Principal principal)
    {
        lock (_sync)
        {
            principal.Running--;
            _running--;

            Dispatch();
            Forget(principal);
        }
    }

    // Called under the lock: the free places go to the principals in turn, each takes its oldest waiting query.
    private void Dispatch()
    {
        while (_running < options.MaxConcurrentQueries)
        {
            var turn = _turns.First;

            // A principal at its own limit lets the next one have the place.
            while (turn is not null && turn.Value.Running >= Limit(turn.Value))
            {
                turn = turn.Next;
            }

            if (turn is null)
            {
                return;
            }

            var principal = turn.Value;
            var waiter = principal.Waiters.First!.Value;

            principal.Waiters.RemoveFirst();
            waiter.Node = null;
            _queued--;
            AthenaDiagnostics.Waiting.Add(-1);
            Take(principal);

            // The principal goes to the end of the turns, or leaves them.
            _turns.Remove(turn);
            principal.Turn = principal.Waiters.Count > 0 ? _turns.AddLast(principal) : null;

            waiter.Granted.TrySetResult();
        }
    }

    internal static GraphQLException Busy(string reason)
        => new(ErrorBuilder.New()
            .SetMessage($"The gateway is busy, try again later. {reason}")
            .SetCode(AthenaErrorCodes.Busy)
            .Build());

    /// <summary>A taken place; disposing it gives the place to the next query.</summary>
    public sealed class Place
    {
        private readonly AthenaQueryScheduler _scheduler;
        private readonly Principal _principal;
        private int _left;

        internal Place(AthenaQueryScheduler scheduler, Principal principal)
        {
            _scheduler = scheduler;
            _principal = principal;
        }

        public void Leave()
        {
            if (Interlocked.Exchange(ref _left, 1) == 0)
            {
                _scheduler.Leave(_principal);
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

    internal sealed class Waiter
    {
        public TaskCompletionSource Granted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Null once the waiter has a place or has given up.
        public LinkedListNode<Waiter>? Node { get; set; }
    }
}
