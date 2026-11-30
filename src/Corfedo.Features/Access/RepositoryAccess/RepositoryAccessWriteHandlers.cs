using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Access.Groups;
using Corfedo.Features.Repositories;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Authorization;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;
using ChangeKind = Corfedo.Data.Entities.System.ChangeKind;

namespace Corfedo.Features.Access.RepositoryAccess;

/// <summary>
/// Repository binding and base repository role changes. Each change holds the tenant access lock, checks the expected access revision and
/// advances it once, announcing every changed actor and group (and the group's members, whose client connections re-evaluate).
/// </summary>
public sealed class RepositoryAccessWriteHandlers(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller, AuditLog audit,
    AuditSource source)
    : IOperationHandler<ChangeRepositoryAccessRequest, ChangeRepositoryAccessResponse>,
        IOperationHandler<SetBaseRepositoryRoleRequest, SetBaseRepositoryRoleResponse>
{
    public async ValueTask<ChangeRepositoryAccessResponse> Handle(ChangeRepositoryAccessRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var access = await TenantAccessLock.AcquireAsync(db, caller.TenantId, cancellationToken);
        // A shared repository lock orders the change with deletion, which locks the repository for update.
        var repository = await RepositoryLock.AcquireSharedAsync(db, caller.TenantId, request.RepositoryId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        if (repository is null) throw new OperationFailure(FailureCode.NotFound, "The repository does not exist.");
        if (repository.Lifecycle != RepositoryLifecycle.Active)
            throw new OperationFailure(FailureCode.Conflict, "The repository is being deleted.");
        if (access is null || access.Revision != request.ExpectedAccessRevision)
            throw new OperationFailure(FailureCode.RevisionChanged, "Tenant access changed. Reload before editing repository access.");
        var users = request.Add.Concat(request.Remove).Where(x => x.Kind == RepositoryBindingSubjectKind.User).Select(x => x.Id).Distinct().ToArray();
        var groups = request.Add.Concat(request.Remove).Where(x => x.Kind == RepositoryBindingSubjectKind.Group).Select(x => x.Id).Distinct().ToArray();
        if (await (from member in db.Memberships
                join actor in db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]) on member.ActorId equals actor.ActorId
                where users.Contains(member.ActorId) && actor.Kind == ActorKind.User
                select member).CountAsync(cancellationToken) != users.Length)
            throw new OperationFailure(FailureCode.InvalidArgument,
                "Direct repository access names people and groups. A service account's access is changed on its own page.");
        var liveGroups = await db.Groups.Where(x => groups.Contains(x.GroupId)).ToListAsync(cancellationToken);
        if (liveGroups.Count != groups.Length) throw new OperationFailure(FailureCode.NotFound, "A named group does not exist.");
        var actorGrants = await db.RepositoryActorGrants.Where(x => x.TenantId == caller.TenantId && x.RepositoryId == repository.RepositoryId
            && users.Contains(x.ActorId)).ToListAsync(cancellationToken);
        var groupGrants = await db.RepositoryGroupGrants.Where(x => x.TenantId == caller.TenantId && x.RepositoryId == repository.RepositoryId
            && groups.Contains(x.GroupId)).ToListAsync(cancellationToken);
        bool Exists(RepositoryBindingChange x) => x.Kind == RepositoryBindingSubjectKind.User
            ? actorGrants.Any(g => g.ActorId == x.Id && g.Role == (RepositoryRole)x.Role)
            : groupGrants.Any(g => g.GroupId == x.Id && g.Role == (RepositoryRole)x.Role);
        var added = request.Add.Where(x => !Exists(x)).ToArray();
        var removed = request.Remove.Where(Exists).ToArray();
        if (added.Length + removed.Length == 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return new() { RepositoryId = repository.RepositoryId, AccessRevision = access.Revision };
        }

        foreach (var role in added.Concat(removed).Select(x => (RepositoryRole)x.Role).Distinct().Order())
            await authorization.RequireRepositoryAsync(repository.RepositoryId, RepositoryPermissions.AdministrationWrite | RoleExpansion.Of(role), cancellationToken);
        foreach (var binding in added)
        {
            if (binding.Kind == RepositoryBindingSubjectKind.User)
                db.RepositoryActorGrants.Add(new() { TenantId = caller.TenantId, RepositoryId = repository.RepositoryId,
                    ActorId = binding.Id, Role = (RepositoryRole)binding.Role });
            else
                db.RepositoryGroupGrants.Add(new() { TenantId = caller.TenantId, RepositoryId = repository.RepositoryId,
                    GroupId = binding.Id, Role = (RepositoryRole)binding.Role });
        }

        db.RepositoryActorGrants.RemoveRange(actorGrants.Where(g => removed.Any(x => x.Kind == RepositoryBindingSubjectKind.User
            && x.Id == g.ActorId && (RepositoryRole)x.Role == g.Role)));
        db.RepositoryGroupGrants.RemoveRange(groupGrants.Where(g => removed.Any(x => x.Kind == RepositoryBindingSubjectKind.Group
            && x.Id == g.GroupId && (RepositoryRole)x.Role == g.Role)));
        access.Revision = checked(access.Revision + 1);
        AuditEntry Grant(AuditAction<RepositoryGrantDetail> action, RepositoryBindingChange binding) =>
            action.For(AuditRef.Repository(repository.RepositoryId, repository.CurrentName), new() { Role = AuditNames.Of((RepositoryRole)binding.Role) })
                .With(AuditReferenceRole.Holder, binding.Kind == RepositoryBindingSubjectKind.User ? AuditRef.Actor(binding.Id)
                    : AuditRef.Group(binding.Id, liveGroups.Single(x => x.GroupId == binding.Id).Name));
        foreach (var binding in added) audit.Append(db, source, Grant(AuditActions.RepositoryGrantAdded, binding));
        foreach (var binding in removed) audit.Append(db, source, Grant(AuditActions.RepositoryGrantRemoved, binding));
        var changedUsers = added.Concat(removed).Where(x => x.Kind == RepositoryBindingSubjectKind.User).Select(x => x.Id).Distinct().ToArray();
        var changedGroups = added.Concat(removed).Where(x => x.Kind == RepositoryBindingSubjectKind.Group).Select(x => x.Id).ToHashSet();
        foreach (var actor in changedUsers) ChangeFeed.Record(db, ChangeKind.MemberAccess, caller.TenantId, actor, access.Revision);
        foreach (var group in liveGroups.Where(x => changedGroups.Contains(x.GroupId)))
        {
            group.Revision = checked(group.Revision + 1);
            ChangeFeed.Record(db, ChangeKind.GroupAccess, caller.TenantId, group.GroupId, access.Revision);
        }

        GroupAdministration.AnnounceMembers(db, access, (await db.GroupMembers.Where(x => changedGroups.Contains(x.GroupId))
            .Select(x => x.ActorId).ToListAsync(cancellationToken)).Except(changedUsers).Distinct());
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { RepositoryId = repository.RepositoryId, AccessRevision = access.Revision };
    }

    public async ValueTask<SetBaseRepositoryRoleResponse> Handle(SetBaseRepositoryRoleRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var access = await TenantAccessLock.AcquireAsync(db, caller.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        if (!await db.Memberships.AnyAsync(x => x.ActorId == caller.ActorId && x.Role == MembershipRole.Administrator
                && x.State == MembershipState.Active, cancellationToken))
            throw new OperationFailure(FailureCode.PermissionDenied, "Only an administrator can change the base repository role.");
        if (access is null || access.Revision != request.ExpectedAccessRevision)
            throw new OperationFailure(FailureCode.RevisionChanged, "Tenant access changed. Reload before changing the base repository role.");
        var tenant = await db.Tenants.SingleAsync(cancellationToken);
        var role = (BaseRepositoryRole)request.Role;
        if (tenant.BaseRepositoryRole != role)
        {
            var previous = tenant.BaseRepositoryRole;
            tenant.BaseRepositoryRole = role;
            access.Revision = checked(access.Revision + 1);
            ChangeFeed.Record(db, ChangeKind.TenantAccess, caller.TenantId, null, access.Revision);
            audit.Append(db, source, AuditActions.BaseRepositoryRoleChanged.For(AuditRef.Tenant(caller.TenantId, tenant.Slug),
                new() { From = AuditNames.Of(previous), To = AuditNames.Of(role) }));
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new() { Role = request.Role, AccessRevision = access.Revision };
    }
}
