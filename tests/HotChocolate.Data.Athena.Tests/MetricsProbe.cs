using System.Diagnostics.Metrics;

namespace HotChocolate.Data.Athena.Tests;

// Listens to the meter of the gateway. The meter is shared by every test of the process, so only what the code of the test that started
// the probe measures is kept: the listener runs on the thread of the measurement, and the flow of the test is what tells the tests apart.
internal sealed class MetricsProbe : IDisposable
{
    private static readonly AsyncLocal<MetricsProbe?> s_current = new();

    private readonly MeterListener _listener = new();
    private readonly List<Measurement> _all = [];

    private MetricsProbe()
    {
    }

    public sealed record Measurement(string Instrument, double Value, IReadOnlyDictionary<string, object?> Tags);

    public static MetricsProbe Start()
    {
        var probe = new MetricsProbe();

        s_current.Value = probe;
        probe._listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == AthenaDiagnostics.Name)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        probe._listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => probe.Add(instrument, value, tags));
        probe._listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => probe.Add(instrument, value, tags));
        probe._listener.Start();

        return probe;
    }

    public IReadOnlyList<Measurement> All
    {
        get
        {
            lock (_all)
            {
                return [.. _all];
            }
        }
    }

    public IReadOnlyList<Measurement> Of(string instrument) => [.. All.Where(m => m.Instrument == instrument)];

    public double Sum(string instrument) => Of(instrument).Sum(m => m.Value);

    public void Dispose() => _listener.Dispose();

    private void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (!ReferenceEquals(s_current.Value, this))
        {
            return;
        }

        var copy = new Dictionary<string, object?>();

        foreach (var tag in tags)
        {
            copy[tag.Key] = tag.Value;
        }

        lock (_all)
        {
            _all.Add(new Measurement(instrument.Name, value, copy));
        }
    }
}
