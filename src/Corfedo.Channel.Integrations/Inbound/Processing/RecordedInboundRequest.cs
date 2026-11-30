using Corfedo.Contracts.Integrations;

namespace Corfedo.Channel.Integrations.Inbound.Processing;

/// <summary>A recorded inbound request as its processing reads it: the record's identity and provider, tenant and installation, and the request body.</summary>
public sealed record RecordedInboundRequest
{
    public required Guid InboundId { get; init; }
    public required Guid AppId { get; init; }
    public required IntegrationProviderKind Provider { get; init; }
    public required IntegrationInboundKind Kind { get; init; }
    public Guid? TenantId { get; init; }
    public Guid? InstallationId { get; init; }
    public required string Payload { get; init; }
}
