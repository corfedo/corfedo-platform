namespace Corfedo.Data.Execution;

public enum DatabaseAccessKind { Unspecified, Tenant, Identity, System, Migration }

public sealed record DatabaseAccessScope
{
    public DatabaseAccessKind Kind { get; set; }
    public Guid? TenantId { get; set; }
    public Guid? ActorId { get; set; }
}
