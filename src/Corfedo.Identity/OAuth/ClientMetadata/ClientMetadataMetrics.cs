using System.Diagnostics.Metrics;

namespace Corfedo.Identity.OAuth.ClientMetadata;

/// <summary>
/// Meter <c>Corfedo.ClientMetadata</c>: document resolution at the issuer. Failures are tagged by <see cref="FetchFailure"/> only; client IDs
/// are never tags. The row count is the value maintenance last observed.
/// </summary>
public sealed class ClientMetadataMetrics : IDisposable
{
    public const string MeterName = "Corfedo.ClientMetadata";
    private readonly Meter _meter = new(MeterName);
    private readonly Counter<long> _misses, _fetches, _failures, _created, _retired;
    private long _applications = -1;

    public ClientMetadataMetrics()
    {
        _misses = _meter.CreateCounter<long>("corfedo.client_metadata.cache_misses", description: "Resolutions of a client without a current document");
        _fetches = _meter.CreateCounter<long>("corfedo.client_metadata.fetches", description: "Document fetches started");
        _failures = _meter.CreateCounter<long>("corfedo.client_metadata.failures", description: "Resolutions that could not use a document, by reason");
        _created = _meter.CreateCounter<long>("corfedo.client_metadata.created", description: "Applications materialized for new client IDs");
        _retired = _meter.CreateCounter<long>("corfedo.client_metadata.retired", description: "Unused applications deleted by maintenance");
        _meter.CreateObservableGauge("corfedo.client_metadata.applications", Applications, description: "Metadata document applications at the last maintenance run");
    }

    public void Missed() => _misses.Add(1);
    public void Fetched() => _fetches.Add(1);
    public void Failed(FetchFailure reason) => _failures.Add(1, new KeyValuePair<string, object?>("reason", Reason(reason)));
    public void Created() => _created.Add(1);
    public void Retired(int count)
    {
        if (count > 0) _retired.Add(count);
    }
    public void Observed(long applications) => Interlocked.Exchange(ref _applications, applications);

    private IEnumerable<Measurement<long>> Applications() =>
        Interlocked.Read(ref _applications) is >= 0 and var value ? [new(value)] : [];

    private static string Reason(FetchFailure reason) => reason switch
    {
        FetchFailure.RateLimited => "rate_limited", FetchFailure.BlockedAddress => "blocked_address", FetchFailure.Network => "network",
        FetchFailure.Timeout => "timeout", FetchFailure.Status => "status", FetchFailure.ContentType => "content_type",
        FetchFailure.TooLarge => "too_large", FetchFailure.ClientIdMismatch => "client_id_mismatch", _ => "invalid_document"
    };

    public void Dispose() => _meter.Dispose();
}
