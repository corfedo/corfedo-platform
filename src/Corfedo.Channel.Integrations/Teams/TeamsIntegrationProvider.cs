using Corfedo.Channel.Integrations.Deliveries;
using Corfedo.Channel.Integrations.Inbound.Processing;
using Corfedo.Channel.Integrations.Links;
using Corfedo.Channel.Integrations.Providers;
using Corfedo.Channel.Integrations.Sessions;
using Corfedo.Channel.Integrations.Teams.Inbound;
using Corfedo.Channel.Integrations.Installations;
using Corfedo.Channel.Integrations.Teams.Credentials;
using Corfedo.Channel.Integrations.Teams.Relay;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Snapshots;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Teams.Client;
using Corfedo.Runtime.Execution;
using Corfedo.Work;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Corfedo.Channel.Integrations.Teams;

/// <summary>
/// Teams' part of Integration delivery: activities go to <see cref="TeamsInbound"/>, link prompts to <see cref="TeamsLinkPrompts"/> and
/// deliveries to <see cref="TeamsRelayDelivery"/>. Teams' records hold no conversation content.
/// </summary>
public sealed class TeamsIntegrationProvider(IServiceProvider services) : IIntegrationProvider
{
    public IntegrationProvider Provider => IntegrationProvider.Teams;
    public string ClientName => IntegrationProviders.Teams;
    public DelegatedPermissions Permissions => IntegrationPermissions.Chat;

    public async Task<bool> ProcessAsync(RecordedInboundRequest request, Lease<Guid> lease, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<TeamsInbound>().ProcessAsync(request, lease, cancellationToken);
    }

    public string? ErrorCode(Exception error) => error switch
    {
        TeamsRefusal { Code: { Length: > 0 and <= IntegrationInboundRecord.MaximumFailureCodeLength } code } => code,
        TeamsRefusal refusal => "http_" + (int)refusal.Status,
        TeamsEntraFailure { Code: { Length: > 0 and <= IntegrationInboundRecord.MaximumFailureCodeLength } code } => code,
        _ => null
    };

    public async Task TellFailedAsync(RecordedInboundRequest request, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TeamsInbound>().FailedAsync(request, cancellationToken);
    }

    public async Task UpdateLinkPromptAsync(LinkPromptState request, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TeamsLinkPrompts>().UpdateAsync(request, cancellationToken);
    }

    public async Task NotifyUnlinkedAsync(IntegrationCredential installation, Guid eventId, string externalUserId, string text,
        CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TeamsLinkPrompts>().NotifyUnlinkedAsync(installation, eventId, externalUserId, text, cancellationToken);
    }

    public IProviderDelivery Deliver(Lease<Guid> lease, DeliveryRecord record) => new TeamsRelayDelivery(lease, record,
        services.GetRequiredService<IntegrationRelayOptions>(), services.GetRequiredService<TeamsRelayOptions>(), services.GetRequiredService<TeamsConnector>(),
        services.GetRequiredService<TeamsAppTokens>(), services.GetRequiredService<IIntegrationAgentRuns>(), services.GetRequiredService<OperationInvoker>(),
        services.GetRequiredService<SnapshotStore<Guid, IntegrationCredential>>(), services.GetRequiredService<HostingOptions>(),
        services.GetRequiredService<TimeProvider>(), services.GetRequiredService<ILogger<TeamsRelayDelivery>>());

    public Task ClearWithdrawnAsync(CorfedoDbContext db, IReadOnlyList<Guid> runIds, CancellationToken cancellationToken) => Task.CompletedTask;
}
