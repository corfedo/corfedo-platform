namespace Corfedo.Channel.Api;

public sealed record ConnectionInfo
{
    public required Guid TenantId { get; init; }
    public required Guid ActorId { get; init; }
    public required Guid ClientConnectionId { get; init; }
    public required string ClientId { get; init; }
    public required string Resource { get; init; }
    public required string Kind { get; init; }
    public required string ActorKind { get; init; }
    public string? Label { get; init; }
    public required bool DpopBound { get; init; }
    public required ConnectionPermissions Permissions { get; init; }
    public required ConnectionRepositorySelection RepositorySelection { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
}

public sealed record ConnectionPermissions
{
    public required IReadOnlyList<string> Repository { get; init; }
    public required IReadOnlyList<string> Tenant { get; init; }
}

public enum ConnectionSelectionMode { All, Only }

public sealed record ConnectionRepositorySelection
{
    public required ConnectionSelectionMode Mode { get; init; }
    public required int Count { get; init; }
}
