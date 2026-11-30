namespace Corfedo.Contracts.Access;

public sealed record PermissionCacheKey
{
    public required Guid TenantId { get; init; }
    public required Guid ActorId { get; init; }
    public required long TenantAccessRevision { get; init; }
    public required long ActorSecurityRevision { get; init; }
    public long CatalogueRevision { get; init; }

}
