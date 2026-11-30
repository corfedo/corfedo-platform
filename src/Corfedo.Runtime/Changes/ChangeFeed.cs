using Corfedo.Data.Context;
using Corfedo.Data.Entities.System;

namespace Corfedo.Runtime.Changes;

/// <summary>Adds a change announcement to the operation's own context; it commits or rolls back with the change.</summary>
public static class ChangeFeed
{
    public static void Record(CorfedoDbContext db, ChangeKind kind, Guid? tenantId, string? key, long revision)
    {
        if (!Enum.IsDefined(kind) || tenantId == Guid.Empty || revision < 0 || key is { Length: 0 or > 128 })
            throw new ArgumentException("A change requires a defined kind, valid identity and nonnegative revision.");
        db.ChangeFeed.Add(new() { Kind = kind, TenantId = tenantId, Key = key, Revision = revision });
    }

    public static void Record(CorfedoDbContext db, ChangeKind kind, Guid? tenantId, Guid key, long revision) =>
        Record(db, kind, tenantId, key.ToString("D"), revision);

    public static void Repository(CorfedoDbContext db, ChangeKind kind, Guid tenantId, long? repositoryId, long revision) =>
        Record(db, kind, tenantId, repositoryId?.ToString(System.Globalization.CultureInfo.InvariantCulture), revision);
}
