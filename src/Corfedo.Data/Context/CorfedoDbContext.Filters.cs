using System.Linq.Expressions;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Execution;
using Microsoft.EntityFrameworkCore;
using Corfedo.Data.Entities.Secrets;
using Corfedo.Data.Entities.System;

namespace Corfedo.Data.Context;

public static class CorfedoQueryFilters
{
    public const string TenantIsolation = "TenantIsolation";
    public const string SoftDeletion = "SoftDeletion";
    public const string IdentityAccess = "IdentityAccess";
    public const string InstallationAccess = "InstallationAccess";
    public const string AuditAccess = "AuditAccess";
    public const string ActorPrivacy = "ActorPrivacy";
}

public partial class CorfedoDbContext
{
    /// <summary>
    /// <paramref name="source"/>, a query over this context's entities, with <see cref="CorfedoQueryFilters.TenantIsolation"/> ignored:
    /// rows of every tenant. EF ignores a filter for the whole query, so every entity the query composes loses its tenant filter and
    /// each part is bounded by explicit predicates. A Tenant-kind context never reads across tenants: the call throws there, before
    /// EF compiles or reuses a query. This, <see cref="InScope{T}"/> and <see cref="CompileAcrossTenants{TArgument, TResult}"/> are the
    /// only places that ignore the tenant filter; analyzer CFD016 rejects it anywhere else.
    /// </summary>
    public IQueryable<T> AcrossTenants<T>(IQueryable<T> source) where T : class
    {
        RefuseTenantKind();
        return source.IgnoreQueryFilters([CorfedoQueryFilters.TenantIsolation]);
    }

    /// <summary>
    /// <paramref name="source"/> as the current scope sees it, for helpers that serve bound and unbound scopes: a context bound to a
    /// tenant keeps its tenant filter; an unbound one (identity, or system without a tenant) reads across tenants, so its callers bound
    /// each part of the query by explicit predicates.
    /// </summary>
    public IQueryable<T> InScope<T>(IQueryable<T> source) where T : class =>
        _tenantId is not null ? source : source.IgnoreQueryFilters([CorfedoQueryFilters.TenantIsolation]);

    /// <summary>
    /// Compiles <paramref name="query"/> with <see cref="CorfedoQueryFilters.TenantIsolation"/> ignored for the whole query, returning
    /// its single row or null. EF fixes a compiled query's sources at its first execution, so the scope is checked by the returned
    /// delegate, for every context it runs with: it refuses a Tenant-kind one, like <see cref="AcrossTenants{T}"/>.
    /// </summary>
    public static Func<CorfedoDbContext, TArgument, CancellationToken, Task<TResult?>> CompileAcrossTenants<TArgument, TResult>(
        Expression<Func<CorfedoDbContext, TArgument, IQueryable<TResult>>> query) where TResult : class
    {
        var cancellation = Expression.Parameter(typeof(CancellationToken), "cancellationToken");
        var across = Expression.Call(typeof(EntityFrameworkQueryableExtensions), nameof(EntityFrameworkQueryableExtensions.IgnoreQueryFilters),
            [typeof(TResult)], query.Body, Expression.Constant(new[] { CorfedoQueryFilters.TenantIsolation }, typeof(IReadOnlyCollection<string>)));
        var single = Expression.Call(typeof(Queryable), nameof(Queryable.SingleOrDefault), [typeof(TResult)], across);
        var compiled = EF.CompileAsyncQuery(Expression.Lambda<Func<CorfedoDbContext, TArgument, CancellationToken, TResult?>>(
            single, query.Parameters[0], query.Parameters[1], cancellation));
        return (db, argument, cancellationToken) =>
        {
            db.RefuseTenantKind();
            return compiled(db, argument, cancellationToken);
        };
    }

    private void RefuseTenantKind()
    {
        if (_accessKind == DatabaseAccessKind.Tenant)
            throw new InvalidOperationException("A tenant-bound context does not read across tenants.");
    }

    private bool CanReadIdentity => _accessKind is DatabaseAccessKind.Identity or DatabaseAccessKind.System or DatabaseAccessKind.Migration;
    private void ApplyFilters(ModelBuilder model)
    {
        model.Entity<Tenant>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<TenantSlug>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<ServiceAccount>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<TenantMembership>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId)
            .HasQueryFilter(CorfedoQueryFilters.SoftDeletion, x => x.RemovedAt == null);
        model.Entity<Group>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId)
            .HasQueryFilter(CorfedoQueryFilters.SoftDeletion, x => !x.IsDeleted);
        model.Entity<GroupMember>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId)
            .HasQueryFilter(CorfedoQueryFilters.SoftDeletion, x => !x.Group.IsDeleted);
        model.Entity<GroupClaimValue>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<ScimDirectory>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<ScimDirectoryUser>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<ScimDirectoryCredential>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<ScimGroupHandover>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<ScimRequestProblem>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<TenantAccessState>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<TenantNetworkPolicy>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<TenantSettingsState>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<Actor>().HasQueryFilter(CorfedoQueryFilters.IdentityAccess, x => CanReadIdentity);
        model.Entity<SignInConnection>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<SignInConnectionRevision>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<TenantSignInConnection>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<SignInSecret>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<VerificationSecret>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<TenantActorGrant>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<TenantGroupGrant>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<SecretEnvelope>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<ExternalIdentity>().HasQueryFilter(CorfedoQueryFilters.IdentityAccess, x => CanReadIdentity);
        model.Entity<AuthenticationSession>().HasQueryFilter(CorfedoQueryFilters.IdentityAccess, x => CanReadIdentity);
        model.Entity<Installation>().HasQueryFilter(CorfedoQueryFilters.InstallationAccess, x => _accessKind == DatabaseAccessKind.System || _accessKind == DatabaseAccessKind.Migration);
        model.Entity<InstallationSecret>().HasQueryFilter(CorfedoQueryFilters.InstallationAccess, x => _accessKind == DatabaseAccessKind.System || _accessKind == DatabaseAccessKind.Migration);
        model.Entity<SetupSession>().HasQueryFilter(CorfedoQueryFilters.InstallationAccess, x => _accessKind == DatabaseAccessKind.System || _accessKind == DatabaseAccessKind.Migration);
        model.Entity<RecoveryCapability>().HasQueryFilter(CorfedoQueryFilters.InstallationAccess, x => _accessKind == DatabaseAccessKind.System || _accessKind == DatabaseAccessKind.Migration);
        model.Entity<BrowserTicket>().HasQueryFilter(CorfedoQueryFilters.InstallationAccess, x => _accessKind == DatabaseAccessKind.System || _accessKind == DatabaseAccessKind.Migration);
        model.Entity<DataProtectionKey>().HasQueryFilter(CorfedoQueryFilters.InstallationAccess, x => _accessKind == DatabaseAccessKind.System || _accessKind == DatabaseAccessKind.Migration);
        model.Entity<ChangeFeedEntry>().HasQueryFilter(CorfedoQueryFilters.InstallationAccess, x => _accessKind == DatabaseAccessKind.System || _accessKind == DatabaseAccessKind.Migration);
        model.Entity<AuditEvent>().HasQueryFilter(CorfedoQueryFilters.AuditAccess,
            x => (_tenantId != null && x.TenantId == _tenantId) || (_accessKind == DatabaseAccessKind.System && x.TenantId == null));
        model.Entity<AuditEventReference>().HasQueryFilter(CorfedoQueryFilters.AuditAccess,
            x => (_tenantId != null && x.TenantId == _tenantId) || (_accessKind == DatabaseAccessKind.System && x.TenantId == null));
    }
}
