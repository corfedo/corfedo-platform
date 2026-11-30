using System.Transactions;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Execution;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Authorization;
using Corfedo.Identity.NetworkPolicies;
using Corfedo.Identity.SignIn;
using Corfedo.Runtime.Snapshots;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.Sessions;

/// <summary>Authentication ingress starts independent Identity operations; tenant application operations keep their own scopes.</summary>
public sealed class AuthenticationSessions(DbContextOptions<CorfedoDbContext> options, TimeProvider time, AuditLog audit,
    SnapshotStore<Guid, StoredBrowserSession> sessions, SnapshotStore<Guid, TenantSignInPolicy> policies, SnapshotStore<Guid, TenantNetworkAccess> networks,
    NetworkAccessDenials denials) : IAuthenticationSessions
{
    /// <summary>The connection is enabled with the working revision at the stored issuer, and is in the tenant's allowed set.</summary>
    public async Task<bool> IsConnectionCurrentAsync(Guid connection, long revision, string issuer, Guid tenantId, CancellationToken cancellationToken)
    {
        if (await policies.GetAsync(tenantId, cancellationToken) is not { } policy || !SessionAdmission.Admits(policy, connection)) return false;
        using var suppressed = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        await using var db = Open();
        return await (from row in db.AcrossTenants(db.SignInConnections)
                      join working in db.AcrossTenants(db.SignInConnectionRevisions)
                          on new { row.TenantId, row.ConnectionId, Revision = row.WorkingRevision!.Value } equals new { working.TenantId, working.ConnectionId, working.Revision }
                      where row.ConnectionId == connection && row.State == SignInConnectionState.Enabled && working.Revision == revision && working.Issuer == issuer
                      select row).AnyAsync(cancellationToken);
    }

    public async Task<BrowserSessionContext?> GetBrowserContextAsync(SessionReference reference, Guid tenantId, CancellationToken cancellationToken = default)
    {
        if (!SessionAdmission.Valid(reference) || tenantId == Guid.Empty) return null;
        using var suppressed = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        await using var db = Open();
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken);
        var session = await SessionAdmission.ReadSession(db, reference.SessionId, cancellationToken);
        if (!SessionAdmission.Current(session, reference, time.GetUtcNow()) || session.TenantId != tenantId
            || await SessionAdmission.ReadPolicy(db, tenantId, cancellationToken) is not { } policy || !SessionAdmission.Admits(policy, reference.ConnectionId))
            return null;
        var installation = await InstallationQuery(db, cancellationToken);
        if (installation is null) return null;
        var workspaces = await Enterable(db, installation, reference.ActorId).OrderBy(x => x.Name).ThenBy(x => x.TenantId)
            .Select(x => new BrowserTenantChoice { TenantId = x.TenantId, Name = x.Name, Slug = x.Slug })
            .Take(BrowserSessionContext.WorkspaceLimit).ToArrayAsync(cancellationToken);
        var membership = await db.AcrossTenants(db.Memberships).IgnoreQueryFilters([CorfedoQueryFilters.SoftDeletion]).AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ActorId == reference.ActorId).Select(x => new { x.State, x.DisplayName, x.RemovedAt })
            .SingleOrDefaultAsync(cancellationToken);
        var email = await (from connection in db.AcrossTenants(db.SignInConnections)
                           join revision in db.AcrossTenants(db.SignInConnectionRevisions)
                               on new { connection.TenantId, connection.ConnectionId, Revision = connection.WorkingRevision!.Value }
                               equals new { revision.TenantId, revision.ConnectionId, revision.Revision }
                           join identity in db.ExternalIdentities.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess])
                               on new { revision.Issuer, revision.SubjectMapping } equals new { identity.Issuer, identity.SubjectMapping }
                           where connection.ConnectionId == reference.ConnectionId && identity.ActorId == reference.ActorId && identity.Email != null
                           orderby identity.Subject
                           select identity.Email).FirstOrDefaultAsync(cancellationToken);
        MemberStanding? standing = membership is null ? null
            // Admission keeps a removed, suspended member out until an administrator allows rejoining, before the directory's barrier.
            : membership.RemovedAt is not null
                ? membership.State == MembershipState.Suspended ? MemberStanding.Suspended
                : await ProductAccessQueries.RemovedByDirectoryAsync(db, tenantId, reference.ActorId, cancellationToken) ? MemberStanding.RemovedByDirectory : null
            : membership.State == MembershipState.Suspended ? MemberStanding.Suspended
            : await ProductAccessQueries.DirectoryStandingAsync(db, tenantId, reference.ActorId, cancellationToken) switch
            {
                DirectoryStanding.Deactivated => MemberStanding.DirectoryDeactivated, DirectoryStanding.NotProvisioned => MemberStanding.NotProvisioned,
                _ => MemberStanding.Active
            };
        await transaction.CommitAsync(cancellationToken);
        return new() { Session = SessionAdmission.Snapshot(session), SingleTenant = installation.SingleTenant == true, Workspaces = Array.AsReadOnly(workspaces),
            Standing = standing, DisplayName = membership is { RemovedAt: null } ? membership.DisplayName : null, Email = email };
    }

    public async Task<WorkspaceSignIn?> GetSignInAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        if (tenantId == Guid.Empty) return null;
        using var suppressed = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        await using var db = Open();
        var name = await db.AcrossTenants(db.Tenants).AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.State == TenantState.Active).Select(x => x.Name).SingleOrDefaultAsync(cancellationToken);
        if (name is null || await policies.GetAsync(tenantId, cancellationToken) is not { } policy) return null;
        return new() { Name = name, Connections = policy.Connections.Select(x => new WorkspaceSignInConnection
            { ConnectionId = x.ConnectionId, Name = x.Name, Preferred = x.Preferred }).ToArray() };
    }

    public async Task<CurrentSession?> RequireTenantSessionAsync(SessionReference reference, Guid tenantId, System.Net.IPAddress? address,
        CancellationToken cancellationToken = default)
    {
        if (!SessionAdmission.Valid(reference) || tenantId == Guid.Empty) return null;
        var session = await sessions.GetAsync(reference.SessionId, cancellationToken);
        if (!SessionAdmission.Current(session, reference, time.GetUtcNow()) || session.TenantId != tenantId) return null;
        var policy = await policies.GetAsync(tenantId, cancellationToken);
        if (policy is null || !SessionAdmission.Admits(policy, reference.ConnectionId)) return null;
        // An existing tenant always loads a value; a missing one fails closed.
        denials.Require(await networks.GetAsync(tenantId, cancellationToken)
            ?? throw new OperationFailure(FailureCode.Unavailable, "The workspace's network access is unavailable."), null, address, "browser", tenantId,
            reference.SessionId);
        return SessionAdmission.Snapshot(session);
    }

    public async Task<CurrentSession?> GetAsync(SessionReference reference, Guid tenantId, CancellationToken cancellationToken = default)
    {
        if (!SessionAdmission.Valid(reference)) return null;
        using var suppressed = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        await using var db = Open();
        var session = await SessionAdmission.ReadSession(db, reference.SessionId, cancellationToken);
        return SessionAdmission.Current(session, reference, time.GetUtcNow()) && session.TenantId == tenantId ? SessionAdmission.Snapshot(session) : null;
    }

    /// <summary>Completes a sign-in; <paramref name="request"/> is the sign-in request's metadata, recorded on its audit entries.</summary>
    public async Task<CurrentSession> CompleteAsync(ExternalAuthentication authentication, RequestOrigin request, SessionReference? link = null,
        CancellationToken cancellationToken = default)
    {
        using var suppressed = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        await using var db = Open();
        return await new AuthenticateExternalIdentity(db, audit, time)
            .RunAsync(authentication with { }, link is null ? null : link with { }, request, cancellationToken);
    }

    /// <summary>
    /// Records that a test or verification sign-in proved the identity with the key, when it exists. The test creates no identity and no
    /// session; the result is recorded separately for the session that started it.
    /// </summary>
    public async Task RecordProofAsync(string issuer, SignInSubjectMapping mapping, string subject, CancellationToken cancellationToken)
    {
        using var suppressed = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        await using var db = Open();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await IdentityLocks.LockSubjectAsync(db, issuer, mapping, subject, cancellationToken);
        if (await db.ExternalIdentities.SingleOrDefaultAsync(x => x.Issuer == issuer && x.SubjectMapping == mapping && x.Subject == subject, cancellationToken)
            is not { } identity) return;
        identity.VerifiedAt = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task RevokeAsync(SessionReference reference, RequestOrigin origin, CancellationToken cancellationToken = default)
    {
        using var suppressed = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        await using var db = Open();
        await new RevokeAuthenticationSession(db, audit, time)
            .RunAsync(reference with { }, origin, cancellationToken);
    }

    private static readonly Func<CorfedoDbContext, CancellationToken, Task<Installation?>> InstallationQuery = EF.CompileAsyncQuery(
        (CorfedoDbContext db, CancellationToken ct) => db.Installations.IgnoreQueryFilters(new[] { CorfedoQueryFilters.InstallationAccess }).AsNoTracking()
            .SingleOrDefault(x => x.InstallationId == 1));

    // Tenants the actor can enter: an active membership in an active tenant, only the default tenant on a single-tenant installation.
    private static IQueryable<Tenant> Enterable(CorfedoDbContext db, Installation installation, Guid actorId) =>
        from tenant in db.AcrossTenants(db.Tenants).AsNoTracking()
        where tenant.State == TenantState.Active && (installation.SingleTenant != true || tenant.TenantId == installation.DefaultTenantId)
            && db.AcrossTenants(db.Memberships)
                .Any(x => x.TenantId == tenant.TenantId && x.ActorId == actorId && x.State == MembershipState.Active)
            && ProductAccessQueries.DirectoryPermittedTenants(db, actorId).Contains(tenant.TenantId)
        select tenant;

    private CorfedoDbContext Open() => new(options, new() { Kind = DatabaseAccessKind.Identity });
}
