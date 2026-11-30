using System.Text;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Integrations.Links;
using Corfedo.Features.Integrations.Slack.Client;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Features.Integrations.Slack;

/// <summary>
/// The Slack install flow. Start records a pending install for the caller's session; complete consumes it in a first transaction, exchanges
/// the code and checks the token outside any transaction, then creates or reinstalls the installation in a second transaction that holds
/// the (app, workspace) lock. A database constraint enforces the ownership rule: a workspace with an installation of the app for another
/// tenant, in any state, is never installed for this one.
/// </summary>
public sealed class SlackInstallHandlers(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller, LinkSession session,
    SlackWebApi slack, SlackDeploymentApps deployment,
    SecretStorage secrets, HostingOptions hosting, AuditLog audit, AuditSource source, TimeProvider time)
    : IOperationHandler<StartSlackInstallRequest, StartSlackInstallResponse>, IOperationHandler<CompleteSlackInstallRequest, CompleteSlackInstallResponse>
{
    public const string AuthorizeUrl = "https://slack.com/oauth/v2/authorize";
    public const string BotTokenPurpose = "slack-bot-token";

    public async ValueTask<StartSlackInstallResponse> Handle(StartSlackInstallRequest request, CancellationToken cancellationToken)
    {
        var rows = await AppAsync(request.AppId, cancellationToken) ?? throw new OperationFailure(FailureCode.NotFound, "The app does not exist.");
        var app = rows.Slack;
        if (rows.App.State != IntegrationAppState.Ready || app.TenantId is null && deployment.Find(app.AppId) is null)
            throw new OperationFailure(FailureCode.Conflict, "The app is not ready to install.");
        var selection = new IntegrationResourceSelection();
        if (request.Settings is { } settings)
        {
            selection = new() { Mode = (Data.Entities.Integrations.IntegrationSelectionMode)settings.Selection.Mode,
                RepositoryIds = [.. settings.Selection.RepositoryIds.Order()] };
            if (!await db.AgentProfiles.AnyAsync(x => x.ProfileId == settings.ProfileId && !x.IsDeleted, cancellationToken))
                throw new OperationFailure(FailureCode.NotFound, "The profile does not exist.");
            if (selection.RepositoryIds.Length > 0 && await authorization.Repositories(RepositoryPermissions.MetadataRead)
                    .CountAsync(x => selection.RepositoryIds.Contains(x.RepositoryId), cancellationToken) != selection.RepositoryIds.Length)
                throw new OperationFailure(FailureCode.NotFound, "A selected repository does not exist.");
        }
        // Reconnecting an installation opens its own workspace in Slack.
        var team = request.InstallationId is { } installationId
            ? await db.IntegrationInstallations.Where(x => x.InstallationId == installationId && x.AppId == app.AppId
                    && x.State != IntegrationInstallationState.Uninstalled).Select(x => x.ExternalWorkspaceId).SingleOrDefaultAsync(cancellationToken)
                ?? throw new OperationFailure(FailureCode.NotFound, "The integration does not exist.")
            : null;
        var now = time.GetUtcNow();
        var pending = new IntegrationPendingInstall
        {
            PendingId = Guid.NewGuid(), TenantId = caller.TenantId, ActorId = caller.ActorId, SessionId = session.SessionId, AppId = app.AppId,
            CreatedAt = now, ExpiresAt = now + IntegrationPendingInstall.Lifetime, ProfileId = request.Settings?.ProfileId, Selection = selection
        };
        db.IntegrationPendingInstalls.Add(pending);
        await db.SaveChangesAsync(cancellationToken);
        var slug = await SlugAsync(cancellationToken);
        var parameters = new Dictionary<string, string>
        {
            ["client_id"] = app.ClientId!, ["scope"] = string.Join(',', SlackManifest.BotScopes),
            ["state"] = SlackAddresses.State(hosting, slug, app.TenantId is null, pending.PendingId.ToString("D")),
            ["redirect_uri"] = Redirect(app, slug).AbsoluteUri
        };
        if (team is not null) parameters["team"] = team;
        var address = AuthorizeUrl + "?" + string.Join('&', parameters.Select(x => x.Key + "=" + Uri.EscapeDataString(x.Value)));
        return new() { PendingInstallId = pending.PendingId, AuthorizationUrl = address };
    }

    public async ValueTask<CompleteSlackInstallResponse> Handle(CompleteSlackInstallRequest request, CancellationToken cancellationToken)
    {
        IntegrationPendingInstall pending;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            var locked = await db.IntegrationPendingInstalls.FromSqlInterpolated($"""
                SELECT * FROM channels.integration_pending_installs WHERE "TenantId" = {caller.TenantId} AND "PendingId" = {request.PendingInstallId} FOR UPDATE
                """).SingleOrDefaultAsync(cancellationToken);
            if (locked is null) return Outcome(SlackInstallOutcome.Expired);
            if (locked.ActorId != caller.ActorId || locked.SessionId != session.SessionId) return Outcome(SlackInstallOutcome.OtherSession);
            if (locked.UsedAt is not null || locked.ExpiresAt <= time.GetUtcNow()) return Outcome(SlackInstallOutcome.Expired);
            locked.UsedAt = time.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            pending = locked;
        }
        db.ChangeTracker.Clear();

        var rows = await AppAsync(pending.AppId, cancellationToken);
        if (rows is not { App.State: IntegrationAppState.Ready, Slack: { SlackAppId: { } slackAppId, ClientId: { } clientId } app })
            return Outcome(SlackInstallOutcome.AppUnavailable);
        var clientSecret = app.TenantId is null ? deployment.Find(app.AppId)?.ClientSecret
            : Encoding.UTF8.GetString(await secrets.ReadTenantAsync(app.ClientSecretId!.Value, SlackAppHandlers.ClientSecretPurpose, cancellationToken));
        if (clientSecret is null) return Outcome(SlackInstallOutcome.AppUnavailable);

        SlackInstallGrant grant;
        try
        {
            grant = await slack.ExchangeInstallCodeAsync(clientId, clientSecret, request.Code, Redirect(app, await SlugAsync(cancellationToken)).AbsoluteUri,
                cancellationToken);
            if (grant.AppId != slackAppId) return Outcome(SlackInstallOutcome.AppMismatch);
            if (grant.EnterpriseInstall) return Outcome(SlackInstallOutcome.EnterpriseInstall);
            if (SlackManifest.BotScopes.Except(grant.Scopes).Any()) return Outcome(SlackInstallOutcome.ScopeMissing);
            if (grant.BotToken.Length == 0 || grant.BotUserId.Length is 0 or > 64 || grant.TeamId.Length is 0 or > 64) return Outcome(SlackInstallOutcome.SlackError);
            var identity = await slack.AuthTestAsync(grant.BotToken, cancellationToken);
            if (identity.TeamId != grant.TeamId || identity.UserId != grant.BotUserId) return Outcome(SlackInstallOutcome.SlackError);
        }
        catch (SlackCallFailure failure)
        {
            return new() { Outcome = SlackInstallOutcome.SlackError, SlackErrorCode = failure.ErrorCode };
        }

        try
        {
            return await InstallAsync(rows.App, pending, grant, cancellationToken);
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.ExclusionViolation })
        {
            return Outcome(SlackInstallOutcome.WorkspaceBoundToAnotherTenant);
        }
    }

    private async Task<CompleteSlackInstallResponse> InstallAsync(IntegrationApp app, IntegrationPendingInstall pending, SlackInstallGrant grant,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Installs of one app into one workspace serialize, whichever tenant starts them.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({"slack-install:" + app.AppId.ToString("N") + ":" + grant.TeamId}, 0))", cancellationToken);
        // The tenant's own installations of the app in the workspace; the exclusion constraint refuses one for another tenant's.
        var earlier = await db.IntegrationInstallations.AsNoTracking()
            .Where(x => x.AppId == app.AppId && x.ExternalWorkspaceId == grant.TeamId).Select(x => new { x.InstallationId, x.State })
            .ToListAsync(cancellationToken);
        var now = time.GetUtcNow();
        var token = secrets.AddTenant(caller.TenantId, BotTokenPurpose, Encoding.UTF8.GetBytes(grant.BotToken));
        IntegrationInstallation installation;
        Guid? replaced = null;
        if (earlier.SingleOrDefault(x => x.State != IntegrationInstallationState.Uninstalled) is { } current)
        {
            installation = await db.IntegrationInstallations.FromSqlInterpolated(
                $"SELECT * FROM channels.integration_installations WHERE \"TenantId\" = {caller.TenantId} AND \"InstallationId\" = {current.InstallationId} FOR UPDATE")
                .SingleAsync(cancellationToken);
            replaced = installation.CredentialSecretId;
            installation.CredentialSecretId = token;
            installation.Scopes = [.. grant.Scopes];
            installation.BotUserId = grant.BotUserId;
            installation.ExternalWorkspaceName = Truncate(grant.TeamName);
            // A reinstall restores an installation whose token Slack rejected; a suspension stays an administrator's decision.
            if (installation.State == IntegrationInstallationState.ReauthorizationRequired) installation.State = IntegrationInstallationState.Active;
            installation.Revision = checked(installation.Revision + 1);
            audit.Append(db, source, AuditActions.IntegrationReinstalled.For(Subject(installation)).With(AuditReferenceRole.Owner, AuditRef.IntegrationApp(app.AppId, app.Name)));
        }
        else
        {
            installation = new IntegrationInstallation
            {
                InstallationId = Guid.NewGuid(), TenantId = caller.TenantId, Provider = IntegrationProvider.Slack, AppId = app.AppId,
                ExternalWorkspaceId = grant.TeamId, ExternalWorkspaceName = Truncate(grant.TeamName), BotUserId = grant.BotUserId, CredentialSecretId = token,
                Scopes = [.. grant.Scopes], State = IntegrationInstallationState.Active, InstalledByActorId = caller.ActorId, InstalledAt = now,
                ProfileId = pending.ProfileId, Selection = pending.Selection
            };
            db.IntegrationInstallations.Add(installation);
            audit.Append(db, source, AuditActions.IntegrationInstalled.For(Subject(installation)).With(AuditReferenceRole.Owner, AuditRef.IntegrationApp(app.AppId, app.Name)));
        }
        ChangeFeed.Record(db, ChangeKind.IntegrationInstallation, caller.TenantId, installation.InstallationId, installation.Revision);
        await db.SaveChangesAsync(cancellationToken);
        if (replaced is { } old) await secrets.DeleteTenantAsync(old, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Outcome = SlackInstallOutcome.Installed, InstallationId = installation.InstallationId };
    }

    private async Task<SlackAppRows?> AppAsync(Guid appId, CancellationToken cancellationToken) =>
        await (from a in db.IntegrationApps.AsNoTracking()
               join s in db.SlackApps.AsNoTracking() on a.AppId equals s.AppId
               where a.AppId == appId
               select new SlackAppRows { App = a, Slack = s }).SingleOrDefaultAsync(cancellationToken);

    // Slack returns to the install callback of the administrator's workspace, where the session is, directly or through the finder.
    private Uri Redirect(SlackApp app, string slug) => SlackAddresses.InstallCallback(SlackAddresses.CallbackOrigin(hosting, slug, app.TenantId is null));

    private Task<string> SlugAsync(CancellationToken cancellationToken) =>
        db.Tenants.AsNoTracking().Where(x => x.TenantId == caller.TenantId).Select(x => x.Slug).SingleAsync(cancellationToken);

    private static string Truncate(string name) => name.Length <= 200 ? name : name[..200];
    private static AuditRef Subject(IntegrationInstallation installation) => AuditRef.IntegrationInstallation(installation.InstallationId, installation.ExternalWorkspaceName);
    private static CompleteSlackInstallResponse Outcome(SlackInstallOutcome outcome) => new() { Outcome = outcome };
}
