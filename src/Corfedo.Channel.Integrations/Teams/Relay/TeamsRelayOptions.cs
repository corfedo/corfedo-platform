using Corfedo.Contracts.Configuration;

namespace Corfedo.Channel.Integrations.Teams.Relay;

/// <summary>
/// The Teams relay's intervals and limits (<c>Integrations:Teams:Relay</c>); the delivery lease, progress, poll, capacity and failure policy
/// are the shared relay's (<see cref="Deliveries.IntegrationRelayOptions"/>). The spacing of requests in a conversation, which is also the
/// interval between stream updates (Teams limits requests per conversation, across every stream and message in it), when a stream switches to
/// a progress message (Teams closes a stream 10 minutes after it opened), after how long an unchanged informative update is sent again
/// (Teams reports a stopped stream only by refusing its next request, and Microsoft 365 Copilot ends a stream with no update for 45
/// seconds), the size of one answer message in UTF-16 bytes (Teams accepts about 100 KB with its entities) and the spacing of progress
/// message edits.
/// </summary>
public sealed record TeamsRelayOptions : ISettings
{
    public static string Section => "Integrations:Teams:Relay";

    public const int MessageByteLimit = 100 * 1024;
    public static readonly TimeSpan StreamLifetime = TimeSpan.FromMinutes(10);

    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan StreamSwitch { get; init; } = TimeSpan.FromMinutes(8);
    public TimeSpan StreamRepeat { get; init; } = TimeSpan.FromSeconds(10);
    public int MessageBytes { get; init; } = 80 * 1024;
    public TimeSpan Update { get; init; } = TimeSpan.FromSeconds(3);

    public void Validate()
    {
        var minimumInterval = TimeSpan.FromMilliseconds(10);
        if (Interval < minimumInterval || Update < minimumInterval)
            throw new InvalidOperationException("Integrations:Teams:Relay needs request and update intervals of at least 10 ms.");
        // The relay checks once per request interval whether a repeat is due, so a repeat follows the last update within both intervals.
        if (StreamRepeat < Interval || StreamRepeat + Interval > TimeSpan.FromSeconds(40))
            throw new InvalidOperationException(
                "Integrations:Teams:Relay repeats an unchanged stream update after at least the request interval, and both intervals together are at most 40 seconds.");
        // The final message that closes a stream is sent before Teams closes it.
        if (StreamSwitch < TimeSpan.FromMilliseconds(1) || StreamSwitch > StreamLifetime - TimeSpan.FromMinutes(1))
            throw new InvalidOperationException("Integrations:Teams:Relay switches a stream at least a minute before Teams closes it.");
        // Entities, such as citations, take the rest of a message.
        if (MessageBytes is < 4 * 1024 or > MessageByteLimit - 10 * 1024)
            throw new InvalidOperationException("Integrations:Teams:Relay:MessageBytes is between 4 KB and 90 KB.");
    }
}
