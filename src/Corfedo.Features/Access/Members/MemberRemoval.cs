using Corfedo.Contracts.Access;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Repositories.Catalogue;
using Corfedo.Identity.ClientConnections;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;
using Corfedo.Runtime.Scheduling.Events;

namespace Corfedo.Features.Access.Members;

/// <summary>
/// Removes a member from the workspace: the actor's group memberships, repository grants, tenant roles and personal saved contexts there,
/// and its credentials and consents in the workspace. The membership row is marked removed rather than deleted, because conversations and
/// other history reference it; its local state and managing directory stay. The member's search history stays until retention expires it.
/// <see cref="MembershipRemoved"/> lets other areas remove the member's state in the workspace, such as external account links. The caller
/// holds the tenant access lock in its transaction, saves and applies the administrator safeguard where it applies.
/// </summary>
public sealed class MemberRemoval(CorfedoDbContext db, TenantAccessRevisionUpdater revisions, PlatformEvents events, MemberCredentialRemoval credentials,
    TimeProvider time)
{
    /// <summary>Removes <paramref name="member"/>; <paramref name="reference"/> adds a reference to the <c>membership.removed</c> entry.</summary>
    public async Task RemoveAsync(TenantAccessState access, TenantMembership member, AuditSource source, (AuditReferenceRole Role, AuditRef Ref)? reference,
        CancellationToken cancellationToken)
    {
        var groups = await db.GroupMembers.Where(x => x.ActorId == member.ActorId).ToListAsync(cancellationToken);
        var roles = await db.ActorGrants.Where(x => x.ActorId == member.ActorId).ToListAsync(cancellationToken);
        var grants = await db.RepositoryActorGrants.Where(x => x.ActorId == member.ActorId).ToListAsync(cancellationToken);
        db.GroupMembers.RemoveRange(groups);
        db.ActorGrants.RemoveRange(roles);
        db.RepositoryActorGrants.RemoveRange(grants);
        // Personal contexts are private to the member; a member who rejoins starts without them.
        var contexts = await db.SavedRepositoryContexts.Where(x => x.ActorId == member.ActorId).Select(x => x.ContextId).ToArrayAsync(cancellationToken);
        await db.SavedContextRepositories.Where(x => contexts.Contains(x.ContextId)).ExecuteDeleteAsync(cancellationToken);
        await db.SavedRepositoryContexts.Where(x => contexts.Contains(x.ContextId)).ExecuteDeleteAsync(cancellationToken);
        await RepositoryCatalogue.ContextsChangedAsync(db, access.TenantId, contexts, cancellationToken);
        member.RemovedAt = time.GetUtcNow();
        var removed = await credentials.RemoveAsync(member, source, cancellationToken);
        var entry = AuditActions.MembershipRemoved.For(AuditRef.Actor(member.ActorId), new()
        {
            Groups = groups.Count, TenantRoles = roles.Count, RepositoryGrants = grants.Count, ApiKeys = removed.ApiKeys,
            InteractiveConnections = removed.InteractiveConnections, Sessions = removed.Sessions
        });
        await revisions.AdvanceAsync(access, source, ChangeKind.MemberAccess, member.ActorId, reference is { } added ? entry.With(added.Role, added.Ref) : entry);
        await events.PublishAsync(db, new MembershipRemoved
        {
            TenantId = access.TenantId, ActorId = member.ActorId, CredentialRevision = member.CredentialRevision
        }, cancellationToken);
    }
}
