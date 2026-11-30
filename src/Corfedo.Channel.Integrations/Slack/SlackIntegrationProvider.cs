using Corfedo.Channel.Integrations.Deliveries;
using Corfedo.Channel.Integrations.Inbound.Processing;
using Corfedo.Channel.Integrations.Installations;
using Corfedo.Channel.Integrations.Links;
using Corfedo.Channel.Integrations.Providers;
using Corfedo.Channel.Integrations.Sessions;
using Corfedo.Channel.Integrations.Slack.Inbound;
using Corfedo.Channel.Integrations.Slack.Relay;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Slack.Client;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Snapshots;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Corfedo.Channel.Integrations.Slack;

/// <summary>
/// Slack's part of Integration delivery: requests go to <see cref="SlackInbound"/>, link prompts to <see cref="SlackLinkPrompts"/> and
/// deliveries to <see cref="SlackRelayDelivery"/>, whose services the Slack relay composes. A withdrawn delivery's question title is cleared.
/// </summary>
public sealed class SlackIntegrationProvider(IServiceProvider services) : IIntegrationProvider
{
    public IntegrationProvider Provider => IntegrationProvider.Slack;
    public string ClientName => IntegrationProviders.Slack;
    public DelegatedPermissions Permissions => IntegrationPermissions.Chat;

    public async Task<bool> ProcessAsync(RecordedInboundRequest request, Lease<Guid> lease, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SlackInbound>().ProcessAsync(request, lease, cancellationToken);
    }

    public string? ErrorCode(Exception error) =>
        error is SlackCallFailure { ErrorCode: { Length: > 0 and <= IntegrationInboundRecord.MaximumFailureCodeLength } code } ? code : null;

    public async Task TellFailedAsync(RecordedInboundRequest request, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SlackInbound>().FailedAsync(request, cancellationToken);
    }

    public async Task UpdateLinkPromptAsync(LinkPromptState request, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SlackLinkPrompts>().UpdateAsync(request, cancellationToken);
    }

    public async Task NotifyUnlinkedAsync(IntegrationCredential installation, Guid eventId, string externalUserId, string text,
        CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SlackLinkPrompts>().NotifyUnlinkedAsync(installation, eventId, externalUserId, text, cancellationToken);
    }

    public IProviderDelivery Deliver(Lease<Guid> lease, DeliveryRecord record) => new SlackRelayDelivery(lease, record,
        services.GetRequiredService<IntegrationRelayOptions>(), services.GetRequiredService<SlackRelayOptions>(), services.GetRequiredService<SlackWebApi>(),
        services.GetRequiredService<IIntegrationAgentRuns>(), services.GetRequiredService<OperationInvoker>(),
        services.GetRequiredService<SnapshotStore<Guid, IntegrationCredential>>(), services.GetRequiredService<HostingOptions>(),
        services.GetRequiredService<TimeProvider>(), services.GetRequiredService<ILogger<SlackRelayDelivery>>());

    public async Task ClearWithdrawnAsync(CorfedoDbContext db, IReadOnlyList<Guid> runIds, CancellationToken cancellationToken) =>
        await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE channels.slack_deliveries SET "Title" = NULL WHERE "RunId" = ANY({runIds.ToArray()})""",
            cancellationToken);
}
