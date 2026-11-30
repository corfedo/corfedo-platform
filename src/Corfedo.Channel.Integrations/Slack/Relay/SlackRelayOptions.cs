using Corfedo.Contracts.Configuration;

namespace Corfedo.Channel.Integrations.Slack.Relay;

/// <summary>
/// The Slack relay's intervals and limits (<c>Integrations:Slack:Relay</c>); the delivery lease, progress, poll, capacity and failure policy
/// are the shared relay's (<see cref="Deliveries.IntegrationRelayOptions"/>). The interval between stream appends, when a stream switches to a
/// progress message (Slack ends a stream 10 minutes after it started and at 12,000 characters), the characters of one answer message (Slack
/// allows 12,000 across a message's Markdown), the spacing of session status changes and progress message updates, and the refresh of
/// <c>processing</c> (Slack clears it after an hour).
/// </summary>
public sealed record SlackRelayOptions : ISettings
{
    public static string Section => "Integrations:Slack:Relay";

    public const int StreamCharacterLimit = 12_000, MessageCharacterLimit = 12_000;
    public static readonly TimeSpan StreamLifetime = TimeSpan.FromMinutes(10);

    public TimeSpan Append { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan StreamSwitch { get; init; } = TimeSpan.FromMinutes(8);
    public int StreamSwitchCharacters { get; init; } = 11_000;
    public int MessageCharacters { get; init; } = MessageCharacterLimit;
    public TimeSpan Status { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan StatusRefresh { get; init; } = TimeSpan.FromMinutes(30);
    public TimeSpan Update { get; init; } = TimeSpan.FromSeconds(3);

    public void Validate()
    {
        var minimumInterval = TimeSpan.FromMilliseconds(10);
        if (Append < minimumInterval || Status < minimumInterval || Update < minimumInterval)
            throw new InvalidOperationException("Integrations:Slack:Relay needs append, status and update intervals of at least 10 ms.");
        // The notes that end a stream fit within Slack's limits after the switch.
        if (StreamSwitch < TimeSpan.FromMilliseconds(1) || StreamSwitch > StreamLifetime - TimeSpan.FromMinutes(1)
            || StreamSwitchCharacters is < 1 or > StreamCharacterLimit - 500)
            throw new InvalidOperationException("Integrations:Slack:Relay switches a stream at least a minute and 500 characters before Slack's stream limits.");
        if (MessageCharacters is < 500 or > MessageCharacterLimit)
            throw new InvalidOperationException("Integrations:Slack:Relay:MessageCharacters is between 500 and Slack's 12,000.");
        if (StatusRefresh <= Status || StatusRefresh > TimeSpan.FromMinutes(50))
            throw new InvalidOperationException("Integrations:Slack:Relay refreshes processing after the status spacing and within 50 minutes.");
    }
}
