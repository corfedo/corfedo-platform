using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Integrations.Links;
using Corfedo.Features.Integrations.Teams.Client;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Hosting;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using IntegrationSelectionMode = Corfedo.Data.Entities.Integrations.IntegrationSelectionMode;

namespace Corfedo.Features.Integrations.Teams.Binding;

/// <summary>
/// Binding a Microsoft tenant through Entra admin consent. Start records a pending binding: a pending install with its Teams record. A direct
/// binding completes from Entra's redirect in the session that started it; a forwarded one is confirmed by the administrator who started it
/// after the webhooks role recorded the consenting tenant. Completing and confirming check the tenant, request an app token from it outside any
/// transaction (Entra issues one only where the app's service principal exists), then create the installation in a transaction that holds the
/// (app, Entra tenant) lock and uses the pending binding. A database constraint enforces the ownership rule: an Entra tenant with an
/// installation of the app for another Corfedo tenant, in any state, is never bound to this one. A refused token request leaves the binding
/// to try again while it is valid.
/// </summary>
public sealed class TeamsBindingHandlers(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller, LinkSession session,
    TeamsCredentials credentials, TeamsEntra entra, HostingOptions hosting, AuditLog audit, AuditSource source, TimeProvider time)
    : IOperationHandler<StartTeamsBindingRequest, StartTeamsBindingResponse>, IOperationHandler<CompleteTeamsBindingRequest, CompleteTeamsBindingResponse>,
        IOperationHandler<ListTeamsBindingsRequest, ListTeamsBindingsResponse>, IOperationHandler<GetTeamsBindingRequest, GetTeamsBindingResponse>,
        IOperationHandler<ConfirmTeamsBindingRequest, ConfirmTeamsBindingResponse>, IOperationHandler<EndTeamsBindingRequest, EndTeamsBindingResponse>
{
    // Entra's codes for a client credentials request in a tenant without the app's service principal.
    private static readonly HashSet<string> NoServicePrincipal = ["AADSTS7000229", "AADSTS700016"];

    public async ValueTask<StartTeamsBindingResponse> Handle(StartTeamsBindingRequest request, CancellationToken cancellationToken)
    {
        var rows = await TeamsAppHandlers.RowsAsync(db, request.AppId, cancellationToken) ?? throw new OperationFailure(FailureCode.NotFound, "The app does not exist.");
        if (rows is not { App.State: IntegrationAppState.Ready, Teams.ApplicationId: { } applicationId }
            || await credentials.LoadAsync(rows.Teams, cancellationToken) is null)
            throw new OperationFailure(FailureCode.Conflict, "The app is not ready to add to Microsoft Teams.");
        var settings = request.Settings;
        var selection = new IntegrationResourceSelection { Mode = (IntegrationSelectionMode)settings.Selection.Mode,
            RepositoryIds = [.. settings.Selection.RepositoryIds.Order()] };
        if (!await db.AgentProfiles.AnyAsync(x => x.ProfileId == settings.ProfileId && !x.IsDeleted, cancellationToken))
            throw new OperationFailure(FailureCode.NotFound, "The profile does not exist.");
        if (selection.RepositoryIds.Length > 0 && await authorization.Repositories(RepositoryPermissions.MetadataRead)
                .CountAsync(x => selection.RepositoryIds.Contains(x.RepositoryId), cancellationToken) != selection.RepositoryIds.Length)
            throw new OperationFailure(FailureCode.NotFound, "A selected repository does not exist.");
        var now = time.GetUtcNow();
        var pending = new IntegrationPendingInstall
        {
            PendingId = Guid.NewGuid(), TenantId = caller.TenantId, ActorId = caller.ActorId, SessionId = session.SessionId, AppId = rows.App.AppId, CreatedAt = now,
            ExpiresAt = now + (request.Forwarded ? TeamsPendingBinding.ForwardedLifetime : IntegrationPendingInstall.Lifetime), ProfileId = settings.ProfileId,
            Selection = selection
        };
        db.IntegrationPendingInstalls.Add(pending);
        db.TeamsPendingBindings.Add(new TeamsPendingBinding
        {
            PendingId = pending.PendingId, TenantId = caller.TenantId, TenantName = settings.TenantName, Forwarded = request.Forwarded
        });
        await db.SaveChangesAsync(cancellationToken);
        var slug = await SlugAsync(cancellationToken);
        var deploymentApp = rows.Teams.TenantId is null;
        if (request.Forwarded)
        {
            return new()
            {
                PendingBindingId = pending.PendingId,
                Url = TeamsAddresses.ForwardedConsent(TeamsAddresses.WebhooksOrigin(hosting, slug, deploymentApp), pending.PendingId).AbsoluteUri,
            };
        }

        var state = TeamsAddresses.State(hosting, slug, deploymentApp, pending.PendingId);
        var redirect = TeamsAddresses.ConsentCallback(TeamsAddresses.CallbackOrigin(hosting, slug, deploymentApp));
        return new()
        {
            PendingBindingId = pending.PendingId,
            Url = TeamsAddresses.AdminConsent(TeamsAddresses.ConsentTenant(rows.Teams.HomeTenantId, deploymentApp), applicationId, redirect, state).AbsoluteUri
        };
    }

    public async ValueTask<CompleteTeamsBindingResponse> Handle(CompleteTeamsBindingRequest request, CancellationToken cancellationToken) =>
        new() { Result = await CompleteAsync(request, cancellationToken) };

    private async Task<TeamsBindingResult> CompleteAsync(CompleteTeamsBindingRequest request, CancellationToken cancellationToken)
    {
        var rows = await PendingAsync(request.PendingBindingId, cancellationToken);
        if (rows is null || rows.Binding.Forwarded) return Outcome(TeamsBindingOutcome.Expired);
        if (rows.Pending.ActorId != caller.ActorId || rows.Pending.SessionId != session.SessionId) return Outcome(TeamsBindingOutcome.OtherSession);
        if (!Open(rows)) return Outcome(TeamsBindingOutcome.Expired);
        if (!request.AdminConsent || request.Tenant is not { } tenant) return await FinalAsync(rows, TeamsBindingOutcome.Declined, cancellationToken);
        return await BindAsync(rows, tenant, cancellationToken);
    }

    public async ValueTask<ConfirmTeamsBindingResponse> Handle(ConfirmTeamsBindingRequest request, CancellationToken cancellationToken) =>
        new() { Result = await ConfirmAsync(request, cancellationToken) };

    private async Task<TeamsBindingResult> ConfirmAsync(ConfirmTeamsBindingRequest request, CancellationToken cancellationToken)
    {
        var rows = await PendingAsync(request.PendingBindingId, cancellationToken);
        if (rows is null || !rows.Binding.Forwarded || rows.Pending.ActorId != caller.ActorId) throw NotFound();
        if (!Open(rows) || rows.Binding is not { Consent: TeamsConsentOutcome.Granted, ConsentTenantId: { } tenant })
            throw new OperationFailure(FailureCode.Conflict, "This request has no admin consent to confirm.");
        return await BindAsync(rows, tenant, cancellationToken);
    }

    public async ValueTask<ListTeamsBindingsResponse> Handle(ListTeamsBindingsRequest request, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var rows = await Views().Where(x => x.Pending.UsedAt == null && x.Binding.End == null && x.Pending.ExpiresAt > now
                && x.Binding.Consent != TeamsConsentOutcome.Declined)
            .OrderBy(x => x.Pending.CreatedAt).Take(ListTeamsBindingsRequest.MaximumRequests).ToListAsync(cancellationToken);
        var slug = await SlugAsync(cancellationToken);
        return new() { Bindings = rows.Select(x => View(x, slug, null)).ToArray() };
    }

    public async ValueTask<GetTeamsBindingResponse> Handle(GetTeamsBindingRequest request, CancellationToken cancellationToken) =>
        new() { Binding = await ViewAsync(request.PendingBindingId, cancellationToken) };

    public async ValueTask<EndTeamsBindingResponse> Handle(EndTeamsBindingRequest request, CancellationToken cancellationToken)
    {
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            var rows = await LockAsync(request.PendingBindingId, cancellationToken);
            if (rows is null || !rows.Binding.Forwarded || rows.Pending.ActorId != caller.ActorId) throw NotFound();
            var granted = rows.Binding.Consent == TeamsConsentOutcome.Granted;
            if (!Open(rows) || rows.Binding.Consent == TeamsConsentOutcome.Declined || request.Ending == TeamsBindingEnding.Rejected != granted)
                throw new OperationFailure(FailureCode.Conflict, granted ? "Reject or confirm the admin consent." : "This request cannot be changed any more.");
            var now = time.GetUtcNow();
            rows.Pending.UsedAt = now;
            (rows.Binding.End, rows.Binding.EndedAt) = (request.Ending == TeamsBindingEnding.Rejected ? TeamsBindingEnd.Rejected : TeamsBindingEnd.Cancelled, now);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        db.ChangeTracker.Clear();
        return new() { Binding = await ViewAsync(request.PendingBindingId, cancellationToken) };
    }

    private async Task<TeamsBindingResult> BindAsync(PendingRows rows, Guid tenant, CancellationToken cancellationToken)
    {
        var app = await TeamsAppHandlers.RowsAsync(db, rows.Pending.AppId, cancellationToken);
        if (app is not { App.State: IntegrationAppState.Ready, Teams.ApplicationId: { } applicationId }
            || await credentials.LoadAsync(app.Teams, cancellationToken) is not { } credential)
            return Outcome(TeamsBindingOutcome.AppUnavailable);
        if (app.Teams.TenantId is not null && tenant != app.Teams.HomeTenantId) return await FinalAsync(rows, TeamsBindingOutcome.TenantMismatch, cancellationToken);
        try
        {
            await entra.AppTokenAsync(credential, tenant, cancellationToken);
        }
        catch (TeamsEntraFailure failure)
        {
            return new()
            {
                Outcome = NoServicePrincipal.Contains(failure.Code) ? TeamsBindingOutcome.ConsentNotFound : TeamsBindingOutcome.EntraError, EntraErrorCode = failure.Code
            };
        }
        try
        {
            return await InstallAsync(app.App, applicationId, rows.Pending.PendingId, tenant, cancellationToken);
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.ExclusionViolation })
        {
            db.ChangeTracker.Clear();
            return await FinalAsync(rows, TeamsBindingOutcome.TenantBoundToAnotherTenant, cancellationToken);
        }
    }

    private async Task<TeamsBindingResult> InstallAsync(IntegrationApp app, Guid applicationId, Guid pendingId, Guid tenant, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var rows = await LockAsync(pendingId, cancellationToken);
        if (rows is null || !Open(rows)) return Outcome(TeamsBindingOutcome.Expired);
        var workspace = tenant.ToString("D");
        // Bindings of one app to one Entra tenant serialize, whichever Corfedo tenant starts them.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({"teams-binding:" + app.AppId.ToString("N") + ":" + workspace}, 0))", cancellationToken);
        var now = time.GetUtcNow();
        Use(rows, now, confirmed: true);
        // The tenant's installation of the app in the Entra tenant keeps its settings; the exclusion constraint refuses one for another tenant's.
        var installationId = await db.IntegrationInstallations.AsNoTracking()
            .Where(x => x.AppId == app.AppId && x.ExternalWorkspaceId == workspace && x.State != IntegrationInstallationState.Uninstalled)
            .Select(x => (Guid?)x.InstallationId).SingleOrDefaultAsync(cancellationToken);
        if (installationId is null)
        {
            var installation = new IntegrationInstallation
            {
                InstallationId = Guid.NewGuid(), TenantId = caller.TenantId, Provider = IntegrationProvider.Teams, AppId = app.AppId, ExternalWorkspaceId = workspace,
                ExternalWorkspaceName = rows.Binding.TenantName, BotUserId = TeamsAddresses.BotId(applicationId), State = IntegrationInstallationState.Active,
                InstalledByActorId = caller.ActorId, InstalledAt = now, ProfileId = rows.Pending.ProfileId, Selection = rows.Pending.Selection
            };
            db.IntegrationInstallations.Add(installation);
            audit.Append(db, source, AuditActions.IntegrationInstalled.For(AuditRef.IntegrationInstallation(installation.InstallationId, installation.ExternalWorkspaceName))
                .With(AuditReferenceRole.Owner, AuditRef.IntegrationApp(app.AppId, app.Name)));
            ChangeFeed.Record(db, ChangeKind.IntegrationInstallation, caller.TenantId, installation.InstallationId, installation.Revision);
            installationId = installation.InstallationId;
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Outcome = TeamsBindingOutcome.Bound, InstallationId = installationId };
    }

    /// <summary>Uses the pending binding with an outcome that trying again would not change.</summary>
    private async Task<TeamsBindingResult> FinalAsync(PendingRows pending, TeamsBindingOutcome outcome, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var rows = await LockAsync(pending.Pending.PendingId, cancellationToken);
        if (rows is null || !Open(rows)) return Outcome(TeamsBindingOutcome.Expired);
        Use(rows, time.GetUtcNow(), confirmed: false);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Outcome(outcome);
    }

    // A forwarded binding that binds is confirmed; one that cannot bind is only used.
    private static void Use(PendingRows rows, DateTimeOffset now, bool confirmed)
    {
        rows.Pending.UsedAt = now;
        if (rows.Binding.Forwarded && confirmed) (rows.Binding.End, rows.Binding.EndedAt) = (TeamsBindingEnd.Confirmed, now);
    }

    private bool Open(PendingRows rows) => rows.Pending.UsedAt is null && rows.Binding.End is null && rows.Pending.ExpiresAt > time.GetUtcNow();

    private async Task<PendingRows?> PendingAsync(Guid pendingId, CancellationToken cancellationToken) =>
        await (from p in db.IntegrationPendingInstalls.AsNoTracking()
               join b in db.TeamsPendingBindings.AsNoTracking() on p.PendingId equals b.PendingId
               where p.PendingId == pendingId
               select new PendingRows { Pending = p, Binding = b }).SingleOrDefaultAsync(cancellationToken);

    private async Task<PendingRows?> LockAsync(Guid pendingId, CancellationToken cancellationToken)
    {
        var pending = await db.IntegrationPendingInstalls.FromSqlInterpolated($"""
            SELECT * FROM channels.integration_pending_installs WHERE "TenantId" = {caller.TenantId} AND "PendingId" = {pendingId} FOR UPDATE
            """).SingleOrDefaultAsync(cancellationToken);
        var binding = pending is null ? null : await db.TeamsPendingBindings.SingleOrDefaultAsync(x => x.PendingId == pendingId, cancellationToken);
        return binding is null ? null : new() { Pending = pending!, Binding = binding };
    }

    private IQueryable<ViewRows> Views() =>
        from p in db.IntegrationPendingInstalls.AsNoTracking()
        join b in db.TeamsPendingBindings.AsNoTracking() on p.PendingId equals b.PendingId
        join a in db.IntegrationApps.AsNoTracking() on p.AppId equals a.AppId
        join t in db.TeamsApps.AsNoTracking() on p.AppId equals t.AppId
        where b.Forwarded && p.ActorId == caller.ActorId
        select new ViewRows { Pending = p, Binding = b, AppName = a.Name, DeploymentApp = t.TenantId == null };

    private async Task<TeamsBindingView> ViewAsync(Guid pendingId, CancellationToken cancellationToken)
    {
        var rows = await Views().Where(x => x.Pending.PendingId == pendingId).SingleOrDefaultAsync(cancellationToken) ?? throw NotFound();
        Guid? installation = null;
        if (rows.Binding is { End: TeamsBindingEnd.Confirmed, ConsentTenantId: { } tenant })
        {
            var workspace = tenant.ToString("D");
            installation = await db.IntegrationInstallations.AsNoTracking()
                .Where(x => x.AppId == rows.Pending.AppId && x.ExternalWorkspaceId == workspace && x.State != IntegrationInstallationState.Uninstalled)
                .Select(x => (Guid?)x.InstallationId).SingleOrDefaultAsync(cancellationToken);
        }
        return View(rows, await SlugAsync(cancellationToken), installation);
    }

    private TeamsBindingView View(ViewRows rows, string slug, Guid? installation)
    {
        var (pending, binding) = (rows.Pending, rows.Binding);
        var status = binding.End switch
        {
            TeamsBindingEnd.Confirmed => TeamsBindingStatus.Confirmed,
            TeamsBindingEnd.Rejected => TeamsBindingStatus.Rejected,
            TeamsBindingEnd.Cancelled => TeamsBindingStatus.Cancelled,
            _ when binding.Consent == TeamsConsentOutcome.Declined => TeamsBindingStatus.Declined,
            _ when pending.UsedAt is not null || pending.ExpiresAt <= time.GetUtcNow() => TeamsBindingStatus.Expired,
            _ when binding.Consent == TeamsConsentOutcome.Granted => TeamsBindingStatus.Granted,
            _ => TeamsBindingStatus.Waiting
        };
        return new()
        {
            PendingBindingId = pending.PendingId, AppId = pending.AppId, AppName = rows.AppName, TenantName = binding.TenantName, Status = status,
            CreatedAt = pending.CreatedAt, ExpiresAt = pending.ExpiresAt,
            ConsentLink = TeamsAddresses.ForwardedConsent(TeamsAddresses.WebhooksOrigin(hosting, slug, rows.DeploymentApp), pending.PendingId).AbsoluteUri,
            ConsentTenantId = binding.ConsentTenantId, ConsentAt = binding.ConsentAt, InstallationId = installation
        };
    }

    private Task<string> SlugAsync(CancellationToken cancellationToken) =>
        db.Tenants.AsNoTracking().Where(x => x.TenantId == caller.TenantId).Select(x => x.Slug).SingleAsync(cancellationToken);

    private static OperationFailure NotFound() => new(FailureCode.NotFound, "The request does not exist.");
    private static TeamsBindingResult Outcome(TeamsBindingOutcome outcome) => new() { Outcome = outcome };

    private sealed record PendingRows
    {
        public required IntegrationPendingInstall Pending { get; init; }
        public required TeamsPendingBinding Binding { get; init; }
    }

    private sealed record ViewRows
    {
        public required IntegrationPendingInstall Pending { get; init; }
        public required TeamsPendingBinding Binding { get; init; }
        public required string AppName { get; init; }
        public required bool DeploymentApp { get; init; }
    }
}
