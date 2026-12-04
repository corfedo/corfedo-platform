using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Runtime.Authorization;

/// <summary>Composable product-state entitlements shared by transactional checks and snapshot fills.</summary>
public static class ProductAccessQueries
{
    public static IQueryable<ProductActor> Actors(CorfedoDbContext db, Guid tenantId, Guid actorId) =>
        Actors(db, tenantId, db.Actors.IgnoreQueryFilters(new[] { CorfedoQueryFilters.IdentityAccess }).AsNoTracking().Where(x => x.ActorId == actorId));

    private static IQueryable<ProductActor> Actors(CorfedoDbContext db, Guid tenantId, IQueryable<Actor> actors) =>
        from tenant in db.InScope(db.Tenants).AsNoTracking()
        join access in db.InScope(db.TenantAccessStates).AsNoTracking() on tenant.TenantId equals access.TenantId
        from actor in actors
        where tenant.TenantId == tenantId && tenant.State == TenantState.Active
            && actor.State == ActorState.Active && (actor.Kind == ActorKind.User || actor.Kind == ActorKind.ServiceAccount)
            && db.Installations.IgnoreQueryFilters(new[] { CorfedoQueryFilters.InstallationAccess })
                .Any(x => x.InstallationId == 1 && (x.SingleTenant != true || x.DefaultTenantId == tenant.TenantId))
        select new ProductActor
        {
            TenantId = tenant.TenantId, ActorId = actor.ActorId, TenantName = tenant.Name, Kind = actor.Kind,
            AccessRevision = access.Revision, SecurityRevision = actor.SecurityRevision, BaseRole = tenant.BaseRepositoryRole
        };

    public static IQueryable<ProductAccess> Members(CorfedoDbContext db, Guid tenantId, Guid actorId) =>
        Members(db, tenantId, db.Actors.IgnoreQueryFilters(new[] { CorfedoQueryFilters.IdentityAccess }).AsNoTracking().Where(x => x.ActorId == actorId));

    // Every admitted member of the tenant; the membership join bounds the actor set.
    public static IQueryable<ProductAccess> Members(CorfedoDbContext db, Guid tenantId) =>
        Members(db, tenantId, db.Actors.IgnoreQueryFilters(new[] { CorfedoQueryFilters.IdentityAccess }).AsNoTracking());

    private static IQueryable<ProductAccess> Members(CorfedoDbContext db, Guid tenantId, IQueryable<Actor> actors)
    {
        var administrator = RoleExpansion.Of(MembershipRole.Administrator, ActorKind.User);
        var member = RoleExpansion.Of(MembershipRole.Member, ActorKind.User);
        var baseReader = RoleExpansion.Of(BaseRepositoryRole.Reader, ActorKind.User);
        var users = LiveDirectoryUsers(db, tenantId);
        var required = RequiredDirectories(db, tenantId);
        var identities = db.ExternalIdentities.IgnoreQueryFilters(new[] { CorfedoQueryFilters.IdentityAccess }).AsNoTracking();
        return from actor in Actors(db, tenantId, actors)
            join membership in db.InScope(db.Memberships).AsNoTracking() on new { actor.TenantId, actor.ActorId }
                equals new { membership.TenantId, membership.ActorId }
            join role in TenantRoles(db, tenantId) on actor.ActorId equals role.ActorId into matched
            from role in matched.DefaultIfEmpty()
            where membership.State == MembershipState.Active
                && (membership.SourceDirectoryId == null
                    || users.Any(x => x.DirectoryId == membership.SourceDirectoryId && x.ActorId == actor.ActorId && x.Active))
                && !required.Any(directory => identities.Any(x => x.ActorId == actor.ActorId && x.Issuer == directory.Issuer
                        && x.SubjectMapping == directory.SubjectMapping)
                    && !users.Any(x => x.DirectoryId == directory.DirectoryId && x.ActorId == actor.ActorId))
            let admin = actor.Kind == ActorKind.User && membership.Role == MembershipRole.Administrator
            select new ProductAccess
            {
                TenantId = actor.TenantId, ActorId = actor.ActorId, TenantName = actor.TenantName,
                AccessRevision = actor.AccessRevision, SecurityRevision = actor.SecurityRevision, MemberRevision = membership.CredentialRevision,
                TenantPermissions = (TenantPermissions)(
                    (admin ? (long)administrator.Tenant : membership.Role == MembershipRole.Member ? (long)member.Tenant : 0L)
                    | ((long?)role.Tenant ?? 0L)),
                RepositoryPermissions = (RepositoryPermissions)(
                    (admin ? (long)administrator.Repository : 0L)
                    | ((long?)role.Repository ?? 0L)
                    | (actor.Kind == ActorKind.User && actor.BaseRole == BaseRepositoryRole.Reader ? (long)baseReader : 0L))
            };
    }

    // The directory conditions of effective access: a member a directory manages needs its active directory user there, and a member with
    // an identity in the population of a Required directory needs a live directory user of that directory. Conditions and the compiled
    // queries below repeat these conditions.
    private static IQueryable<ScimDirectoryUser> LiveDirectoryUsers(CorfedoDbContext db, Guid tenantId) =>
        db.InScope(db.ScimDirectoryUsers).AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.DeletedAt == null && x.ActorId != null);

    private static IQueryable<ScimDirectory> RequiredDirectories(CorfedoDbContext db, Guid tenantId) =>
        db.InScope(db.ScimDirectories).AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.State == ScimDirectoryState.Required);

    /// <summary>
    /// What the workspace's SCIM directories make of the actor's membership: the directory conditions of effective access alone, with the
    /// reason when they withhold it; null without a membership that is not removed.
    /// </summary>
    public static async Task<DirectoryStanding?> DirectoryStandingAsync(CorfedoDbContext db, Guid tenantId, Guid actorId, CancellationToken cancellationToken) =>
        await Conditions(db, db.InScope(db.Memberships).AsNoTracking().Where(x => x.TenantId == tenantId && x.ActorId == actorId))
            .Select(x => new { x.DirectoryDeactivated, x.NotProvisioned }).SingleOrDefaultAsync(cancellationToken) switch
        {
            null => null,
            { DirectoryDeactivated: true } => DirectoryStanding.Deactivated,
            { NotProvisioned: true } => DirectoryStanding.NotProvisioned,
            _ => DirectoryStanding.Permitted
        };

    /// <summary>
    /// The workspaces whose SCIM directories permit the actor's membership that is not removed: the directory conditions of
    /// <see cref="Conditions"/> across workspaces.
    /// </summary>
    public static IQueryable<Guid> DirectoryPermittedTenants(CorfedoDbContext db, Guid actorId) =>
        Conditions(db, db.AcrossTenants(db.Memberships).AsNoTracking().Where(x => x.ActorId == actorId))
            .Where(x => !x.DirectoryDeactivated && !x.NotProvisioned).Select(x => x.Membership.TenantId);

    /// <summary>
    /// What withholds each membership's access in its workspace, each condition evaluated on its own: the local suspension, the disabled
    /// account, and the directory conditions of effective access, which apply to memberships that are not removed. A membership with none
    /// of them has effective access in an active workspace. A context bound to a workspace keeps its tenant filters; in a context bound to
    /// none, every part correlates on the membership's workspace and the caller bounds the memberships.
    /// <see cref="Members(CorfedoDbContext, Guid)"/> and the compiled queries repeat the directory conditions; ProductAuthorizationTests
    /// compares the forms.
    /// </summary>
    public static IQueryable<MembershipConditions> Conditions(CorfedoDbContext db, IQueryable<TenantMembership> memberships)
    {
        var users = db.InScope(db.ScimDirectoryUsers).AsNoTracking().Where(x => x.DeletedAt == null && x.ActorId != null);
        var required = db.InScope(db.ScimDirectories).AsNoTracking().Where(x => x.State == ScimDirectoryState.Required);
        var identities = db.ExternalIdentities.IgnoreQueryFilters(new[] { CorfedoQueryFilters.IdentityAccess }).AsNoTracking();
        var actors = db.Actors.IgnoreQueryFilters(new[] { CorfedoQueryFilters.IdentityAccess }).AsNoTracking();
        return memberships.Select(membership => new MembershipConditions
        {
            Membership = membership,
            Suspended = membership.State == MembershipState.Suspended,
            AccountDisabled = actors.Any(x => x.ActorId == membership.ActorId && x.State != ActorState.Active),
            DirectoryDeactivated = membership.RemovedAt == null && membership.SourceDirectoryId != null
                && !users.Any(x => x.TenantId == membership.TenantId && x.DirectoryId == membership.SourceDirectoryId && x.ActorId == membership.ActorId
                    && x.Active),
            NotProvisioned = membership.RemovedAt == null && required.Any(directory => directory.TenantId == membership.TenantId
                && identities.Any(x => x.ActorId == membership.ActorId && x.Issuer == directory.Issuer && x.SubjectMapping == directory.SubjectMapping)
                && !users.Any(x => x.TenantId == membership.TenantId && x.DirectoryId == directory.DirectoryId && x.ActorId == membership.ActorId))
        });
    }

    /// <summary>
    /// Whether a Required directory of the workspace covers the actor (an identity in its population) and has no live directory user of it:
    /// admission neither creates nor restores such a person's membership.
    /// </summary>
    public static Task<bool> NotProvisionedAsync(CorfedoDbContext db, Guid tenantId, Guid actorId, CancellationToken cancellationToken)
    {
        var users = LiveDirectoryUsers(db, tenantId);
        var identities = db.ExternalIdentities.IgnoreQueryFilters(new[] { CorfedoQueryFilters.IdentityAccess }).AsNoTracking();
        return RequiredDirectories(db, tenantId).AnyAsync(directory =>
            identities.Any(x => x.ActorId == actorId && x.Issuer == directory.Issuer && x.SubjectMapping == directory.SubjectMapping)
            && !users.Any(x => x.DirectoryId == directory.DirectoryId && x.ActorId == actorId), cancellationToken);
    }

    /// <summary>
    /// Whether the actor's latest directory user in the workspace was deleted by a directory that is still attached: the readmission barrier,
    /// which keeps the removed membership removed until the directory provisions the person again.
    /// </summary>
    public static Task<bool> RemovedByDirectoryAsync(CorfedoDbContext db, Guid tenantId, Guid actorId, CancellationToken cancellationToken) =>
        db.InScope(db.ScimDirectoryUsers).AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ActorId == actorId).OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.UserId)
            .Select(x => x.DeletedAt != null && db.InScope(db.ScimDirectories)
                .Any(directory => directory.TenantId == tenantId && directory.DirectoryId == x.DirectoryId && directory.State != ScimDirectoryState.Detached))
            .FirstOrDefaultAsync(cancellationToken);

    // The permissions the tenant roles of each actor confer through direct and group grants, grouped by actor with one aggregate
    // per role, so a member meets its roles in one join instead of a correlated subquery per role.
    private static IQueryable<TenantRolePermissions> TenantRoles(CorfedoDbContext db, Guid tenantId)
    {
        var accessManager = RoleExpansion.Of(TenantRole.AccessManager);
        var repositoryAdministrator = RoleExpansion.Of(TenantRole.RepositoryAdministrator);
        var repositoryReader = RoleExpansion.Of(TenantRole.RepositoryReader);
        var securityManager = RoleExpansion.Of(TenantRole.SecurityManager);
        var aiAdministrator = RoleExpansion.Of(TenantRole.AiAdministrator);
        var auditReader = RoleExpansion.Of(TenantRole.AuditReader);
        var integrationAdministrator = RoleExpansion.Of(TenantRole.IntegrationAdministrator);
        return from grant in db.InScope(db.ActorGrants).Where(x => x.TenantId == tenantId).Select(x => new { x.ActorId, x.Role })
                .Concat(from grant in db.InScope(db.GroupGrants) join membership in db.InScope(db.GroupMembers)
                    on new { grant.TenantId, grant.GroupId } equals new { membership.TenantId, membership.GroupId }
                    where grant.TenantId == tenantId select new { membership.ActorId, grant.Role })
            group grant by grant.ActorId into roles
            select new TenantRolePermissions
            {
                ActorId = roles.Key,
                Tenant = roles.Max(x => x.Role == TenantRole.AccessManager ? (long)accessManager.Tenant : 0L)
                    | roles.Max(x => x.Role == TenantRole.RepositoryAdministrator ? (long)repositoryAdministrator.Tenant : 0L)
                    | roles.Max(x => x.Role == TenantRole.RepositoryReader ? (long)repositoryReader.Tenant : 0L)
                    | roles.Max(x => x.Role == TenantRole.SecurityManager ? (long)securityManager.Tenant : 0L)
                    | roles.Max(x => x.Role == TenantRole.AiAdministrator ? (long)aiAdministrator.Tenant : 0L)
                    | roles.Max(x => x.Role == TenantRole.AuditReader ? (long)auditReader.Tenant : 0L)
                    | roles.Max(x => x.Role == TenantRole.IntegrationAdministrator ? (long)integrationAdministrator.Tenant : 0L),
                Repository = roles.Max(x => x.Role == TenantRole.AccessManager ? (long)accessManager.Repository : 0L)
                    | roles.Max(x => x.Role == TenantRole.RepositoryAdministrator ? (long)repositoryAdministrator.Repository : 0L)
                    | roles.Max(x => x.Role == TenantRole.RepositoryReader ? (long)repositoryReader.Repository : 0L)
                    | roles.Max(x => x.Role == TenantRole.SecurityManager ? (long)securityManager.Repository : 0L)
            };
    }

    private sealed record TenantRolePermissions
    {
        public required Guid ActorId { get; init; }
        public required long Tenant { get; init; }
        public required long Repository { get; init; }
    }

    private static readonly DelegatedPermissions AdministratorRole = RoleExpansion.Of(MembershipRole.Administrator, ActorKind.User);
    private static readonly DelegatedPermissions MemberRole = RoleExpansion.Of(MembershipRole.Member, ActorKind.User);
    private static readonly DelegatedPermissions AccessManagerRole = RoleExpansion.Of(TenantRole.AccessManager);
    private static readonly DelegatedPermissions RepositoryAdministratorRole = RoleExpansion.Of(TenantRole.RepositoryAdministrator);
    private static readonly DelegatedPermissions RepositoryReaderRole = RoleExpansion.Of(TenantRole.RepositoryReader);
    private static readonly DelegatedPermissions SecurityManagerRole = RoleExpansion.Of(TenantRole.SecurityManager);
    private static readonly DelegatedPermissions AiAdministratorRole = RoleExpansion.Of(TenantRole.AiAdministrator);
    private static readonly DelegatedPermissions AuditReaderRole = RoleExpansion.Of(TenantRole.AuditReader);
    private static readonly DelegatedPermissions IntegrationAdministratorRole = RoleExpansion.Of(TenantRole.IntegrationAdministrator);

    // Every Gateway operation with a tenant check runs this query, and composing and parameterizing the expression tree per
    // call costs more CPU than executing it. EF cannot compile through Actors and Members, so the body repeats their
    // conditions, including the directory conditions; ProductAuthorizationTests compares both forms. A compiled query keeps the tenant
    // filters: it runs in a context bound to the workspace, and EF would fix a scope-dependent source at its first execution.
    private static readonly Func<CorfedoDbContext, Guid, Guid, long, long, CancellationToken, Task<TenantAccessSnapshot?>> TenantMemberQuery =
        EF.CompileAsyncQuery((CorfedoDbContext db, Guid tenantId, Guid actorId, long delegated, long required, CancellationToken ct) =>
            (from tenant in db.Tenants.AsNoTracking()
             join tenantAccess in db.TenantAccessStates.AsNoTracking() on tenant.TenantId equals tenantAccess.TenantId
             from actor in db.Actors.IgnoreQueryFilters(new[] { CorfedoQueryFilters.IdentityAccess }).AsNoTracking()
             join membership in db.Memberships.AsNoTracking()
                 on new { tenant.TenantId, actor.ActorId } equals new { membership.TenantId, membership.ActorId }
             where tenant.TenantId == tenantId && actor.ActorId == actorId && tenant.State == TenantState.Active
                 && actor.State == ActorState.Active && (actor.Kind == ActorKind.User || actor.Kind == ActorKind.ServiceAccount)
                 && db.Installations.IgnoreQueryFilters(new[] { CorfedoQueryFilters.InstallationAccess })
                     .Any(x => x.InstallationId == 1 && (x.SingleTenant != true || x.DefaultTenantId == tenant.TenantId))
                 && membership.State == MembershipState.Active
                 && (membership.SourceDirectoryId == null || db.ScimDirectoryUsers
                     .Any(x => x.TenantId == tenantId && x.DirectoryId == membership.SourceDirectoryId && x.ActorId == actor.ActorId && x.DeletedAt == null && x.Active))
                 && !db.ScimDirectories
                     .Any(directory => directory.TenantId == tenantId && directory.State == ScimDirectoryState.Required
                         && db.ExternalIdentities.IgnoreQueryFilters(new[] { CorfedoQueryFilters.IdentityAccess })
                             .Any(x => x.ActorId == actor.ActorId && x.Issuer == directory.Issuer && x.SubjectMapping == directory.SubjectMapping)
                         && !db.ScimDirectoryUsers
                             .Any(x => x.TenantId == tenantId && x.DirectoryId == directory.DirectoryId && x.ActorId == actor.ActorId && x.DeletedAt == null))
             join role in (from grant in db.ActorGrants.Where(x => x.TenantId == tenantId).Select(x => new { x.ActorId, x.Role })
                     .Concat(from grant in db.GroupGrants join member in db.GroupMembers
                         on new { grant.TenantId, grant.GroupId } equals new { member.TenantId, member.GroupId }
                         where grant.TenantId == tenantId select new { member.ActorId, grant.Role })
                 group grant by grant.ActorId into roles
                 select new
                 {
                     ActorId = roles.Key,
                     Tenant = roles.Max(x => x.Role == TenantRole.AccessManager ? (long)AccessManagerRole.Tenant : 0L)
                         | roles.Max(x => x.Role == TenantRole.RepositoryAdministrator ? (long)RepositoryAdministratorRole.Tenant : 0L)
                         | roles.Max(x => x.Role == TenantRole.RepositoryReader ? (long)RepositoryReaderRole.Tenant : 0L)
                         | roles.Max(x => x.Role == TenantRole.SecurityManager ? (long)SecurityManagerRole.Tenant : 0L)
                         | roles.Max(x => x.Role == TenantRole.AiAdministrator ? (long)AiAdministratorRole.Tenant : 0L)
                         | roles.Max(x => x.Role == TenantRole.AuditReader ? (long)AuditReaderRole.Tenant : 0L)
                         | roles.Max(x => x.Role == TenantRole.IntegrationAdministrator ? (long)IntegrationAdministratorRole.Tenant : 0L),
                     Repository = roles.Max(x => x.Role == TenantRole.AccessManager ? (long)AccessManagerRole.Repository : 0L)
                         | roles.Max(x => x.Role == TenantRole.RepositoryAdministrator ? (long)RepositoryAdministratorRole.Repository : 0L)
                         | roles.Max(x => x.Role == TenantRole.RepositoryReader ? (long)RepositoryReaderRole.Repository : 0L)
                         | roles.Max(x => x.Role == TenantRole.SecurityManager ? (long)SecurityManagerRole.Repository : 0L)
                 }) on actor.ActorId equals role.ActorId into matched
             from role in matched.DefaultIfEmpty()
             let admin = actor.Kind == ActorKind.User && membership.Role == MembershipRole.Administrator
             let permissions = (admin ? (long)AdministratorRole.Tenant : membership.Role == MembershipRole.Member ? (long)MemberRole.Tenant : 0L)
                 | ((long?)role.Tenant ?? 0L)
             where (permissions & delegated & required) == required
             select new TenantAccessSnapshot
             {
                 TenantId = tenant.TenantId, ActorId = actor.ActorId, TenantName = tenant.Name,
                 TenantAccessRevision = tenantAccess.Revision, ActorSecurityRevision = actor.SecurityRevision,
                 Permissions = (TenantPermissions)(permissions & delegated)
             }).SingleOrDefault());

    private static readonly RepositoryPermissions BaseReaderRole = RoleExpansion.Of(BaseRepositoryRole.Reader, ActorKind.User);

    // The compiled form of Members for a set of actors, which tenant authorization reloads after their changes. It repeats the
    // conditions of Actors and Members, in a context bound to the workspace like TenantMemberQuery; TenantAuthorizationDeltaTests compares
    // both forms.
    private static readonly Func<CorfedoDbContext, Guid, Guid[], IAsyncEnumerable<ProductAccess>> MembersOfQuery =
        EF.CompileAsyncQuery((CorfedoDbContext db, Guid tenantId, Guid[] actorIds) =>
            (from tenant in db.Tenants.AsNoTracking()
            join tenantAccess in db.TenantAccessStates.AsNoTracking() on tenant.TenantId equals tenantAccess.TenantId
            from actor in db.Actors.IgnoreQueryFilters(new[] { CorfedoQueryFilters.IdentityAccess }).AsNoTracking()
            join membership in db.Memberships.AsNoTracking()
                on new { tenant.TenantId, actor.ActorId } equals new { membership.TenantId, membership.ActorId }
            where tenant.TenantId == tenantId && actorIds.Contains(actor.ActorId) && tenant.State == TenantState.Active
                && actor.State == ActorState.Active && (actor.Kind == ActorKind.User || actor.Kind == ActorKind.ServiceAccount)
                && db.Installations.IgnoreQueryFilters(new[] { CorfedoQueryFilters.InstallationAccess })
                    .Any(x => x.InstallationId == 1 && (x.SingleTenant != true || x.DefaultTenantId == tenant.TenantId))
                && membership.State == MembershipState.Active
                && (membership.SourceDirectoryId == null || db.ScimDirectoryUsers
                    .Any(x => x.TenantId == tenantId && x.DirectoryId == membership.SourceDirectoryId && x.ActorId == actor.ActorId && x.DeletedAt == null && x.Active))
                && !db.ScimDirectories
                    .Any(directory => directory.TenantId == tenantId && directory.State == ScimDirectoryState.Required
                        && db.ExternalIdentities.IgnoreQueryFilters(new[] { CorfedoQueryFilters.IdentityAccess })
                            .Any(x => x.ActorId == actor.ActorId && x.Issuer == directory.Issuer && x.SubjectMapping == directory.SubjectMapping)
                        && !db.ScimDirectoryUsers
                            .Any(x => x.TenantId == tenantId && x.DirectoryId == directory.DirectoryId && x.ActorId == actor.ActorId && x.DeletedAt == null))
            join role in (from grant in db.ActorGrants.Where(x => x.TenantId == tenantId).Select(x => new { x.ActorId, x.Role })
                    .Concat(from grant in db.GroupGrants join member in db.GroupMembers
                        on new { grant.TenantId, grant.GroupId } equals new { member.TenantId, member.GroupId }
                        where grant.TenantId == tenantId select new { member.ActorId, grant.Role })
                group grant by grant.ActorId into roles
                select new
                {
                    ActorId = roles.Key,
                    Tenant = roles.Max(x => x.Role == TenantRole.AccessManager ? (long)AccessManagerRole.Tenant : 0L)
                        | roles.Max(x => x.Role == TenantRole.RepositoryAdministrator ? (long)RepositoryAdministratorRole.Tenant : 0L)
                        | roles.Max(x => x.Role == TenantRole.RepositoryReader ? (long)RepositoryReaderRole.Tenant : 0L)
                        | roles.Max(x => x.Role == TenantRole.SecurityManager ? (long)SecurityManagerRole.Tenant : 0L)
                        | roles.Max(x => x.Role == TenantRole.AiAdministrator ? (long)AiAdministratorRole.Tenant : 0L)
                        | roles.Max(x => x.Role == TenantRole.AuditReader ? (long)AuditReaderRole.Tenant : 0L)
                        | roles.Max(x => x.Role == TenantRole.IntegrationAdministrator ? (long)IntegrationAdministratorRole.Tenant : 0L),
                    Repository = roles.Max(x => x.Role == TenantRole.AccessManager ? (long)AccessManagerRole.Repository : 0L)
                        | roles.Max(x => x.Role == TenantRole.RepositoryAdministrator ? (long)RepositoryAdministratorRole.Repository : 0L)
                        | roles.Max(x => x.Role == TenantRole.RepositoryReader ? (long)RepositoryReaderRole.Repository : 0L)
                        | roles.Max(x => x.Role == TenantRole.SecurityManager ? (long)SecurityManagerRole.Repository : 0L)
                }) on actor.ActorId equals role.ActorId into matched
            from role in matched.DefaultIfEmpty()
            let admin = actor.Kind == ActorKind.User && membership.Role == MembershipRole.Administrator
            select new ProductAccess
            {
                TenantId = tenant.TenantId, ActorId = actor.ActorId, TenantName = tenant.Name,
                AccessRevision = tenantAccess.Revision, SecurityRevision = actor.SecurityRevision, MemberRevision = membership.CredentialRevision,
                TenantPermissions = (TenantPermissions)(
                    (admin ? (long)AdministratorRole.Tenant : membership.Role == MembershipRole.Member ? (long)MemberRole.Tenant : 0L)
                    | ((long?)role.Tenant ?? 0L)),
                RepositoryPermissions = (RepositoryPermissions)(
                    (admin ? (long)AdministratorRole.Repository : 0L)
                    | ((long?)role.Repository ?? 0L)
                    | (actor.Kind == ActorKind.User && tenant.BaseRepositoryRole == BaseRepositoryRole.Reader ? (long)BaseReaderRole : 0L))
            }).TagWith("Tenant authorization actors"));

    /// <summary>The admitted members among the given actors, as <see cref="Members(CorfedoDbContext, Guid)"/> reads them.</summary>
    public static IAsyncEnumerable<ProductAccess> MembersOf(CorfedoDbContext db, Guid tenantId, Guid[] actorIds) => MembersOfQuery(db, tenantId, actorIds);

    /// <summary>The actor's tenant entitlements within the delegated ceiling, or null unless they include every required permission.</summary>
    public static Task<TenantAccessSnapshot?> TenantMember(CorfedoDbContext db, Guid tenantId, Guid actorId, TenantPermissions delegated,
        TenantPermissions required, CancellationToken cancellationToken) =>
        TenantMemberQuery(db, tenantId, actorId, (long)delegated, (long)required, cancellationToken);

    // Repositories that carry permissions; grants on other lifecycle states grant nothing.
    public static IQueryable<Repository> ActiveRepositories(CorfedoDbContext db, Guid tenantId) =>
        db.InScope(db.Repositories).AsNoTracking().Where(x => x.TenantId == tenantId && x.Lifecycle == RepositoryLifecycle.Active);

    // The actor's grants are grouped by repository with one aggregate per role, so the repositories meet them in one hash join
    // instead of a correlated subquery per repository and role.
    public static IQueryable<RepositoryAccessSnapshot> Repositories(CorfedoDbContext db, Guid tenantId, Guid actorId) =>
        from actor in Member(db, tenantId, actorId)
        from repository in ActiveRepositories(db, tenantId)
        join grant in Granted(db, tenantId, actorId) on repository.RepositoryId equals grant.RepositoryId into matched
        from grant in matched.DefaultIfEmpty()
        select new RepositoryAccessSnapshot
        {
            TenantId = actor.TenantId, ActorId = actor.ActorId, RepositoryId = repository.RepositoryId,
            Name = repository.CurrentName, RepositoryRevision = repository.Revision,
            TenantAccessRevision = actor.AccessRevision, ActorSecurityRevision = actor.SecurityRevision,
            Permissions = (RepositoryPermissions)((long)actor.RepositoryPermissions | ((long?)grant.Permissions ?? 0L))
        };

    /// <summary>
    /// Whether the actor is an admitted member whose entitlements include <paramref name="required"/> on every active repository. One
    /// row; the repositories are read only when the member's base permissions lack the requirement. The lacking repositories are
    /// counted rather than tested with EXISTS, which PostgreSQL would plan for the first row as a nested loop over the grants.
    /// </summary>
    public static IQueryable<bool> CoversAllRepositories(CorfedoDbContext db, Guid tenantId, Guid actorId, RepositoryPermissions required)
    {
        var requirement = (long)required;
        var granted = Granted(db, tenantId, actorId);
        return Member(db, tenantId, actorId).Select(actor => ((long)actor.RepositoryPermissions & requirement) == requirement
            || (from repository in ActiveRepositories(db, tenantId)
                join grant in granted on repository.RepositoryId equals grant.RepositoryId into matched
                from grant in matched.DefaultIfEmpty()
                where (((long)actor.RepositoryPermissions | ((long?)grant.Permissions ?? 0L)) & requirement) != requirement
                select repository.RepositoryId).Count() == 0);
    }

    // The actor's one member row as a derived table. Distinct keeps PostgreSQL from flattening it into the join with the
    // repositories, where the planner would estimate one row for the whole join and repeat the grant aggregates per repository.
    private static IQueryable<ProductAccess> Member(CorfedoDbContext db, Guid tenantId, Guid actorId) =>
        Members(db, tenantId, actorId).Distinct();

    // The repository permissions the actor's direct and group grants confer, per repository.
    private static IQueryable<RepositoryGrantPermissions> Granted(CorfedoDbContext db, Guid tenantId, Guid actorId)
    {
        var reader = (long)RoleExpansion.Of(RepositoryRole.Reader);
        var maintainer = (long)RoleExpansion.Of(RepositoryRole.Maintainer);
        var admin = (long)RoleExpansion.Of(RepositoryRole.Admin);
        var triage = (long)RoleExpansion.Of(RepositoryRole.Triage);
        var securityReader = (long)RoleExpansion.Of(RepositoryRole.SecurityReader);
        return from grant in db.InScope(db.RepositoryActorGrants).Where(x => x.TenantId == tenantId && x.ActorId == actorId)
                .Select(x => new { x.RepositoryId, x.Role })
                .Concat(from grant in db.InScope(db.RepositoryGroupGrants) join membership in db.InScope(db.GroupMembers)
                    on new { grant.TenantId, grant.GroupId } equals new { membership.TenantId, membership.GroupId }
                    where grant.TenantId == tenantId && membership.ActorId == actorId select new { grant.RepositoryId, grant.Role })
            group grant by grant.RepositoryId into grants
            select new RepositoryGrantPermissions
            {
                RepositoryId = grants.Key,
                Permissions = grants.Max(x => x.Role == RepositoryRole.Reader ? reader : 0L)
                    | grants.Max(x => x.Role == RepositoryRole.Maintainer ? maintainer : 0L)
                    | grants.Max(x => x.Role == RepositoryRole.Admin ? admin : 0L)
                    | grants.Max(x => x.Role == RepositoryRole.Triage ? triage : 0L)
                    | grants.Max(x => x.Role == RepositoryRole.SecurityReader ? securityReader : 0L)
            };
    }

    private sealed record RepositoryGrantPermissions
    {
        public required long RepositoryId { get; init; }
        public required long Permissions { get; init; }
    }
}

public sealed record ProductActor
{
    public required Guid TenantId { get; init; }
    public required Guid ActorId { get; init; }
    public required string TenantName { get; init; }
    public required ActorKind Kind { get; init; }
    public required BaseRepositoryRole BaseRole { get; init; }
    public required long AccessRevision { get; init; }
    public required long SecurityRevision { get; init; }
}

public sealed record ProductAccess
{
    public required Guid TenantId { get; init; }
    public required Guid ActorId { get; init; }
    public required string TenantName { get; init; }
    public required long AccessRevision { get; init; }
    public required long SecurityRevision { get; init; }
    /// <summary>The membership's credential revision: the member's access episode (<see cref="AccessStamp"/>).</summary>
    public required long MemberRevision { get; init; }
    public required TenantPermissions TenantPermissions { get; init; }
    public required RepositoryPermissions RepositoryPermissions { get; init; }

    /// <summary>The access episode this access was evaluated in, for work that takes effect later.</summary>
    public AccessStamp Stamp() => new() { TenantId = TenantId, ActorId = ActorId, MemberRevision = MemberRevision, SecurityRevision = SecurityRevision };
}

/// <summary>The conditions that withhold a membership's access; see <see cref="ProductAccessQueries.Conditions"/>.</summary>
public sealed record MembershipConditions
{
    public required TenantMembership Membership { get; init; }
    public required bool Suspended { get; init; }
    public required bool AccountDisabled { get; init; }
    public required bool DirectoryDeactivated { get; init; }
    public required bool NotProvisioned { get; init; }
}

/// <summary>
/// Whether a workspace's directories withhold a member's access, and why: the managing directory deactivated the member's directory user, or
/// a directory that requires provisioning covers the member and has no live user for them.
/// </summary>
public enum DirectoryStanding { Permitted, Deactivated, NotProvisioned }
