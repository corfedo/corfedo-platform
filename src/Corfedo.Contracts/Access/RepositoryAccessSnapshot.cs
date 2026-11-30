using System.Text.Json.Serialization;

namespace Corfedo.Contracts.Access;

public sealed record RepositoryAccessSnapshot
{
    public required Guid TenantId { get; init; }
    public required Guid ActorId { get; init; }
    [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
    public required long RepositoryId { get; init; }
    public required string Name { get; init; }
    public required long RepositoryRevision { get; init; }
    public required long TenantAccessRevision { get; init; }
    public required long ActorSecurityRevision { get; init; }
    public required Corfedo.Contracts.Authorization.RepositoryPermissions Permissions { get; init; }
}
