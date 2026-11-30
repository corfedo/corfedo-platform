namespace Corfedo.Data.Entities.Catalog;

public sealed class RepositoryActorGrant
{
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    public Guid ActorId { get; set; }
    public RepositoryRole Role { get; set; }
}

public sealed class RepositoryGroupGrant
{
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    public Guid GroupId { get; set; }
    public RepositoryRole Role { get; set; }
}

// A named repository set: the personal context of ActorId, or a workspace context when ActorId is null.
public sealed class SavedRepositoryContext
{
    public const int MaximumNameLength = 200;
    public const int MaximumDescriptionLength = 500;

    public Guid ContextId { get; set; }
    public Guid TenantId { get; set; }
    public Guid? ActorId { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ChangedAt { get; set; }
    public long Revision { get; set; } = 1;
}

public sealed class SavedContextRepository
{
    public Guid TenantId { get; set; }
    public Guid ContextId { get; set; }
    public long RepositoryId { get; set; }
}
