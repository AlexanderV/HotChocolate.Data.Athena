using Amazon.Athena;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Names the tenant or user the current request runs for. Registered as a scoped service,
/// see <c>AddAthenaPrincipal</c>.
/// </summary>
public interface IAthenaPrincipalProvider
{
    /// <summary>
    /// The key of the principal, or <c>null</c> when the request runs for nobody in particular.
    /// Requests with the same key share results, clients and quotas; the key is compared as it is written.
    /// </summary>
    string? GetPrincipal();
}

/// <summary>
/// Creates the Athena client a principal's statements run with: its role, session tags, region or account.
/// Registered as a singleton, see <c>AddAthenaClientFactory</c>.
/// </summary>
public interface IAthenaClientFactory
{
    /// <summary>
    /// Creates the client of <paramref name="principal"/>. The gateway keeps the client, uses it for the later
    /// requests of the principal and disposes it, see <see cref="AthenaOptions.MaxPrincipalClients"/> and
    /// <see cref="AthenaOptions.PrincipalClientLifetime"/>.
    /// </summary>
    /// <exception cref="GraphQLException">The principal gets no client; the client of the request sees this error.</exception>
    IAmazonAthena CreateClient(string principal);
}

/// <summary>
/// Gives the key a client chose for its request, so that a repeat of the request (a timeout, a retry of the
/// HTTP client) does not start the same queries in Athena again. Registered as a scoped service, see
/// <c>AddAthenaIdempotencyKey</c>.
/// </summary>
public interface IAthenaIdempotencyKeyProvider
{
    /// <summary>
    /// The key of the request, <c>null</c> when the client gave none. It is asked once per request. It is only hashed:
    /// it is never written to Athena, logs or the audit.
    /// </summary>
    string? GetKey();
}

internal sealed class DelegateAthenaIdempotencyKeyProvider(Func<IServiceProvider, string?> resolve, IServiceProvider services)
    : IAthenaIdempotencyKeyProvider
{
    public string? GetKey() => resolve(services);
}

internal sealed class DelegateAthenaPrincipalProvider(Func<IServiceProvider, string?> resolve, IServiceProvider services)
    : IAthenaPrincipalProvider
{
    public string? GetPrincipal() => resolve(services);
}

internal sealed class DelegateAthenaClientFactory(Func<string, IServiceProvider, IAmazonAthena> create, IServiceProvider services)
    : IAthenaClientFactory
{
    public IAmazonAthena CreateClient(string principal) => create(principal, services);
}

/// <summary>
/// The clients of the principals, of Athena or of S3. A client is created once and kept while it is in use;
/// idle clients leave when there are too many or when they are too old.
/// </summary>
internal class ClientPool<TClient>(TClient defaultClient, Func<string, TClient>? factory, AthenaOptions options) : IDisposable
    where TClient : class, IDisposable
{
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private long _clock;
    private bool _disposed;

    /// <summary>Statements with a principal run with a client of their own.</summary>
    public bool HasFactory => factory is not null;

    /// <summary>
    /// Returns the client for <paramref name="principal"/>; it is not disposed before the lease is.
    /// </summary>
    public Lease Rent(string? principal)
    {
        if (principal is null || factory is null)
        {
            return new Lease(this, null, defaultClient);
        }

        Entry entry;

        lock (_entries)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_entries.TryGetValue(principal, out entry!)
                && options.PrincipalClientLifetime is { } lifetime
                && DateTime.UtcNow - entry.Created > lifetime)
            {
                // Its credentials may be about to expire: the statements that run keep it, new ones get a new client.
                Retire(principal, entry);
                entry = null!;
            }

            if (entry is null)
            {
                entry = new Entry(principal, new Lazy<TClient>(() => factory(principal)));
                _entries.Add(principal, entry);
            }

            entry.Leases++;
            entry.LastUsed = ++_clock;
            Trim();
        }

        try
        {
            // Outside of the lock: creating a client may call STS.
            return new Lease(this, entry, entry.Client.Value);
        }
        catch
        {
            lock (_entries)
            {
                entry.Leases--;

                // A failed attempt is not kept: the next request tries again.
                if (_entries.TryGetValue(principal, out var registered) && ReferenceEquals(registered, entry))
                {
                    _entries.Remove(principal);
                }
            }

            throw;
        }
    }

    public void Dispose()
    {
        lock (_entries)
        {
            _disposed = true;

            foreach (var entry in _entries.Values)
            {
                entry.Retired = true;
                DisposeClient(entry);
            }

            _entries.Clear();
        }
    }

    private void Return(Entry entry)
    {
        lock (_entries)
        {
            if (--entry.Leases == 0 && entry.Retired)
            {
                DisposeClient(entry);
            }
        }
    }

    // The clients that are in use stay, even when that is more than the limit.
    private void Trim()
    {
        while (_entries.Count > Math.Max(1, options.MaxPrincipalClients)
            && _entries.Values.Where(e => e.Leases == 0).MinBy(e => e.LastUsed) is { } idle)
        {
            Retire(idle.Principal, idle);
        }
    }

    private void Retire(string principal, Entry entry)
    {
        _entries.Remove(principal);
        entry.Retired = true;

        if (entry.Leases == 0)
        {
            DisposeClient(entry);
        }
    }

    private static void DisposeClient(Entry entry)
    {
        if (entry.Client is { IsValueCreated: true, Value: var client })
        {
            client.Dispose();
        }
    }

    private sealed class Entry(string principal, Lazy<TClient> client)
    {
        public string Principal { get; } = principal;

        public Lazy<TClient> Client { get; } = client;

        public DateTime Created { get; } = DateTime.UtcNow;

        public int Leases { get; set; }

        public long LastUsed { get; set; }

        public bool Retired { get; set; }
    }

    internal sealed class Lease : IDisposable
    {
        private readonly ClientPool<TClient> _pool;
        private Entry? _entry;

        internal Lease(ClientPool<TClient> pool, object? entry, TClient client)
        {
            _pool = pool;
            _entry = (Entry?)entry;
            Client = client;
        }

        public TClient Client { get; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _entry, null) is { } entry)
            {
                _pool.Return(entry);
            }
        }
    }
}

/// <summary>The Athena clients of the principals.</summary>
internal sealed class AthenaClientPool(IAmazonAthena defaultClient, IAthenaClientFactory? factory, AthenaOptions options)
    : ClientPool<IAmazonAthena>(defaultClient, factory is null ? null : factory.CreateClient, options);
