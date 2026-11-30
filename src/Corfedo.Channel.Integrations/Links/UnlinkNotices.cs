using Corfedo.Channel.Integrations.Deliveries;
using Corfedo.Channel.Integrations.Inbound.Processing;
using Corfedo.Channel.Integrations.Runs;
using Corfedo.Contracts.Integrations;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Work;

namespace Corfedo.Channel.Integrations.Links;

/// <summary>
/// The private message that tells a person in the provider that their Corfedo account is no longer linked, as the integrations role's
/// subscription to removed links. Nothing is sent once the person is linked again or the integration no longer answers.
/// <para>
/// Send step: the notice, at most once per removal, keyed by the event's ID (<see cref="Sends.SendSteps"/>). A notice the provider did not
/// take for a transient reason is retried on the backoff; one it refuses, or whose outcome is unknown, is not sent again.
/// </para>
/// </summary>
public static class UnlinkNotices
{
    public const string PersonText = "Your Corfedo account is no longer linked. Send me a message to link it again.";
    public const string AdministratorText = "An administrator unlinked your Corfedo account. Send me a message to link it again.";
    public const string MembershipText = "Your Corfedo account is no longer linked because you are no longer a member of its Corfedo workspace. "
        + "Ask a Corfedo administrator if you still need access.";

    [Subscription(DeliverySubscriptions.Area)]
    public static readonly JobDefinition<IntegrationAccountUnlinked> Definition = EventSubscriptions.Define<IntegrationAccountUnlinked>(DeliverySubscriptions.Area,
        new()
        {
            Attempts = InboundProcessingSchedule.RetryDelays.Length + 1, Backoff = Backoff.Exponential(TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(2)),
            Timeout = InboundProcessingSchedule.ExecutionTimeout, RetryTimeouts = true
        });

    public static string Text(IntegrationUnlinkCause cause) => cause switch
    {
        IntegrationUnlinkCause.Administrator => AdministratorText,
        IntegrationUnlinkCause.MembershipEnded => MembershipText,
        _ => PersonText
    };
}

public sealed class UnlinkNoticeHandler(IntegrationRuns runs) : IEventHandler<IntegrationAccountUnlinked>
{
    public async ValueTask HandleAsync(IntegrationAccountUnlinked message, CancellationToken cancellationToken) =>
        await runs.NotifyUnlinkedAsync(message, cancellationToken);
}
