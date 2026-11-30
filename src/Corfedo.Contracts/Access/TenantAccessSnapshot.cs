using Corfedo.Contracts.Authorization;
using MessagePack;

namespace Corfedo.Contracts.Access;

[MessagePackObject]
public sealed record TenantAccessSnapshot
{
    [Key(0)] public required Guid TenantId { get; init; }
    [Key(1)] public required Guid ActorId { get; init; }
    [Key(2)] public required long TenantAccessRevision { get; init; }
    [Key(3)] public required long ActorSecurityRevision { get; init; }
    [Key(4)] public required TenantPermissions Permissions { get; init; }
    [Key(5)] public required string TenantName { get; init; }
}
