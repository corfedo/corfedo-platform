using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Groups;

/// <summary>What deleting a group removed with it.</summary>
public sealed record GroupRemoved
{
    public required int Members { get; init; }
    public required int TenantRoles { get; init; }
    public required int RepositoryBindings { get; init; }
}

/// <summary>
/// Deletes a group: its tenant roles, repository roles, members, claim values and pending handover go with it, and the group row is marked
/// deleted. The <c>group.deleted</c> entry references the managing directory of a directory group, whoever deletes it. The caller holds the
/// tenant access lock in its transaction, applies its own permission checks and saves.
/// </summary>
public sealed class GroupRemoval(CorfedoDbContext db, TenantAccessRevisionUpdater revisions)
{
    public async Task<GroupRemoved> RemoveAsync(TenantAccessState access, Group group, AuditSource source, CancellationToken cancellationToken)
    {
        var bindings = await GroupAdministration.BindingsAsync(db, group.GroupId, cancellationToken);
        var members = await db.GroupMembers.Where(x => x.GroupId == group.GroupId).Select(x => x.ActorId).ToListAsync(cancellationToken);
        // The authorization snapshot reads grants without joining groups, so the group's grants and members go with it.
        await db.GroupGrants.Where(x => x.GroupId == group.GroupId).ExecuteDeleteAsync(cancellationToken);
        await db.RepositoryGroupGrants.Where(x => x.GroupId == group.GroupId).ExecuteDeleteAsync(cancellationToken);
        await db.GroupMembers.Where(x => x.GroupId == group.GroupId).ExecuteDeleteAsync(cancellationToken);
        await db.GroupClaimValues.Where(x => x.GroupId == group.GroupId).ExecuteDeleteAsync(cancellationToken);
        await db.ScimGroupHandovers.Where(x => x.GroupId == group.GroupId).ExecuteDeleteAsync(cancellationToken);
        group.IsDeleted = true;
        group.Revision = checked(group.Revision + 1);
        var removed = new GroupRemoved { Members = members.Count, TenantRoles = bindings.TenantRoles.Count, RepositoryBindings = bindings.Repositories.Count };
        var entry = AuditActions.GroupDeleted.For(AuditRef.Group(group.GroupId, group.Name), new()
        {
            Members = removed.Members, TenantRoles = removed.TenantRoles, RepositoryBindings = removed.RepositoryBindings
        });
        if (group.SourceDirectoryId is { } directory)
            entry = entry.With(AuditReferenceRole.Directory, await (from row in db.ScimDirectories
                                                                    join connection in db.SignInConnections on row.ConnectionId equals connection.ConnectionId
                                                                    where row.DirectoryId == directory
                                                                    select AuditRef.ScimDirectory(row.DirectoryId, connection.Name)).SingleAsync(cancellationToken));
        await revisions.AdvanceAsync(access, source, ChangeKind.GroupAccess, group.GroupId, entry);
        GroupAdministration.AnnounceMembers(db, access, members);
        return removed;
    }
}
