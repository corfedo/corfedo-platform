using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.ServiceAccounts;

/// <summary>Service-account creation shares the caller's transaction and locked tenant access state.</summary>
public static class ServiceAccountMutation
{
    public static async Task<ServiceAccount> CreateAsync(CorfedoDbContext db, TenantAccessState access, AuditLog audit, AuditSource source,
        string name, string? description, IReadOnlyList<TenantRole> roles, IReadOnlyList<long> repositoryReaderIds,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("Service-account creation requires the caller's transaction.");
        var createdBy = source.ActorId;
        if (createdBy == Guid.Empty) throw new OperationFailure(FailureCode.InvalidArgument, "A creating actor is required.");
        await ValidateAsync(db, access.TenantId, name, description, roles, repositoryReaderIds, null, cancellationToken);
        var profile = new ServiceAccount
        {
            ActorId = Guid.NewGuid(), TenantId = access.TenantId, Name = name, Description = description,
            CreatedByActorId = createdBy, CreatedAt = now
        };
        db.AddRange(new Actor { ActorId = profile.ActorId, Kind = ActorKind.ServiceAccount, State = ActorState.Active },
            new TenantMembership { TenantId = access.TenantId, ActorId = profile.ActorId, Role = MembershipRole.Member, State = MembershipState.Active,
                DisplayName = name }, profile);
        db.ActorGrants.AddRange(roles.Select(role => new TenantActorGrant { TenantId = access.TenantId, ActorId = profile.ActorId, Role = role }));
        db.RepositoryActorGrants.AddRange(repositoryReaderIds.Select(id => new RepositoryActorGrant
        { TenantId = access.TenantId, ActorId = profile.ActorId, RepositoryId = id, Role = RepositoryRole.Reader }));
        access.Revision = checked(access.Revision + 1);
        ChangeFeed.Record(db, ChangeKind.MemberAccess, access.TenantId, profile.ActorId, access.Revision);
        audit.Append(db, source.ForTenant(access.TenantId), AuditActions.ServiceAccountCreated.For(AuditRef.Actor(profile.ActorId),
            new() { TenantRoles = roles.Select(AuditNames.Of).ToArray() }).WithTime(now));
        await AuditRepositoryGrantsAsync(db, audit, source.ForTenant(access.TenantId), access.TenantId, profile.ActorId, repositoryReaderIds, [], cancellationToken);
        return profile;
    }

    /// <summary>Records one <c>grant.repository.*</c> row per repository reader grant the service account gains or loses.</summary>
    public static async Task AuditRepositoryGrantsAsync(CorfedoDbContext db, AuditLog audit, AuditSource source, Guid tenantId, Guid actorId,
        IReadOnlyCollection<long> added, IReadOnlyCollection<long> removed, CancellationToken cancellationToken)
    {
        if (added.Count + removed.Count == 0) return;
        var ids = added.Concat(removed).ToArray();
        var names = await db.InScope(db.Repositories).AsNoTracking()
            .Where(x => x.TenantId == tenantId && ids.Contains(x.RepositoryId)).ToDictionaryAsync(x => x.RepositoryId, x => x.CurrentName, cancellationToken);
        var role = new RepositoryGrantDetail { Role = AuditNames.Of(RepositoryRole.Reader) };
        AuditEntry Grant(AuditAction<RepositoryGrantDetail> action, long id) =>
            action.For(AuditRef.Repository(id, names.GetValueOrDefault(id)), role).With(AuditReferenceRole.Holder, AuditRef.Actor(actorId));
        foreach (var id in added.Order()) audit.Append(db, source, Grant(AuditActions.RepositoryGrantAdded, id));
        foreach (var id in removed.Order()) audit.Append(db, source, Grant(AuditActions.RepositoryGrantRemoved, id));
    }

    public static async Task ValidateAsync(CorfedoDbContext db, Guid tenantId, string name, string? description,
        IReadOnlyList<TenantRole> roles, IReadOnlyList<long> repositoryReaderIds, Guid? excludedActorId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100 || description is { Length: > 500 }
            || roles is null || roles.Count > 2 || roles.Distinct().Count() != roles.Count
            || roles.Any(x => x is not (TenantRole.RepositoryReader or TenantRole.RepositoryAdministrator))
            || repositoryReaderIds is null || repositoryReaderIds.Any(x => x <= 0)
            || repositoryReaderIds.Distinct().Count() != repositoryReaderIds.Count)
            throw new OperationFailure(FailureCode.InvalidArgument, "Provide a bounded name and description, distinct repository roles and positive repository IDs.");
        if (await db.InScope(db.ServiceAccounts.FromSqlInterpolated($"SELECT * FROM identity.service_accounts WHERE \"TenantId\" = {tenantId} AND lower(\"Name\") = lower({name})"))
            .AsNoTracking().AnyAsync(x => excludedActorId == null || x.ActorId != excludedActorId, cancellationToken))
            throw new OperationFailure(FailureCode.AlreadyExists, "A service account with this name already exists.");
        if (await db.InScope(db.Repositories)
            .CountAsync(x => x.TenantId == tenantId && x.Lifecycle == RepositoryLifecycle.Active && repositoryReaderIds.Contains(x.RepositoryId), cancellationToken)
            != repositoryReaderIds.Count)
            throw new OperationFailure(FailureCode.InvalidArgument, "Every repository must be active in this tenant.");
    }
}
