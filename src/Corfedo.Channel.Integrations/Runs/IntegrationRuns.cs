using System.Runtime.CompilerServices;
using Corfedo.Channel.Integrations.Inbound;
using Corfedo.Channel.Integrations.Inbound.Processing;
using Corfedo.Channel.Integrations.Installations;
using Corfedo.Channel.Integrations.Links;
using Corfedo.Channel.Integrations.Providers;
using Corfedo.Channel.Integrations.Sessions;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Snapshots;
using Microsoft.Extensions.DependencyInjection;
using Corfedo.Work;
using Microsoft.Extensions.Logging;

namespace Corfedo.Channel.Integrations.Runs;

/// <summary>
/// Processes inbound requests, rewrites link prompts and sends the notices of removed links through the provider they belong to
/// (<see cref="IIntegrationProvider"/>), and calls AI run operations for them as the integrations workload: a Direct caller asserting
/// <see cref="InvocationChannel.Integration"/> with the installation as credential and the provider as client, for the linked actor, with
/// the installation's selection and the fixed permissions of
/// the provider the actor's client name names. A request or link prompt of a provider this process does not compose fails with
/// <see cref="ProviderUnavailable"/>, which is not transient. Each authority is minted from the installation's credential read just before,
/// only while the installation is eligible, and is valid at most one unary lifetime from that read. A watch lives at most the stream lifetime
/// and is revalidated against the credential at the configured cadence. A repeated attempt reuses the inbound record's ID as the client
/// message ID, so AI API starts no second run.
/// </summary>
public sealed class IntegrationRuns(IServiceProvider services, IEnumerable<IIntegrationProvider> providers, OperationInvoker destination,
    SnapshotStore<Guid, IntegrationCredential> credentials, InvocationLifetimeOptions lifetime, TimeProvider time, ILogger<IntegrationRuns> logger)
    : IIntegrationAgentRuns
{
    private readonly IGateway _gateway = services.GetRequiredKeyedService<IGateway>(PlatformRole.Integrations);

    /// <summary>
    /// Processes a recorded request while <paramref name="lease"/> holds it; true when it waits for its session, or when the attempt no longer
    /// holds the lease.
    /// </summary>
    public async Task<bool> ProcessAsync(RecordedInboundRequest request, Lease<Guid> lease, CancellationToken cancellationToken) =>
        await providers.Require((IntegrationProvider)request.Provider).ProcessAsync(request, lease, cancellationToken);

    /// <summary>
    /// Tells the requester of a request whose processing gave up that it was not answered, and returns the failure's code: the provider's error
    /// code, <c>provider_unavailable</c> or <c>unexpected_error</c>. A failure to tell the requester is logged; the processing still ends with its
    /// own failure.
    /// </summary>
    public async Task<string> FailedAsync(RecordedInboundRequest request, Exception error, CancellationToken cancellationToken)
    {
        var provider = providers.For((IntegrationProvider)request.Provider);
        var code = error is ProviderUnavailable ? IntegrationErrorCodes.ProviderUnavailable : provider?.ErrorCode(error) ?? IntegrationErrorCodes.Unexpected;
        logger.LogWarning(error, "Processing {Provider} request {InboundId} gave up ({ErrorCode}).", request.Provider, request.InboundId, code);
        if (provider is null) return code;
        try { await provider.TellFailedAsync(request, cancellationToken); }
        catch (Exception telling) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(telling, "The requester of {Provider} request {InboundId} was not told that it failed.", request.Provider, request.InboundId);
        }
        return code;
    }

    /// <summary>Rewrites a link request's prompt through its installation's provider; a request that no longer exists changes nothing.</summary>
    public async Task UpdateLinkPromptAsync(IntegrationLinkPromptUpdate message, CancellationToken cancellationToken)
    {
        if (await destination.InvokeSystemAsync(new GetLinkPromptState { TenantId = message.TenantId, RequestId = message.RequestId }, cancellationToken)
            is { } request)
            await providers.Require(request.Provider).UpdateLinkPromptAsync(request, cancellationToken);
    }

    /// <summary>
    /// Tells the person of a removed link, through the installation's provider, that their Corfedo account is no longer linked: only while the
    /// integration answers and the person is not linked again, and at most once per removal.
    /// </summary>
    public async Task NotifyUnlinkedAsync(IntegrationAccountUnlinked message, CancellationToken cancellationToken)
    {
        if (await credentials.EligibleAsync(message.TenantId, message.InstallationId, cancellationToken) is not { } installation
            || await destination.InvokeSystemAsync(new FindRequester
            {
                TenantId = message.TenantId, InstallationId = message.InstallationId, ExternalUserId = message.ExternalUserId
            }, cancellationToken) is not null)
            return;
        await providers.Require(installation.Provider).NotifyUnlinkedAsync(installation, message.EventId, message.ExternalUserId,
            UnlinkNotices.Text(message.Cause), cancellationToken);
    }

    public async Task<StartAgentRunResponse> StartAsync(IntegrationActor actor, StartAgentRunRequest request, CancellationToken cancellationToken) =>
        await _gateway.InvokeAsync(request, await UnaryAsync(actor, cancellationToken), cancellationToken);

    public async Task<CancelAgentRunResponse> CancelAsync(IntegrationActor actor, Guid runId, CancellationToken cancellationToken) =>
        await _gateway.InvokeAsync(new CancelAgentRunRequest { RunId = runId }, await UnaryAsync(actor, cancellationToken), cancellationToken);

    public async Task<GetConversationResponse> GetConversationAsync(IntegrationActor actor, GetConversationRequest request, CancellationToken cancellationToken) =>
        await _gateway.InvokeAsync(request, await UnaryAsync(actor, cancellationToken), cancellationToken);

    public async IAsyncEnumerable<WatchAgentRunItem> WatchAsync(IntegrationActor actor, Guid runId, long? afterSequence,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var credential = await credentials.RequireAsync(actor.TenantId, actor.InstallationId, cancellationToken);
        var authority = Authority(actor, credential, lifetime.StreamDeadline(now, now + lifetime.MaximumStreamLifetime));
        await foreach (var item in ChannelStream.RunAsync(authority, lifetime, time,
                           stop => AgentRunWatchResumption.FollowAsync(_gateway, new WatchAgentRunRequest { RunId = runId, AfterSequence = afterSequence },
                               authority, time, stop),
                           async stop => await credentials.EligibleAsync(actor.TenantId, actor.InstallationId, stop) is not null, cancellationToken))
            yield return item;
    }

    private async Task<InvocationAuthority> UnaryAsync(IntegrationActor actor, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var credential = await credentials.RequireAsync(actor.TenantId, actor.InstallationId, cancellationToken);
        return Authority(actor, credential, now + lifetime.MaximumUnaryLifetime);
    }

    private InvocationAuthority Authority(IntegrationActor actor, IntegrationCredential credential, DateTimeOffset validUntil) => new()
    {
        Selection = credential.Selection, ContinuityId = actor.InstallationId, Permissions = providers.Named(actor.ClientName).Permissions, ValidUntil = validUntil,
        ActorId = actor.ActorId, TenantId = actor.TenantId,
        Provenance = new()
        {
            CorrelationId = Guid.NewGuid(), Channel = InvocationChannel.Integration, Origin = InvocationChannel.Integration,
            CredentialReference = actor.InstallationId, CredentialRevision = credential.Revision, ClientName = actor.ClientName
        }
    };
}
