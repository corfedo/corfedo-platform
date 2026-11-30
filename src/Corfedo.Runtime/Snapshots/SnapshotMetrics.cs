using System.Diagnostics.Metrics;

namespace Corfedo.Runtime.Snapshots;

/// <summary>
/// Meter <c>Corfedo.Snapshots</c>, tagged only by store name. Hits are counted on per-processor stripes so the hit path does not
/// contend on one counter.
/// </summary>
internal sealed class SnapshotMetrics : IDisposable
{
    public const string MeterName = "Corfedo.Snapshots";
    // One cache line per stripe.
    private const int Stride = 8;
    private readonly Meter _meter = new(MeterName);
    private readonly long[] _hits = new long[Environment.ProcessorCount * Stride];
    private readonly KeyValuePair<string, object?> _store;
    private readonly Counter<long> _misses, _waits, _loads, _failures, _rejections, _evictions;
    private readonly Histogram<double> _duration;

    public SnapshotMetrics(string store, Func<int> queued, Func<long> bytes, Func<int> entries)
    {
        _store = new("store", store);
        _meter.CreateObservableCounter("corfedo.snapshots.hits", () => new Measurement<long>(_hits.Sum(), _store), description: "Requests served by a current value");
        _misses = _meter.CreateCounter<long>("corfedo.snapshots.misses", description: "Requests for a key without a value");
        _waits = _meter.CreateCounter<long>("corfedo.snapshots.waits", description: "Requests that waited for a value built after a change");
        _loads = _meter.CreateCounter<long>("corfedo.snapshots.loads", description: "Loads and refreshes started");
        _failures = _meter.CreateCounter<long>("corfedo.snapshots.failures", description: "Loads that failed");
        _rejections = _meter.CreateCounter<long>("corfedo.snapshots.rejections", description: "Requests refused at the pending-load bound or failed at the wait deadline");
        _evictions = _meter.CreateCounter<long>("corfedo.snapshots.evictions", description: "Values evicted to stay within the byte budget");
        _duration = _meter.CreateHistogram<double>("corfedo.snapshots.load.duration", "s", "Duration of loads and refreshes");
        _meter.CreateObservableGauge("corfedo.snapshots.queue", () => new Measurement<int>(queued(), _store), description: "Loads waiting for a slot");
        _meter.CreateObservableGauge("corfedo.snapshots.bytes", () => new Measurement<long>(bytes(), _store), "By", "Retained bytes");
        _meter.CreateObservableGauge("corfedo.snapshots.entries", () => new Measurement<int>(entries(), _store), description: "Keys held or loading");
    }

    public void Hit() => Interlocked.Increment(ref _hits[Thread.GetCurrentProcessorId() % Environment.ProcessorCount * Stride]);
    public void Miss() => _misses.Add(1, _store);
    public void Wait() => _waits.Add(1, _store);
    public void LoadStarted() => _loads.Add(1, _store);
    public void LoadCompleted(TimeSpan duration) => _duration.Record(duration.TotalSeconds, _store);
    public void Failed() => _failures.Add(1, _store);
    public void Rejected() => _rejections.Add(1, _store);
    public void Evicted() => _evictions.Add(1, _store);
    public void Dispose() => _meter.Dispose();
}
