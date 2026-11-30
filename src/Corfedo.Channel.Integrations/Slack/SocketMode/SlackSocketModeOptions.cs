using Corfedo.Contracts.Configuration;
using Corfedo.Data.Entities.Integrations;

namespace Corfedo.Channel.Integrations.Slack.SocketMode;

/// <summary>
/// Socket Mode in the integrations role (<c>Integrations:Slack:SocketMode</c>): the slots held per app, the lease and its renewal, and the
/// backoff before a stopped or refused connection is opened again, doubling from <see cref="Reconnect"/> up to
/// <see cref="MaximumReconnect"/>.
/// </summary>
public sealed record SlackSocketModeOptions : ISettings
{
    public static string Section => "Integrations:Slack:SocketMode";

    public int Slots { get; init; } = 2;
    public TimeSpan Lease { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan Renew { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan Reconnect { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaximumReconnect { get; init; } = TimeSpan.FromMinutes(5);

    public TimeSpan Backoff(int failures) =>
        TimeSpan.FromMilliseconds(Math.Min(MaximumReconnect.TotalMilliseconds, Reconnect.TotalMilliseconds * Math.Pow(2, Math.Max(0, failures - 1))));

    public void Validate()
    {
        if (Slots is < 1 or > SlackSocketLease.MaximumSlots)
            throw new InvalidOperationException($"Integrations:Slack:SocketMode:Slots is between 1 and {SlackSocketLease.MaximumSlots}.");
        // A lease outlives at least two renewals, so one failed renewal does not lose it.
        if (Renew < TimeSpan.FromMilliseconds(50) || Lease < 2 * Renew)
            throw new InvalidOperationException("Integrations:Slack:SocketMode needs Renew of at least 50 ms and a lease of at least two renewals.");
        if (Reconnect < TimeSpan.FromMilliseconds(1) || MaximumReconnect < Reconnect)
            throw new InvalidOperationException("Integrations:Slack:SocketMode needs a positive reconnect backoff no longer than its maximum.");
    }
}
