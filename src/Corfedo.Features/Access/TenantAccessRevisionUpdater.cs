using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Corfedo.Data.Entities.System;

namespace Corfedo.Features.Access;

/// <summary>
/// Advances the locked tenant access revision with the change row naming the changed subject, and audits the change with the caller's source,
/// which a system writer such as SCIM provisioning passes explicitly.
/// </summary>
public sealed class TenantAccessRevisionUpdater(CorfedoDbContext db, AuditLog audit)
{
    public ValueTask AdvanceAsync(TenantAccessState access, AuditSource source, ChangeKind kind, Guid changed, params IEnumerable<AuditEntry> entries)
    {
        if (kind is not (ChangeKind.MemberAccess or ChangeKind.GroupAccess))
            throw new ArgumentException("Access revisions advance with a member or group change.", nameof(kind));
        access.Revision = checked(access.Revision + 1);
        foreach (var entry in entries) audit.Append(db, source, entry);
        ChangeFeed.Record(db, kind, access.TenantId, changed, access.Revision);
        return ValueTask.CompletedTask;
    }
}
