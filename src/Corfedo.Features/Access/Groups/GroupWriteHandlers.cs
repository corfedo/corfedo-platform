using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Repositories;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Authorization;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Groups;

/// <summary>
/// Group administration: creation, name and description, membership source, membership, tenant roles, repository roles and deletion. Each
/// write is a tenant access change.
/// </summary>
public sealed class GroupWriteHandlers(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller, TenantAccessRevisionUpdater revisions,
    GroupRemoval removal, AuditSource source)
    : IOperationHandler<CreateGroupRequest, CreateGroupResponse>, IOperationHandler<ChangeGroupRequest, ChangeGroupResponse>,
        IOperationHandler<ChangeGroupMembersRequest, ChangeGroupMembersResponse>, IOperationHandler<SetGroupRolesRequest, SetGroupRolesResponse>,
        IOperationHandler<ChangeGroupRepositoriesRequest, ChangeGroupRepositoriesResponse>, IOperationHandler<DeleteGroupRequest, DeleteGroupResponse>,
        IOperationHandler<ChangeGroupSourceRequest, ChangeGroupSourceResponse>
{
    public async ValueTask<CreateGroupResponse> Handle(CreateGroupRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var access = await GroupAdministration.LockAsync(db, authorization, caller, cancellationToken);
        await GroupAdministration.RequireUniqueNameAsync(db, caller.TenantId, request.Name, null, cancellationToken);
        var values = request.Claims is { } claims ? await GroupAdministration.ClaimsSourceAsync(db, claims, cancellationToken) : null;
        var group = new Group
        {
            GroupId = Guid.NewGuid(), TenantId = caller.TenantId, Name = request.Name, Description = request.Description,
            SourceKind = values is null ? GroupSourceKind.Manual : GroupSourceKind.SignInClaims, SourceConnectionId = request.Claims?.ConnectionId
        };
        db.Groups.Add(group);
        var created = AuditActions.GroupCreated.For(Subject(group));
        await revisions.AdvanceAsync(access, source, ChangeKind.GroupAccess, group.GroupId, values is null ? [created] : [created, await SourceChangedAsync(group,
            request.Claims!.ConnectionId, new() { Source = new() { From = AuditNames.Of(GroupSourceKind.Manual), To = AuditNames.Of(GroupSourceKind.SignInClaims) },
                ClaimValuesChanged = true }, cancellationToken)]);
        await db.SaveChangesAsync(cancellationToken);
        if (values is not null)
        {
            GroupAdministration.AddClaimValues(db, group, values);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new() { GroupId = group.GroupId, Revision = group.Revision, AccessRevision = access.Revision };
    }

    public async ValueTask<ChangeGroupResponse> Handle(ChangeGroupRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (access, group) = await GroupAdministration.LockAsync(db, authorization, caller, request.GroupId, request.ExpectedRevision, cancellationToken);
        var renamed = group.Name != request.Name;
        if (renamed && group.SourceKind == GroupSourceKind.Directory)
            throw new OperationFailure(FailureCode.FailedPrecondition, "A directory names this group. Rename it in the directory.");
        var described = group.Description != request.Description;
        if (renamed || described)
        {
            if (renamed) await GroupAdministration.RequireUniqueNameAsync(db, caller.TenantId, request.Name, group.GroupId, cancellationToken);
            var detail = new GroupChangedDetail { Name = renamed ? new() { From = group.Name, To = request.Name } : null, DescriptionChanged = described };
            group.Name = request.Name;
            group.Description = request.Description;
            group.Revision = checked(group.Revision + 1);
            await revisions.AdvanceAsync(access, source, ChangeKind.GroupAccess, group.GroupId, AuditActions.GroupChanged.For(Subject(group), detail));
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new() { GroupId = group.GroupId, Revision = group.Revision, AccessRevision = access.Revision };
    }

    public async ValueTask<ChangeGroupMembersResponse> Handle(ChangeGroupMembersRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (access, group) = await GroupAdministration.LockAsync(db, authorization, caller, request.GroupId, request.ExpectedRevision, cancellationToken);
        if (group.SourceKind != GroupSourceKind.Manual)
            throw new OperationFailure(FailureCode.FailedPrecondition, group.SourceKind == GroupSourceKind.Directory
                ? "A directory manages this group's members. Change them in the directory."
                : "This group's members come from sign-in. Change them at the identity provider.");
        var named = request.Add.Concat(request.Remove).ToArray();
        var current = await db.GroupMembers.Where(x => x.GroupId == group.GroupId && named.Contains(x.ActorId)).ToListAsync(cancellationToken);
        var added = request.Add.Except(current.Select(x => x.ActorId)).ToArray();
        var removed = current.Where(x => request.Remove.Contains(x.ActorId)).ToArray();
        if (added.Length > 0)
        {
            if (await db.Memberships.CountAsync(x => added.Contains(x.ActorId), cancellationToken) != added.Length)
                throw new OperationFailure(FailureCode.InvalidArgument, "Only tenant members can join a group.");
            await GroupAdministration.RequireConferredAsync(db, authorization, group.GroupId, cancellationToken);
        }
        if (added.Length + removed.Length > 0)
        {
            db.GroupMembers.AddRange(added.Select(actor => new GroupMember { TenantId = caller.TenantId, GroupId = group.GroupId, ActorId = actor }));
            db.GroupMembers.RemoveRange(removed);
            group.Revision = checked(group.Revision + 1);
            await revisions.AdvanceAsync(access, source, ChangeKind.GroupAccess, group.GroupId,
                added.Select(actor => AuditActions.GroupMemberAdded.For(Subject(group)).With(AuditReferenceRole.Member, AuditRef.Actor(actor)))
                    .Concat(removed.Select(member => AuditActions.GroupMemberRemoved.For(Subject(group))
                        .With(AuditReferenceRole.Member, AuditRef.Actor(member.ActorId)))));
            GroupAdministration.AnnounceMembers(db, access, added.Concat(removed.Select(x => x.ActorId)));
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new() { GroupId = group.GroupId, Revision = group.Revision, AccessRevision = access.Revision };
    }

    public async ValueTask<SetGroupRolesResponse> Handle(SetGroupRolesRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (access, group) = await GroupAdministration.LockAsync(db, authorization, caller, request.GroupId, request.ExpectedRevision, cancellationToken);
        var roles = request.Roles.Select(x => (TenantRole)x).ToHashSet();
        var current = await db.GroupGrants.Where(x => x.GroupId == group.GroupId).ToListAsync(cancellationToken);
        var added = roles.Except(current.Select(x => x.Role)).ToArray();
        var removed = current.Where(x => !roles.Contains(x.Role)).ToArray();
        if (added.Length + removed.Length > 0)
        {
            await authorization.RequireTenantRolePermissionsAsync(GroupAdministration.Conferred(added.Concat(removed.Select(x => x.Role))), cancellationToken);
            db.GroupGrants.AddRange(added.Select(role => new TenantGroupGrant { TenantId = caller.TenantId, GroupId = group.GroupId, Role = role }));
            db.GroupGrants.RemoveRange(removed);
            group.Revision = checked(group.Revision + 1);
            await revisions.AdvanceAsync(access, source, ChangeKind.GroupAccess, group.GroupId, AuditActions.GroupChanged.For(Subject(group), new()
            {
                TenantRolesAdded = added.Order().Select(AuditNames.Of).ToArray(),
                TenantRolesRemoved = removed.Select(x => x.Role).Order().Select(AuditNames.Of).ToArray()
            }));
            GroupAdministration.AnnounceMembers(db, access,
                await db.GroupMembers.Where(x => x.GroupId == group.GroupId).Select(x => x.ActorId).ToListAsync(cancellationToken));
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new() { GroupId = group.GroupId, Revision = group.Revision, AccessRevision = access.Revision };
    }

    public async ValueTask<ChangeGroupRepositoriesResponse> Handle(ChangeGroupRepositoriesRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var access = await TenantAccessLock.AcquireAsync(db, caller.TenantId, cancellationToken);
        var ids = request.Add.Concat(request.Remove).Select(x => x.RepositoryId).Distinct().Order().ToArray();
        // Shared repository locks order the change with deletion, which locks a repository for update.
        var repositories = await RepositoryLock.AcquireSharedAsync(db, caller.TenantId, ids, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        if (access is null || access.Revision != request.ExpectedAccessRevision)
            throw new OperationFailure(FailureCode.RevisionChanged, "Tenant access changed. Reload before editing repository access.");
        var group = await db.Groups.SingleOrDefaultAsync(x => x.GroupId == request.GroupId, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The group does not exist.");
        if (repositories.Length != ids.Length) throw new OperationFailure(FailureCode.NotFound, "A named repository does not exist.");
        if (repositories.Any(x => x.Lifecycle != RepositoryLifecycle.Active))
            throw new OperationFailure(FailureCode.Conflict, "A named repository is being deleted.");
        var current = await db.RepositoryGroupGrants.Where(x => x.GroupId == group.GroupId && ids.Contains(x.RepositoryId)).ToListAsync(cancellationToken);
        bool Exists(GroupRepositoryChange x) => current.Any(g => g.RepositoryId == x.RepositoryId && g.Role == (RepositoryRole)x.Role);
        var added = request.Add.Where(x => !Exists(x)).ToArray();
        var removed = request.Remove.Where(Exists).ToArray();
        if (added.Length + removed.Length > 0)
        {
            foreach (var change in added.Concat(removed).GroupBy(x => x.Role).OrderBy(x => x.Key))
            {
                var permissions = RepositoryPermissions.AdministrationWrite | RoleExpansion.Of((RepositoryRole)change.Key);
                var named = change.Select(x => x.RepositoryId).Distinct().ToArray();
                if (await authorization.Repositories(permissions).CountAsync(x => named.Contains(x.RepositoryId), cancellationToken) != named.Length)
                    throw new OperationFailure(FailureCode.PermissionDenied,
                        "Changing a repository role requires administration and every permission the role confers on that repository.");
            }

            db.RepositoryGroupGrants.AddRange(added.Select(x => new RepositoryGroupGrant
                { TenantId = caller.TenantId, RepositoryId = x.RepositoryId, GroupId = group.GroupId, Role = (RepositoryRole)x.Role }));
            db.RepositoryGroupGrants.RemoveRange(current.Where(g => removed.Any(x => x.RepositoryId == g.RepositoryId && (RepositoryRole)x.Role == g.Role)));
            group.Revision = checked(group.Revision + 1);
            AuditEntry Grant(AuditAction<RepositoryGrantDetail> action, GroupRepositoryChange change)
            {
                var repository = repositories.Single(x => x.RepositoryId == change.RepositoryId);
                return action.For(AuditRef.Repository(repository.RepositoryId, repository.CurrentName), new() { Role = AuditNames.Of((RepositoryRole)change.Role) })
                    .With(AuditReferenceRole.Holder, Subject(group));
            }
            await revisions.AdvanceAsync(access, source, ChangeKind.GroupAccess, group.GroupId,
                added.Select(x => Grant(AuditActions.RepositoryGrantAdded, x)).Concat(removed.Select(x => Grant(AuditActions.RepositoryGrantRemoved, x))));
            GroupAdministration.AnnounceMembers(db, access,
                await db.GroupMembers.Where(x => x.GroupId == group.GroupId).Select(x => x.ActorId).ToListAsync(cancellationToken));
            await db.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new() { GroupId = group.GroupId, Revision = group.Revision, AccessRevision = access.Revision };
    }

    public async ValueTask<DeleteGroupResponse> Handle(DeleteGroupRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (access, group) = await GroupAdministration.LockAsync(db, authorization, caller, request.GroupId, request.ExpectedRevision, cancellationToken);
        var bindings = await GroupAdministration.BindingsAsync(db, group.GroupId, cancellationToken);
        var unremovable = await GroupAdministration.UnremovableAsync(db, authorization, bindings, cancellationToken);
        if (unremovable > 0)
            throw new OperationFailure(FailureCode.PermissionDenied,
                $"Deleting this group removes {unremovable} binding{(unremovable == 1 ? "" : "s")} you cannot remove.");
        var removed = await removal.RemoveAsync(access, group, source, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new()
        {
            RemovedMemberCount = removed.Members, RemovedTenantRoleCount = removed.TenantRoles, RemovedRepositoryBindingCount = removed.RepositoryBindings,
            AccessRevision = access.Revision
        };
    }

    public async ValueTask<ChangeGroupSourceResponse> Handle(ChangeGroupSourceRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (access, group) = await GroupAdministration.LockAsync(db, authorization, caller, request.GroupId, request.ExpectedRevision, cancellationToken);
        // A handover records how the directory's group matches this one, which a source change would make stale.
        if (await db.ScimGroupHandovers.AnyAsync(x => x.GroupId == group.GroupId, cancellationToken))
            throw new OperationFailure(FailureCode.FailedPrecondition, "This group is offered to a directory. Withdraw the offer first.");
        var current = await db.GroupClaimValues.Where(x => x.GroupId == group.GroupId).ToListAsync(cancellationToken);
        var values = request.Claims is { } claims ? await GroupAdministration.ClaimsSourceAsync(db, claims, cancellationToken) : null;
        var kind = values is null ? GroupSourceKind.Manual : GroupSourceKind.SignInClaims;
        var connection = request.Claims?.ConnectionId;
        var sameConnection = group.SourceKind == kind && group.SourceConnectionId == connection;
        if (sameConnection && current.Select(x => x.ClaimValue).Order(StringComparer.Ordinal).SequenceEqual(values ?? []))
        {
            await transaction.CommitAsync(cancellationToken);
            return new() { GroupId = group.GroupId, Revision = group.Revision, AccessRevision = access.Revision, RemovedMemberCount = 0 };
        }
        // Claims are read only at sign-in: members stay when every value they could have joined through still places people in the group.
        var keepMembers = values is null || sameConnection && current.All(x => values.Contains(x.ClaimValue, StringComparer.Ordinal));
        if (values is not null) await GroupAdministration.RequireConferredAsync(db, authorization, group.GroupId, cancellationToken);
        var cleared = keepMembers ? [] : await db.GroupMembers.Where(x => x.GroupId == group.GroupId).Select(x => x.ActorId).ToListAsync(cancellationToken);
        if (cleared.Count > 0) await db.GroupMembers.Where(x => x.GroupId == group.GroupId).ExecuteDeleteAsync(cancellationToken);
        // Leaving a directory detaches the group from it; a manual group keeps its members.
        var changed = await GroupSources.SetAsync(db, group, new() { Kind = kind, ConnectionId = connection }, current,
            new() { ClaimValuesChanged = values is not null, MembersCleared = cleared.Count }, cancellationToken);
        await revisions.AdvanceAsync(access, source, ChangeKind.GroupAccess, group.GroupId, changed);
        GroupAdministration.AnnounceMembers(db, access, cleared);
        await db.SaveChangesAsync(cancellationToken);
        if (values is not null)
        {
            GroupAdministration.AddClaimValues(db, group, values);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new() { GroupId = group.GroupId, Revision = group.Revision, AccessRevision = access.Revision, RemovedMemberCount = cleared.Count };
    }

    // A source change names the connection of the claims source it sets, or of the one it leaves, as a reference.
    private async Task<AuditEntry> SourceChangedAsync(Group group, Guid? connectionId, GroupChangedDetail detail, CancellationToken cancellationToken)
    {
        var entry = AuditActions.GroupChanged.For(Subject(group), detail);
        if (connectionId is not { } connection) return entry;
        var name = await db.SignInConnections.Where(x => x.ConnectionId == connection).Select(x => x.Name).SingleAsync(cancellationToken);
        return entry.With(AuditReferenceRole.Connection, AuditRef.SignInConnection(connection, name));
    }

    private static AuditRef Subject(Group group) => AuditRef.Group(group.GroupId, group.Name);
}
