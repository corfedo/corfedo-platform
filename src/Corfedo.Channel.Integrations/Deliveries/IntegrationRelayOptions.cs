using Corfedo.Contracts.Configuration;

namespace Corfedo.Channel.Integrations.Deliveries;

/// <summary>
/// The policy of the delivery lease source every provider's relay shares (<c>Integrations:Relay</c>): the delivery lease, which Corfedo Work
/// renews every third of it, how often a delivery commits its cursor and progress, the pause before a watch continues and before a delivery
/// claimed while the change feed is stale is claimable again, the deliveries one process carries at once, and how a failed delivery is retried:
/// its next attempt waits the failure backoff, doubled after each further failure up to its maximum, and it is given up after the maximum
/// failures. Each provider's relay keeps its protocol's intervals and limits in its own section.
/// </summary>
public sealed record IntegrationRelayOptions : ISettings
{
    public static string Section => "Integrations:Relay";

    public TimeSpan Lease { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan Progress { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(1);
    public int MaximumDeliveries { get; init; } = 32;
    public TimeSpan FailureBackoff { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan MaximumFailureBackoff { get; init; } = TimeSpan.FromMinutes(10);
    public int MaximumFailures { get; init; } = 6;

    /// <summary>How long a delivery waits after its failed attempt number <paramref name="attempt"/>, counted from one.</summary>
    public TimeSpan BackoffAfter(int attempt) => TimeSpan.FromMilliseconds(
        Math.Min(FailureBackoff.TotalMilliseconds * Math.Pow(2, Math.Min(attempt - 1, 30)), MaximumFailureBackoff.TotalMilliseconds));

    public void Validate()
    {
        var minimumInterval = TimeSpan.FromMilliseconds(10);
        if (Lease < TimeSpan.FromMilliseconds(150) || Progress < TimeSpan.FromMilliseconds(50))
            throw new InvalidOperationException("Integrations:Relay needs a lease of at least 150 ms and a progress interval of at least 50 ms.");
        if (Poll < minimumInterval)
            throw new InvalidOperationException("Integrations:Relay needs a poll interval of at least 10 ms.");
        if (MaximumDeliveries is < 1 or > 1_000)
            throw new InvalidOperationException("Integrations:Relay:MaximumDeliveries is between 1 and 1000.");
        if (FailureBackoff < minimumInterval || MaximumFailureBackoff < FailureBackoff || MaximumFailureBackoff > TimeSpan.FromHours(1))
            throw new InvalidOperationException("Integrations:Relay needs a failure backoff of at least 10 ms and a maximum between it and an hour.");
        if (MaximumFailures is < 1 or > 100)
            throw new InvalidOperationException("Integrations:Relay:MaximumFailures is between 1 and 100.");
    }
}
