using Corfedo.Channel.Integrations.Deliveries;
using Corfedo.Channel.Integrations.Inbound.Processing;
using Corfedo.Channel.Integrations.Runs;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Context;
using Corfedo.Runtime.Scheduling;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Work;

namespace Corfedo.Channel.Integrations.Links;

/// <summary>
/// The rewrite of a link request's prompt, as the integrations role's subscription to link prompt updates: the integrations area publishes one
/// when a link completes, and a recorded prompt requests one due at its expiry (<see cref="RequestAsync"/>). An attempt runs for at most the
/// processing schedule's execution timeout; a transient failure is retried on its backoff, any other failure ends the job as failed. Rewriting
/// repeats no side effect: an update edits the recorded message, which repeats freely (<see cref="Sends.SendSteps"/>).
/// </summary>
public static class LinkPromptUpdates
{
    [Subscription(DeliverySubscriptions.Area)]
    public static readonly JobDefinition<IntegrationLinkPromptUpdate> Definition = EventSubscriptions.Define<IntegrationLinkPromptUpdate>(DeliverySubscriptions.Area,
        new()
        {
            Attempts = InboundProcessingSchedule.RetryDelays.Length + 1, Backoff = Backoff.Exponential(TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(2)),
            Timeout = InboundProcessingSchedule.ExecutionTimeout, RetryTimeouts = true
        });

    /// <summary>Requests the update of the link request's prompt at <paramref name="due"/> in the context's open transaction.</summary>
    public static async Task RequestAsync(CorfedoDbContext db, JobOperations jobs, IntegrationLinkPromptUpdate update, DateTimeOffset due,
        CancellationToken cancellationToken) =>
        await jobs.RequestAsync(db.Database.WorkTransaction(), Definition, update, Schedule.At(due), new() { Partition = PlatformJobs.Partition(update.TenantId) },
            cancellationToken);
}

public sealed class LinkPromptUpdateHandler(IntegrationRuns runs) : IEventHandler<IntegrationLinkPromptUpdate>
{
    public async ValueTask HandleAsync(IntegrationLinkPromptUpdate message, CancellationToken cancellationToken) =>
        await runs.UpdateLinkPromptAsync(message, cancellationToken);
}
