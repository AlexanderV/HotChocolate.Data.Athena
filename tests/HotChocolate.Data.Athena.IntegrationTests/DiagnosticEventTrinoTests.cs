using Microsoft.Extensions.Options;

namespace HotChocolate.Data.Athena.IntegrationTests;

// HC-09: the cache of results and the single flight tell the listeners what they did with a real result
[Collection(TrinoCollection.Name)]
public class DiagnosticEventTrinoTests(TrinoFixture trino)
{
    private const string Sql = "SELECT id FROM memory.default.gadgets WHERE id <> 'g-9' ORDER BY id";

    [Fact]
    public async Task Identical_statements_that_run_together_are_one_statement_and_a_join_and_a_later_one_is_a_hit()
    {
        var events = new Recorder();
        var runner = new CachingAthenaQueryRunner(
            trino.Runner,
            Options.Create(new AthenaOptions { CacheDuration = TimeSpan.FromMinutes(1) }),
            listeners: [events]);
        var statement = new AthenaStatement(Sql, []);
        trino.Runner.Statements.Clear();

        var first = runner.ExecuteAsync(statement);
        var second = runner.ExecuteAsync(statement);
        var together = await Task.WhenAll(first, second);
        var later = await runner.ExecuteAsync(statement);

        Assert.Equal(Sql, Assert.Single(trino.Runner.Statements));
        Assert.Equal(["g-1", "g-2", "g-3", "g-4"], together[1].Rows.Select(r => r[0]));

        var joined = Assert.Single(events.Joined);
        Assert.Equal(2, joined.Waiters);
        Assert.Contains("<> ?", joined.Sql);
        Assert.DoesNotContain("g-9", joined.Sql);

        var hit = Assert.Single(events.Hits);
        Assert.True(later.FromCache);
        Assert.True(hit.Age >= TimeSpan.Zero);
    }

    private sealed class Recorder : AthenaDiagnosticEventListener
    {
        public List<AthenaFlightJoinedEvent> Joined { get; } = [];

        public List<AthenaCacheHitEvent> Hits { get; } = [];

        public override void FlightJoined(AthenaFlightJoinedEvent e)
        {
            lock (Joined)
            {
                Joined.Add(e);
            }
        }

        public override void CacheHit(AthenaCacheHitEvent e)
        {
            lock (Hits)
            {
                Hits.Add(e);
            }
        }
    }
}
