using System.Text;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Integrations.Apps;
using Corfedo.Features.Integrations.Teams.Client;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Features.Integrations.Teams;

/// <summary>
/// Teams app administration. Tenant apps are created as drafts, then given their Entra application, home tenant and write-only credential,
/// which is checked by requesting an app token from the home tenant outside any transaction: the app is Ready once Entra issues one, and the
/// outcome is the app's check record. The app's name and state are its shared row's (<see cref="IntegrationApps"/>), its Entra identity and
/// credential its <see cref="TeamsApp"/>. Deployment apps are listed and read but changed only through configuration, which also issues
/// their package versions (<see cref="ReconcileTeamsDeploymentApps"/>); a tenant app's package version is issued when its package is
/// downloaded.
/// </summary>
public sealed class TeamsAppHandlers(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller, AuditLog audit, AuditSource source,
    SecretStorage secrets, TeamsCredentials credentials, TeamsEntra entra, PlatformEvents events, HostingOptions hosting, TimeProvider time)
    : IOperationHandler<ListTeamsAppsRequest, ListTeamsAppsResponse>, IOperationHandler<GetTeamsAppRequest, GetTeamsAppResponse>,
        IOperationHandler<CreateTeamsAppRequest, CreateTeamsAppResponse>, IOperationHandler<SetTeamsAppCredentialsRequest, SetTeamsAppCredentialsResponse>,
        IOperationHandler<SetTeamsAppEnabledRequest, SetTeamsAppEnabledResponse>, IOperationHandler<IssueTeamsAppPackageRequest, IssueTeamsAppPackageResponse>,
        IOperationHandler<RemoveTeamsAppRequest, RemoveTeamsAppResponse>
{
    public async ValueTask<ListTeamsAppsResponse> Handle(ListTeamsAppsRequest request, CancellationToken cancellationToken)
    {
        var apps = await (from a in db.IntegrationApps.AsNoTracking()
                          join t in db.TeamsApps.AsNoTracking() on a.AppId equals t.AppId
                          where a.TenantId != null || a.State != IntegrationAppState.Disabled
                          orderby a.TenantId != null, a.Name, a.AppId
                          select new TeamsAppRows { App = a, Teams = t }).Take(ListTeamsAppsRequest.MaximumApps).ToListAsync(cancellationToken);
        return new() { Apps = apps.Select(Summary).ToArray() };
    }

    public async ValueTask<GetTeamsAppResponse> Handle(GetTeamsAppRequest request, CancellationToken cancellationToken) =>
        new() { App = await DetailAsync(await RowsAsync(db, request.AppId, cancellationToken) ?? throw IntegrationApps.NotFound(), cancellationToken) };

    public async ValueTask<CreateTeamsAppResponse> Handle(CreateTeamsAppRequest request, CancellationToken cancellationToken)
    {
        var shared = new IntegrationApp
        {
            AppId = Guid.NewGuid(), Provider = IntegrationProvider.Teams, TenantId = caller.TenantId, Name = request.Name, State = IntegrationAppState.Draft,
            CreatedAt = time.GetUtcNow()
        };
        var rows = new TeamsAppRows { App = shared, Teams = new TeamsApp { AppId = shared.AppId, TenantId = caller.TenantId, Audience = TeamsAppAudience.SingleOrganization } };
        db.IntegrationApps.Add(rows.App);
        db.TeamsApps.Add(rows.Teams);
        ChangeFeed.Record(db, ChangeKind.IntegrationApp, caller.TenantId, shared.AppId, shared.Revision);
        audit.Append(db, source, AuditActions.IntegrationAppCreated.For(Subject(shared)));
        await db.SaveChangesAsync(cancellationToken);
        return new() { App = await DetailAsync(rows, cancellationToken) };
    }

    public async ValueTask<SetTeamsAppCredentialsResponse> Handle(SetTeamsAppCredentialsRequest request, CancellationToken cancellationToken)
    {
        string? certificate = null;
        if (request.Certificate is { } data)
            certificate = TeamsCertificates.Normalize(data, request.CertificatePassword) ?? throw new OperationFailure(FailureCode.InvalidArgument,
                "The certificate could not be read. Use a PFX file with its password, or PEM with its private key.");
        TeamsAppRows rows;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            rows = await LockAsync(request.AppId, request.ExpectedRevision, cancellationToken);
            var (shared, app) = (rows.App, rows.Teams);
            if (shared.State == IntegrationAppState.Disabled) throw new OperationFailure(FailureCode.Conflict, "Enable the app before changing its credentials.");
            if (app.ApplicationId is { } current && (current != request.ApplicationId || app.HomeTenantId != request.HomeTenantId)
                && await db.IntegrationInstallations.AnyAsync(x => x.AppId == app.AppId, cancellationToken))
                throw new OperationFailure(FailureCode.Conflict, "The app is in a Microsoft tenant, so its application ID and directory ID cannot change.");
            if (certificate is null && request.ClientSecret is null && app.CredentialSecretId is null)
                throw new OperationFailure(FailureCode.InvalidArgument, "Enter a client secret or a certificate.");
            string[] changed = [.. app.ApplicationId != request.ApplicationId ? ["application_id"] : Array.Empty<string>(),
                .. app.HomeTenantId != request.HomeTenantId ? ["tenant_id"] : Array.Empty<string>(),
                .. request.ClientSecret is not null ? ["client_secret"] : Array.Empty<string>(), .. certificate is not null ? ["certificate"] : Array.Empty<string>()];
            Guid? replaced = null;
            (app.ApplicationId, app.HomeTenantId) = (request.ApplicationId, request.HomeTenantId);
            if ((request.ClientSecret ?? certificate) is { } credential)
            {
                replaced = app.CredentialSecretId;
                app.CredentialKind = certificate is null ? TeamsCredentialKind.Secret : TeamsCredentialKind.Certificate;
                app.CredentialSecretId = secrets.AddTenant(caller.TenantId, TeamsCredentials.Purpose(app.CredentialKind.Value), Encoding.UTF8.GetBytes(credential));
            }

            // A changed identity or credential is checked again before the app is Ready.
            if (changed.Length > 0) shared.State = IntegrationAppState.Draft;
            IntegrationApps.Announce(db, shared);
            audit.Append(db, source, AuditActions.IntegrationAppCredentialsChanged.For(Subject(shared), new() { Fields = changed }));
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException error) when (error.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                throw new OperationFailure(FailureCode.AlreadyExists, "Another Corfedo app has this application ID.");
            }

            if (replaced is { } old) await secrets.DeleteTenantAsync(old, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        db.ChangeTracker.Clear();
        return new() { App = await DetailAsync(await CheckAsync(rows.Teams, cancellationToken) ?? rows, cancellationToken) };
    }

    public async ValueTask<RemoveTeamsAppResponse> Handle(RemoveTeamsAppRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await IntegrationApps.LockPendingInstallsAsync(db, caller.TenantId, request.AppId, cancellationToken);
        var rows = await LockAsync(request.AppId, request.ExpectedRevision, cancellationToken);
        var (shared, app) = (rows.App, rows.Teams);
        var credential = app.CredentialSecretId;
        db.TeamsApps.Remove(app);
        await IntegrationApps.RemoveAsync(db, shared, cancellationToken);
        audit.Append(db, source, AuditActions.IntegrationAppRemoved.For(Subject(shared)));
        // The app's rows reference its credential, so the credential is deleted after the rows.
        await db.SaveChangesAsync(cancellationToken);
        if (credential is { } secret) await secrets.DeleteTenantAsync(secret, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { AppId = shared.AppId };
    }

    public async ValueTask<SetTeamsAppEnabledResponse> Handle(SetTeamsAppEnabledRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var rows = await LockAsync(request.AppId, request.ExpectedRevision, cancellationToken);
        var shared = rows.App;
        if (request.Enabled == (shared.State != IntegrationAppState.Disabled))
        {
            await transaction.CommitAsync(cancellationToken);
            return new() { App = await DetailAsync(rows, cancellationToken) };
        }
        var checkedOk = rows.Teams.CredentialSecretId is { } credential && await db.IntegrationAppChecks.AnyAsync(x => x.AppId == shared.AppId
            && x.CredentialId == credential && x.SucceededAt != null && (x.FailedAt == null || x.FailedAt < x.SucceededAt), cancellationToken);
        // Disabling revokes every installation of the app at its new revision.
        await IntegrationApps.SetEnabledAsync(db, events, shared, checkedOk ? IntegrationAppState.Ready : IntegrationAppState.Draft, request.Enabled,
            cancellationToken);
        audit.Append(db, source, request.Enabled ? AuditActions.IntegrationAppEnabled.For(Subject(shared)) : AuditActions.IntegrationAppDisabled.For(Subject(shared)));
        // Saves and commits the transaction with the revocation events.
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { App = await DetailAsync(rows, cancellationToken) };
    }

    public async ValueTask<IssueTeamsAppPackageResponse> Handle(IssueTeamsAppPackageRequest request, CancellationToken cancellationToken)
    {
        var rows = await RowsAsync(db, request.AppId, cancellationToken) ?? throw IntegrationApps.NotFound();
        if (rows.Teams.ApplicationId is null)
            throw new OperationFailure(FailureCode.Conflict, "Enter the app's application ID before downloading its package.");
        Uri website;
        if (rows.Teams.TenantId is null)
        {
            // Configuration issues a deployment app's version; the package is served only with the content that version was issued for.
            website = TeamsAddresses.DeploymentOrigin(hosting);
            if (rows.Teams.PackageVersion is null)
                throw new OperationFailure(FailureCode.Conflict, "This app is no longer configured, so it has no package.");
            if (!TeamsPackage.Fingerprint(rows.App.Name, rows.Teams.ApplicationId.Value, website).AsSpan().SequenceEqual(rows.Teams.PackageFingerprint))
                throw new OperationFailure(FailureCode.Unavailable, "The deployment's settings are changing. Try again in a minute.");
        }
        else
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var shared = await IntegrationApps.LockAsync(db, caller.TenantId, request.AppId, cancellationToken);
            await authorization.RequireDeclaredAsync(cancellationToken);
            var teams = await db.TeamsApps.SingleAsync(x => x.AppId == request.AppId, cancellationToken);
            // The address is read under the app's lock, so concurrent downloads issue versions in the order of the addresses they read.
            website = TeamsAddresses.WebhooksOrigin(hosting, await SlugAsync(cancellationToken), deploymentApp: false);
            if (TeamsPackage.Issue(teams, shared.Name, website)) await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            rows = new() { App = shared, Teams = teams };
        }
        var version = rows.Teams.PackageVersion!.Value;
        var manifest = TeamsPackage.Manifest(rows.App.Name, rows.Teams.ApplicationId!.Value, version, website);
        var file = new string([.. rows.App.Name.Select(c => char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c) : '-')]).Trim('-');
        return new() { FileName = $"{(file.Length == 0 ? "corfedo" : file)}-teams-{version}.0.0.zip", Package = TeamsPackage.Create(manifest) };
    }

    /// <summary>
    /// Requests an app token with the app's current credential from its home tenant and records the outcome on its check record; a success
    /// makes a draft Ready. Null when the app changed in the meantime, so a later save's check applies instead.
    /// </summary>
    private async Task<TeamsAppRows?> CheckAsync(TeamsApp app, CancellationToken cancellationToken)
    {
        if (app.CredentialSecretId is not { } credentialId || await credentials.LoadAsync(app, cancellationToken) is not { } credential) return null;
        string? failure = null;
        try
        {
            await entra.AppTokenAsync(credential, credential.HomeTenantId, cancellationToken);
        }
        catch (TeamsEntraFailure error)
        {
            failure = error.Code;
        }
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var shared = await db.IntegrationApps.FromSqlInterpolated(
                $"SELECT * FROM channels.integration_apps WHERE \"TenantId\" = {caller.TenantId} AND \"AppId\" = {app.AppId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        var current = await db.TeamsApps.SingleOrDefaultAsync(x => x.AppId == app.AppId, cancellationToken);
        if (shared is null || current?.CredentialSecretId != credentialId || current.ApplicationId != credential.ApplicationId
            || current.HomeTenantId != credential.HomeTenantId)
            return null;
        await IntegrationAppChecks.RecordAsync(db, app.AppId, credentialId, failure, time.GetUtcNow(), cancellationToken);
        if (failure is null && shared.State == IntegrationAppState.Draft)
        {
            shared.State = IntegrationAppState.Ready;
            IntegrationApps.Announce(db, shared);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new() { App = shared, Teams = current };
    }

    private async Task<TeamsAppRows> LockAsync(Guid appId, long expectedRevision, CancellationToken cancellationToken)
    {
        var shared = await IntegrationApps.LockAsync(db, caller.TenantId, appId, expectedRevision, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        var teams = await db.TeamsApps.SingleOrDefaultAsync(x => x.AppId == appId, cancellationToken) ?? throw IntegrationApps.NotFound();
        return new() { App = shared, Teams = teams };
    }

    private async Task<TeamsAppDetail> DetailAsync(TeamsAppRows rows, CancellationToken cancellationToken)
    {
        var (shared, app) = (rows.App, rows.Teams);
        var slug = await SlugAsync(cancellationToken);
        var deploymentApp = app.TenantId is null;
        var webhooks = TeamsAddresses.WebhooksOrigin(hosting, slug, deploymentApp);
        var callbacks = TeamsAddresses.CallbackOrigin(hosting, slug, deploymentApp);
        var check = app.CredentialSecretId is not { } credential ? null : await db.IntegrationAppChecks.AsNoTracking()
            .Where(x => x.AppId == app.AppId && x.CredentialId == credential)
            .Select(x => new TeamsAppCheckView { SucceededAt = x.SucceededAt, FailedAt = x.FailedAt, FailureCode = x.FailureCode }).SingleOrDefaultAsync(cancellationToken);
        return new()
        {
            Summary = Summary(rows), HomeTenantId = app.HomeTenantId, Credential = (TeamsCredentialType?)app.CredentialKind,
            MessagingEndpoint = TeamsAddresses.Messaging(webhooks, app.AppId).AbsoluteUri,
            ConsentRedirectUrl = TeamsAddresses.ConsentCallback(callbacks).AbsoluteUri,
            ForwardedConsentRedirectUrl = TeamsAddresses.ForwardedConsentCallback(webhooks).AbsoluteUri,
            LinkRedirectUrl = Links.LinkAddresses.Callback(callbacks).AbsoluteUri, Check = check
        };
    }

    internal static async Task<TeamsAppRows?> RowsAsync(CorfedoDbContext db, Guid appId, CancellationToken cancellationToken) =>
        await (from a in db.IntegrationApps.AsNoTracking()
               join t in db.TeamsApps.AsNoTracking() on a.AppId equals t.AppId
               where a.AppId == appId
               select new TeamsAppRows { App = a, Teams = t }).SingleOrDefaultAsync(cancellationToken);

    internal static TeamsAppSummary Summary(TeamsAppRows rows) => new()
    {
        AppId = rows.App.AppId, Kind = rows.App.TenantId is null ? TeamsAppKind.Deployment : TeamsAppKind.Tenant, Name = rows.App.Name,
        ApplicationId = rows.Teams.ApplicationId, Status = (TeamsAppStatus)rows.App.State, Revision = rows.App.Revision
    };

    private Task<string> SlugAsync(CancellationToken cancellationToken) =>
        db.Tenants.AsNoTracking().Where(x => x.TenantId == caller.TenantId).Select(x => x.Slug).SingleAsync(cancellationToken);

    private static AuditRef Subject(IntegrationApp app) => AuditRef.IntegrationApp(app.AppId, app.Name);
}

/// <summary>A Teams app's shared row and its Teams record.</summary>
internal sealed record TeamsAppRows
{
    public required IntegrationApp App { get; init; }
    public required TeamsApp Teams { get; init; }
}
