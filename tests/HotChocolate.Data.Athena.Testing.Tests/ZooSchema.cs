using HotChocolate.Data.Athena;
using HotChocolate.Data.Athena.Testing;
using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace HotChocolate.Data.Athena.Testing.Tests;

// What an application has: entities, a query type with resolvers that use the gateway, and a way to build the schema.
public class AnimalLog
{
    public string Id { get; set; } = string.Empty;

    public string? Species { get; set; }

    public string Zone { get; set; } = string.Empty;

    public int Age { get; set; }

    [AthenaColumn("logged_at")]
    public DateTimeOffset? LoggedAt { get; set; }
}

public class Keeper
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;
}

public class Query
{
    [UseFiltering]
    [UseSorting]
    public IExecutable<AnimalLog> GetAnimals(IResolverContext context, int? skip, int? take)
        => context.AthenaQuery<AnimalLog>("zoo_db.animals").Skip(skip).Take(take);

    public IExecutable<Keeper> GetKeepers(IResolverContext context)
        => context.AthenaQuery<Keeper>("zoo_db.keepers");
}

internal static class Zoo
{
    public static Task<IRequestExecutor> BuildAsync(
        FakeAthenaRunner fake,
        Action<AthenaOptions>? configure = null,
        FakeAthenaPlacement placement = FakeAthenaPlacement.InPlaceOfRunner,
        Action<IServiceCollection>? configureServices = null,
        Action<IRequestExecutorBuilder>? configureSchema = null)
    {
        var services = new ServiceCollection();

        services.AddAthenaGateway(o =>
        {
            o.MaxLimit = 500;
            configure?.Invoke(o);
        });
        services.AddFakeAthena(fake, placement);
        configureServices?.Invoke(services);

        var builder = services
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddFiltering()
            .AddSorting();

        configureSchema?.Invoke(builder);

        return builder.BuildRequestExecutorAsync().AsTask();
    }

    public static async Task<string> ExecuteAsync(IRequestExecutor executor, string query)
        => (await executor.ExecuteAsync(query)).ToJson();

    public static string? ErrorCode(string json)
        => System.Text.Json.JsonDocument.Parse(json).RootElement.TryGetProperty("errors", out var errors)
            ? errors[0].GetProperty("extensions").GetProperty("code").GetString()
            : null;
}

// A clock that moves when the test says so, and the timers that wait for it.
internal sealed class ManualTime : TimeProvider
{
    private readonly object _sync = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public int Pending
    {
        get
        {
            lock (_sync)
            {
                return _timers.Count(t => t.Due is not null);
            }
        }
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_sync)
        {
            return _now;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);

        lock (_sync)
        {
            _timers.Add(timer);
        }

        timer.Change(dueTime, period);

        return timer;
    }

    public void Advance(TimeSpan by)
    {
        List<ManualTimer> due;

        lock (_sync)
        {
            _now += by;
            due = _timers.Where(t => t.Due is { } at && at <= _now).ToList();

            foreach (var timer in due)
            {
                timer.Due = null;
            }
        }

        foreach (var timer in due)
        {
            timer.Fire();
        }
    }

    private sealed class ManualTimer(ManualTime owner, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset? Due { get; set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._sync)
            {
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
            }

            return true;
        }

        public void Fire() => callback(state);

        public void Dispose()
        {
            lock (owner._sync)
            {
                Due = null;
                owner._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();

            return ValueTask.CompletedTask;
        }
    }
}
