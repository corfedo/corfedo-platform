using Corfedo.Channel.Integrations.Providers;
using Corfedo.Channel.Integrations.Sessions;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Execution;
using Corfedo.Work;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Corfedo.Channel.Integrations.Deliveries;

/// <summary>The lease of a delivery is no longer held by this process; another one may carry it.</summary>
public sealed class DeliveryLeaseLost(string message) : Exception(message);

/// <summary>
/// The registration of the delivery lease source (<see cref="IntegrationDeliveryLeases"/>) with the relay's policy: its lease duration, and a
/// handler that fails without recording its failure backing off as recorded failures do.
/// </summary>
public sealed class DeliverySource(IntegrationRelayOptions options)
{
    public LeaseSource<Guid> Source { get; } = IntegrationDeliveryLeases.Define(new()
    {
        Duration = options.Lease, FailureBackoff = Backoff.Exponential(options.FailureBackoff, options.MaximumFailureBackoff)
    });
}

/// <summary>
/// Delivers a claimed delivery's answer through its installation's provider (<see cref="IIntegrationProvider.Deliver"/>) while this process
/// holds its lease; Corfedo Work claims due deliveries up to <see cref="IntegrationRelayOptions.MaximumDeliveries"/>, renews the leases and
/// takes over those whose holder was lost. A delivery is claimed only while the change feed is fresh, since it reads its installation's
/// credential from it; otherwise it is given back for the poll interval without counting a failure. A delivery whose provider this process
/// has no implementation for ends as failed with <see cref="IntegrationErrorCodes.ProviderUnavailable"/>. A cancellation request of the lease
/// is the delivery's withdrawal: the delivery closes what the provider shows, and only shutdown stops it then; its guarded commits find a
/// lease lost meanwhile. A lost lease, a timeout or shutdown stop the delivery otherwise; another process takes it over. A delivery that fails
/// without recording its failure is given back as failed and retried after the failure backoff.
/// <para>
/// A delivery's messages to the provider are send steps (<see cref="Sends.SendSteps"/>). The start of the stream, the progress message, each
/// answer message and each uploaded file are sent at least once: the ID, or the count of answer messages, commits under the lease right
/// after the call. The message that the answer could not be delivered, and the note that an answer was withdrawn after its stream stopped,
/// are sent at most once per run. Edits, deletions and updates of a known stream repeat freely.
/// </para>
/// </summary>
public sealed class DeliveryHandler(IntegrationRelayOptions options, IEnumerable<IIntegrationProvider> providers, OperationInvoker destination,
    ChangeFeedClock feed, IHostApplicationLifetime lifetime, ILogger<DeliveryHandler> logger)
    : ILeaseHandler<Guid>
{
    public async ValueTask RunAsync(LeaseRun<Guid> run, CancellationToken cancellationToken)
    {
        if (!feed.IsFresh)
        {
            await run.ReleaseAsync(Due.After(options.Poll), cancellationToken: CancellationToken.None);
            return;
        }
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        try
        {
            // A withdrawal before the read is seen in the record; one after it reaches the delivery through the registration below.
            var record = await destination.InvokeSystemAsync(new ReadDelivery { TenantId = Guid.ParseExact(run.Partition!, "D"), RunId = run.Key },
                stopping.Token);
            if (record.Delivery.State != IntegrationDeliveryState.Open) return;
            if (providers.For(record.Provider) is not { } provider)
            {
                await EndUnavailableAsync(run.Lease, record, stopping.Token);
                return;
            }
            var delivery = provider.Deliver(run.Lease, record);
            // A withdrawal lets the delivery close what the provider shows; any other reason stops it at once.
            using var stopped = cancellationToken.Register(() =>
            {
                if (run.Hold.StopReason == LeaseStopReason.CancelRequested) delivery.Withdraw();
                else stopping.Cancel();
            });
            await delivery.RunAsync(stopping.Token);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (DeliveryLeaseLost lost) { logger.LogInformation("{Reason}", lost.Message); }
    }

    // The source sets no maximum takeovers: a delivery that keeps failing is ended by its recorded failures.
    public ValueTask ExhaustedAsync(LeaseRun<Guid> run, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Deliveries are never exhausted by Corfedo Work.");

    private async Task EndUnavailableAsync(Lease<Guid> lease, DeliveryRecord record, CancellationToken cancellationToken)
    {
        var delivery = record.Delivery;
        logger.LogWarning("The delivery of run {RunId} has provider {Provider}, which this process does not compose; the delivery fails.",
            delivery.RunId, record.Provider);
        var session = new IntegrationSessionKey
        {
            TenantId = delivery.TenantId, InstallationId = delivery.InstallationId, ChannelId = delivery.ExternalChannelId, ThreadId = delivery.ExternalThreadId
        };
        if (!await destination.InvokeSystemAsync(new EndDelivery
                { Session = session, InboundId = delivery.InboundId, Lease = lease, ErrorCode = IntegrationErrorCodes.ProviderUnavailable }, cancellationToken))
            throw new DeliveryLeaseLost($"The delivery of run {delivery.RunId} was taken over before it ended.");
    }
}
