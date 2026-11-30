using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Authorization;
using MessagePack;

namespace Corfedo.Contracts.Identity;

/// <summary>Own lists the caller's connections; Tenant lists every connection in the tenant and requires access management.</summary>
public enum ClientConnectionScope { Own, Tenant }

public enum ClientConnectionType { Interactive, ApiKey }
public enum ClientConnectionActorKind { User, ServiceAccount }

public enum ClientConnectionStatus { Active, Revoked, Expired }

[Operation("identity.client_connections.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.None)]
[MessagePackObject]
public sealed record ListClientConnectionsRequest : IOperation<ListClientConnectionsResponse>
{
    [Key(0)] public ClientConnectionScope Scope { get; init; } = ClientConnectionScope.Own;
    [Key(1)] public ClientConnectionType? Kind { get; init; }
    [Key(2)] public Guid? ActorId { get; init; }
    [Key(3)] public int Limit { get; init; } = 50;
    [Key(4)] public string? Cursor { get; init; }

    public void Validate()
    {
        if (!Enum.IsDefined(Scope) || (Kind is { } kind && !Enum.IsDefined(kind)) || ActorId == Guid.Empty || Limit is < 1 or > 100 || Cursor is { Length: 0 or > 4096 })
            throw new OperationFailure(FailureCode.InvalidArgument, "A connection page requires a scope, a limit of 1–100 and a valid optional cursor.");
    }
}

/// <summary>Display data for one connection, including public key identifiers. It carries no private credential or token data.</summary>
[MessagePackObject]
public sealed record ClientConnectionSummary
{
    [Key(0)] public required Guid ClientConnectionId { get; init; }
    [Key(1)] public required Guid ActorId { get; init; }
    [Key(2)] public required string ClientId { get; init; }
    [Key(3)] public required string Resource { get; init; }
    [Key(4)] public required ClientConnectionType Kind { get; init; }
    [Key(5)] public required ClientConnectionActorKind ActorKind { get; init; }
    [Key(6)] public string? Label { get; init; }
    [Key(7)] public required IReadOnlyList<string> KeyIds { get; init; }
    [Key(8)] public required Guid CreatedByActorId { get; init; }
    [Key(9)] public required ClientConnectionRepositorySelection RepositorySelection { get; init; }
    /// <summary>The Corfedo scopes the connection may use, from <see cref="ClientScopes"/>.</summary>
    [Key(10)] public required IReadOnlyList<string> Capabilities { get; init; }
    [Key(11)] public required ClientConnectionStatus Status { get; init; }
    [Key(12)] public required DateTimeOffset CreatedAt { get; init; }
    [Key(13)] public DateTimeOffset? ExpiresAt { get; init; }
    [Key(14)] public DateTimeOffset? LastUsedAt { get; init; }
    [Key(15)] public required long Revision { get; init; }
    /// <summary>An interactive connection's client name: the catalogue name of its client ID, else the name its metadata document gives.</summary>
    [Key(16)] public string? ClientName { get; init; }
    /// <summary>An API key's allowed networks in canonical form; null when only the workspace allowlist applies.</summary>
    [Key(17)] public IReadOnlyList<string>? Networks { get; init; }
}

[MessagePackObject]
public sealed record ListClientConnectionsResponse
{
    [Key(0)] public required IReadOnlyList<ClientConnectionSummary> Connections { get; init; }
    [Key(1)] public string? NextCursor { get; init; }
}

/// <summary>Revokes one connection and every credential issued under it. The owner or an access manager may revoke it.</summary>
[Operation("identity.client_connections.revoke", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.None, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record RevokeClientConnectionRequest : IOperation<RevokeClientConnectionResponse>
{
    [Key(0)] public required Guid ClientConnectionId { get; init; }

    public void Validate()
    {
        if (ClientConnectionId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A connection is required.");
    }
}

/// <summary>Revoked is false when the connection was already revoked and nothing changed.</summary>
[MessagePackObject]
public sealed record RevokeClientConnectionResponse
{
    [Key(0)] public required Guid ClientConnectionId { get; init; }
    [Key(1)] public required bool Revoked { get; init; }
    [Key(2)] public required long Revision { get; init; }
}

[MessagePackObject]
public sealed record ClientConnectionRepositorySelection
{
    [Key(0)] public required ResourceSelectionMode Mode { get; init; }
    [Key(1)] public required int Count { get; init; }
}
