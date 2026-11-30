using Corfedo.Contracts.Ai;

namespace Corfedo.Channel.Integrations.Sessions;

/// <summary>The linked actor an integration acts for, through its installation, with the provider's client name.</summary>
public sealed record IntegrationActor
{
    public required Guid TenantId { get; init; }
    public required Guid InstallationId { get; init; }
    public required Guid ActorId { get; init; }
    public required string ClientName { get; init; }
}

/// <summary>
/// AI run operations an integration calls as its linked actor. The host composes each authority from the installation's credential while it
/// is eligible, and fails with <c>Unauthenticated</c> otherwise.
/// </summary>
public interface IIntegrationAgentRuns
{
    Task<StartAgentRunResponse> StartAsync(IntegrationActor actor, StartAgentRunRequest request, CancellationToken cancellationToken);
    Task<CancelAgentRunResponse> CancelAsync(IntegrationActor actor, Guid runId, CancellationToken cancellationToken);
    IAsyncEnumerable<WatchAgentRunItem> WatchAsync(IntegrationActor actor, Guid runId, long? afterSequence, CancellationToken cancellationToken);
    Task<GetConversationResponse> GetConversationAsync(IntegrationActor actor, GetConversationRequest request, CancellationToken cancellationToken);
}
