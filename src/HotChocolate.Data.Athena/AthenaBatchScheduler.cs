using System.Diagnostics;
using GreenDonut;

namespace HotChocolate.Data.Athena;

/// <summary>
/// Starts the query of a relation once its batch of keys has stopped growing. The dispatcher of the
/// execution engine settles within microseconds, which fits in-memory lookups: a resolver that is a
/// little late gets a batch of its own, and with Athena that is one more paid query.
/// </summary>
internal sealed class AthenaBatchScheduler(TimeSpan window) : IBatchScheduler
{
    // A batch that keeps growing is not held back forever.
    private const int MaxWindows = 25;

    public void Schedule(Batch batch) => _ = DispatchWhenSettledAsync(batch);

    private async Task DispatchWhenSettledAsync(Batch batch)
    {
        if (window > TimeSpan.Zero)
        {
            var started = Stopwatch.GetTimestamp();
            int size;

            do
            {
                size = batch.Size;
                await Task.Delay(window).ConfigureAwait(false);
            }
            while (batch.Size != size && Stopwatch.GetElapsedTime(started) < window * MaxWindows);
        }

        await batch.DispatchAsync().ConfigureAwait(false);
    }
}
