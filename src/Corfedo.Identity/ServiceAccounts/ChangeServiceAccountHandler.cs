using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Authorization;
using Corfedo.Runtime.Changes;
using Corfedo.Identity.ApiKeys;
using Corfedo.Identity.ClientConnections;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;

namespace Corfedo.Identity.ServiceAccounts;

public sealed class ChangeServiceAccountHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller,
    IOpenIddictApplicationManager applications, ClientConnectionRevocation revocation, AuditLog audit, AuditSource source)
    : IOperationHandler<ChangeServiceAccountRequest, ChangeServiceAccountResponse>
{
    public async ValueTask<ChangeServiceAccountResponse> Handle(ChangeServiceAccountRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var access = await TenantAccessLock.AcquireAsync(db, caller.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        var profile = await db.ServiceAccounts.SingleOrDefaultAsync(x => x.ActorId == request.ActorId, cancellationToken);
        if (profile is null || !await db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking()
            .AnyAsync(x => x.ActorId == request.ActorId && x.Kind == ActorKind.ServiceAccount, cancellationToken))
            throw new OperationFailure(FailureCode.NotFound, "The service account does not exist.");
        if (access is null || profile.Revision != request.ExpectedRevision)
            throw new OperationFailure(FailureCode.RevisionChanged, "The service account changed. Reload before editing.");
        var member = await db.Memberships.SingleAsync(x => x.ActorId == profile.ActorId, cancellationToken);
        var currentRoles = await db.ActorGrants.Where(x => x.ActorId == profile.ActorId).ToArrayAsync(cancellationToken);
        var currentRepositories = await db.RepositoryActorGrants.Where(x => x.ActorId == profile.ActorId && x.Role == RepositoryRole.Reader).ToArrayAsync(cancellationToken);
        var roles = request.TenantRoles.Select(x => (TenantRole)x).ToArray();
        foreach (var role in roles.Except(currentRoles.Select(x => x.Role)).Concat(currentRoles.Select(x => x.Role).Except(roles)).Order())
        {
            var permissions = RoleExpansion.Of(role);
            await authorization.RequireTenantRolePermissionsAsync(permissions with { Tenant = TenantPermissions.MembersWrite | permissions.Tenant }, cancellationToken);
        }

        var repositoryIds = request.RepositoryReaderIds;
        foreach (var id in repositoryIds.Except(currentRepositories.Select(x => x.RepositoryId))
            .Concat(currentRepositories.Select(x => x.RepositoryId).Except(repositoryIds)).Order())
            await authorization.RequireRepositoryAsync(id, RepositoryPermissions.AdministrationWrite | RoleExpansion.Of(RepositoryRole.Reader), cancellationToken);
        await ServiceAccountMutation.ValidateAsync(db, caller.TenantId, request.Name, request.Description, roles, repositoryIds, profile.ActorId, cancellationToken);
        var state = request.State == ServiceAccountState.Active ? MembershipState.Active : MembershipState.Suspended;
        // The description text is not recorded; repository grants have their own rows.
        var detail = new ServiceAccountChangedDetail
        {
            Name = AuditChange.Of(profile.Name, request.Name), DescriptionChanged = profile.Description != request.Description,
            State = AuditChange.Of(AuditNames.Of(member.State), AuditNames.Of(state)),
            TenantRolesAdded = roles.Except(currentRoles.Select(x => x.Role)).Order().Select(AuditNames.Of).ToArray(),
            TenantRolesRemoved = currentRoles.Select(x => x.Role).Except(roles).Order().Select(AuditNames.Of).ToArray()
        };
        var repositoriesAdded = repositoryIds.Except(currentRepositories.Select(x => x.RepositoryId)).ToArray();
        var repositoriesRemoved = currentRepositories.Select(x => x.RepositoryId).Except(repositoryIds).ToArray();
        db.ActorGrants.RemoveRange(currentRoles.Where(x => !roles.Contains(x.Role)));
        db.ActorGrants.AddRange(roles.Except(currentRoles.Select(x => x.Role)).Select(role => new TenantActorGrant
            { TenantId = caller.TenantId, ActorId = profile.ActorId, Role = role }));
        db.RepositoryActorGrants.RemoveRange(currentRepositories.Where(x => !repositoryIds.Contains(x.RepositoryId)));
        db.RepositoryActorGrants.AddRange(repositoriesAdded.Select(id => new RepositoryActorGrant
            { TenantId = caller.TenantId, ActorId = profile.ActorId, RepositoryId = id, Role = RepositoryRole.Reader }));
        profile.Name = request.Name;
        profile.Description = request.Description;
        member.DisplayName = request.Name;
        profile.Revision = checked(profile.Revision + 1);
        // Suspension and its lift each start a new access episode of the member: credentials and work admitted before them stop.
        if (member.State != state) member.AdvanceCredentialRevision();
        member.State = state;
        if (member.State == MembershipState.Suspended)
            await ApiKeyProvisioning.RevokeActorKeysAsync(db, applications, revocation, caller.TenantId, profile.ActorId, source,
                ConnectionRevocationCause.ServiceAccountSuspended, cancellationToken);
        access.Revision = checked(access.Revision + 1);
        ChangeFeed.Record(db, ChangeKind.MemberAccess, caller.TenantId, profile.ActorId, access.Revision);
        audit.Append(db, source, AuditActions.ServiceAccountChanged.For(AuditRef.Actor(profile.ActorId), detail));
        await ServiceAccountMutation.AuditRepositoryGrantsAsync(db, audit, source, caller.TenantId, profile.ActorId, repositoriesAdded, repositoriesRemoved,
            cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        var result = await ServiceAccountViews.Query(db).SingleAsync(x => x.ActorId == profile.ActorId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { ServiceAccount = result, AccessRevision = access.Revision };
    }
}
