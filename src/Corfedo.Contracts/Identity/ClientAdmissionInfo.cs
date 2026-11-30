namespace Corfedo.Contracts.Identity;

/// <summary>Channel-local connection details for the admitted credential.</summary>
public sealed record ClientAdmissionInfo
{
    public required Guid ClientConnectionId { get; init; }
    public required string ClientId { get; init; }
    public required string Resource { get; init; }
    public required string Kind { get; init; }
    public required string ActorKind { get; init; }
    public string? Label { get; init; }
    public required bool DpopBound { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
}
