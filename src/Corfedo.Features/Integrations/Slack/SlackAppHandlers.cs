using System.Text;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Integrations.Apps;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Corfedo.Runtime.Scheduling.Events;

namespace Corfedo.Features.Integrations.Slack;

/// <summary>
/// Slack app administration. Tenant apps are created as drafts with a manifest, then given their Slack identity and write-only credentials.
/// The app's name and state are its shared row's (<see cref="IntegrationApps"/>), its Slack identity and credentials its
/// <see cref="SlackApp"/>. Deployment apps are listed and read but changed only through configuration.
/// </summary>
public sealed class SlackAppHandlers(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller, AuditLog audit, AuditSource source,
    SecretStorage secrets, PlatformEvents events, HostingOptions hosting, TimeProvider time)
    : IOperationHandler<ListSlackAppsRequest, ListSlackAppsResponse>, IOperationHandler<GetSlackAppRequest, GetSlackAppResponse>,
        IOperationHandler<CreateSlackAppRequest, CreateSlackAppResponse>, IOperationHandler<SetSlackAppCredentialsRequest, SetSlackAppCredentialsResponse>,
        IOperationHandler<SetSlackAppEnabledRequest, SetSlackAppEnabledResponse>, IOperationHandler<RemoveSlackAppRequest, RemoveSlackAppResponse>
{
    public const string ClientSecretPurpose = "slack-client-secret", SigningSecretPurpose = "slack-signing-secret", AppTokenPurpose = "slack-app-token";

    public async ValueTask<ListSlackAppsResponse> Handle(ListSlackAppsRequest request, CancellationToken cancellationToken)
    {
        var apps = await (from a in db.IntegrationApps.AsNoTracking()
                          join s in db.SlackApps.AsNoTracking() on a.AppId equals s.AppId
                          where a.TenantId != null || a.State != IntegrationAppState.Disabled
                          orderby a.TenantId != null, a.Name, a.AppId
                          select new SlackAppRows { App = a, Slack = s }).Take(ListSlackAppsRequest.MaximumApps).ToListAsync(cancellationToken);
        return new() { Apps = apps.Select(Summary).ToArray() };
    }

    public async ValueTask<GetSlackAppResponse> Handle(GetSlackAppRequest request, CancellationToken cancellationToken)
    {
        var app = await (from a in db.IntegrationApps.AsNoTracking()
                         join s in db.SlackApps.AsNoTracking() on a.AppId equals s.AppId
                         where a.AppId == request.AppId
                         select new SlackAppRows { App = a, Slack = s }).SingleOrDefaultAsync(cancellationToken) ?? throw IntegrationApps.NotFound();
        return new() { App = await DetailAsync(app, cancellationToken) };
    }

    public async ValueTask<CreateSlackAppResponse> Handle(CreateSlackAppRequest request, CancellationToken cancellationToken)
    {
        var shared = new IntegrationApp
        {
            AppId = Guid.NewGuid(), Provider = IntegrationProvider.Slack, TenantId = caller.TenantId, Name = request.Name, State = IntegrationAppState.Draft,
            CreatedAt = time.GetUtcNow()
        };
        var app = new SlackAppRows { App = shared, Slack = new SlackApp { AppId = shared.AppId, TenantId = caller.TenantId, Ingress = (SlackAppIngress)request.Ingress } };
        db.IntegrationApps.Add(app.App);
        db.SlackApps.Add(app.Slack);
        ChangeFeed.Record(db, ChangeKind.IntegrationApp, caller.TenantId, shared.AppId, shared.Revision);
        audit.Append(db, source, AuditActions.IntegrationAppCreated.For(Subject(shared)));
        await db.SaveChangesAsync(cancellationToken);
        return new() { App = await DetailAsync(app, cancellationToken) };
    }

    public async ValueTask<SetSlackAppCredentialsResponse> Handle(SetSlackAppCredentialsRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var rows = await LockAsync(request.AppId, request.ExpectedRevision, cancellationToken);
        var (shared, app) = (rows.App, rows.Slack);
        if (shared.State == IntegrationAppState.Disabled) throw new OperationFailure(FailureCode.Conflict, "Enable the app before changing its credentials.");
        if (app.Ingress == SlackAppIngress.Http && request.AppToken is not null || app.Ingress == SlackAppIngress.Socket && request.SigningSecret is not null)
            throw new OperationFailure(FailureCode.InvalidArgument, "An app with HTTP requests has a signing secret; an app with Socket Mode has an app-level token.");
        if (app.SlackAppId is { } current && current != request.SlackAppId && await db.IntegrationInstallations
                .AnyAsync(x => x.AppId == app.AppId, cancellationToken))
            throw new OperationFailure(FailureCode.Conflict, "The app has installations, so its Slack app ID cannot change.");
        string[] changed = [.. app.SlackAppId != request.SlackAppId ? ["app_id"] : Array.Empty<string>(),
            .. app.ClientId != request.ClientId ? ["client_id"] : Array.Empty<string>(), .. request.ClientSecret is not null ? ["client_secret"] : Array.Empty<string>(),
            .. request.SigningSecret is not null ? ["signing_secret"] : Array.Empty<string>(), .. request.AppToken is not null ? ["app_token"] : Array.Empty<string>()];
        var replaced = new List<(Guid Id, bool Verification)>();
        app.SlackAppId = request.SlackAppId;
        app.ClientId = request.ClientId;
        if (request.ClientSecret is { } clientSecret)
        {
            if (app.ClientSecretId is { } old) replaced.Add((old, false));
            app.ClientSecretId = secrets.AddTenant(caller.TenantId, ClientSecretPurpose, Encoding.UTF8.GetBytes(clientSecret));
        }

        if (request.SigningSecret is { } signingSecret)
        {
            if (app.SigningSecretId is { } old) replaced.Add((old, true));
            app.SigningSecretId = secrets.AddVerification(caller.TenantId, SigningSecretPurpose, Encoding.UTF8.GetBytes(signingSecret));
        }

        if (request.AppToken is { } appToken)
        {
            if (app.AppTokenSecretId is { } old) replaced.Add((old, false));
            app.AppTokenSecretId = secrets.AddTenant(caller.TenantId, AppTokenPurpose, Encoding.UTF8.GetBytes(appToken));
        }

        shared.State = Complete(app) ? IntegrationAppState.Ready : IntegrationAppState.Draft;
        IntegrationApps.Announce(db, shared);
        audit.Append(db, source, AuditActions.IntegrationAppCredentialsChanged.For(Subject(shared), new() { Fields = changed }));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            throw new OperationFailure(FailureCode.AlreadyExists, "Another Corfedo app has this Slack app ID.");
        }

        foreach (var (id, verification) in replaced)
            _ = verification ? await secrets.DeleteVerificationAsync(id, cancellationToken) : await secrets.DeleteTenantAsync(id, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { App = await DetailAsync(rows, cancellationToken) };
    }

    public async ValueTask<RemoveSlackAppResponse> Handle(RemoveSlackAppRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await IntegrationApps.LockPendingInstallsAsync(db, caller.TenantId, request.AppId, cancellationToken);
        var rows = await LockAsync(request.AppId, request.ExpectedRevision, cancellationToken);
        var (shared, app) = (rows.App, rows.Slack);
        (Guid? Id, bool Verification)[] secretIds = [(app.ClientSecretId, false), (app.SigningSecretId, true), (app.AppTokenSecretId, false)];
        db.SlackApps.Remove(app);
        await IntegrationApps.RemoveAsync(db, shared, cancellationToken);
        audit.Append(db, source, AuditActions.IntegrationAppRemoved.For(Subject(shared)));
        // The app's rows reference its secrets, so the secrets are deleted after the rows.
        await db.SaveChangesAsync(cancellationToken);
        foreach (var (id, verification) in secretIds)
            if (id is { } secret) _ = verification ? await secrets.DeleteVerificationAsync(secret, cancellationToken) : await secrets.DeleteTenantAsync(secret, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { AppId = shared.AppId };
    }

    public async ValueTask<SetSlackAppEnabledResponse> Handle(SetSlackAppEnabledRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var rows = await LockAsync(request.AppId, request.ExpectedRevision, cancellationToken);
        var shared = rows.App;
        if (request.Enabled == (shared.State != IntegrationAppState.Disabled))
        {
            await transaction.CommitAsync(cancellationToken);
            return new() { App = await DetailAsync(rows, cancellationToken) };
        }
        // Disabling revokes every installation of the app at its new revision.
        await IntegrationApps.SetEnabledAsync(db, events, shared, Complete(rows.Slack) ? IntegrationAppState.Ready : IntegrationAppState.Draft, request.Enabled,
            cancellationToken);
        audit.Append(db, source, request.Enabled ? AuditActions.IntegrationAppEnabled.For(Subject(shared)) : AuditActions.IntegrationAppDisabled.For(Subject(shared)));
        // Saves and commits the transaction with the revocation events.
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { App = await DetailAsync(rows, cancellationToken) };
    }

    private async Task<SlackAppRows> LockAsync(Guid appId, long expectedRevision, CancellationToken cancellationToken)
    {
        var shared = await IntegrationApps.LockAsync(db, caller.TenantId, appId, expectedRevision, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        var slack = await db.SlackApps.SingleOrDefaultAsync(x => x.AppId == appId, cancellationToken) ?? throw IntegrationApps.NotFound();
        return new() { App = shared, Slack = slack };
    }

    private async Task<SlackAppDetail> DetailAsync(SlackAppRows rows, CancellationToken cancellationToken)
    {
        var (shared, app) = (rows.App, rows.Slack);
        var slug = await db.Tenants.AsNoTracking().Where(x => x.TenantId == caller.TenantId).Select(x => x.Slug).SingleAsync(cancellationToken);
        var origin = hosting.WorkspaceOrigin(slug);
        var tenantApp = app.TenantId is not null;
        // A deployment app serves every tenant, so Slack calls it on the deployment's base origin.
        var requestOrigin = tenantApp ? origin : hosting.FinderOrigin ?? hosting.PublicOrigin!;
        var credential = app.Ingress == SlackAppIngress.Http ? app.SigningSecretId : app.AppTokenSecretId;
        var check = credential is null ? null : await db.IntegrationAppChecks.AsNoTracking().Where(x => x.AppId == app.AppId && x.CredentialId == credential)
            .Select(x => new SlackAppCheckView { SucceededAt = x.SucceededAt, FailedAt = x.FailedAt, FailureCode = x.FailureCode }).SingleOrDefaultAsync(cancellationToken);
        return new()
        {
            Summary = Summary(rows), ClientId = app.ClientId, ClientSecretSet = app.ClientSecretId is not null || !tenantApp,
            SigningSecretSet = app.SigningSecretId is not null || !tenantApp, AppTokenSet = app.AppTokenSecretId is not null,
            Manifest = tenantApp ? SlackManifest.Create(shared.Name, app.Ingress, origin, app.AppId) : null,
            RequestUrl = app.Ingress == SlackAppIngress.Http ? SlackAddresses.Request(requestOrigin, app.AppId).AbsoluteUri : null,
            InstallRedirectUrl = SlackAddresses.InstallCallback(SlackAddresses.CallbackOrigin(hosting, slug, !tenantApp)).AbsoluteUri,
            LinkRedirectUrl = Links.LinkAddresses.Callback(SlackAddresses.CallbackOrigin(hosting, slug, !tenantApp)).AbsoluteUri, Check = check
        };
    }

    internal static SlackAppSummary Summary(SlackAppRows rows) => new()
    {
        AppId = rows.App.AppId, Kind = rows.App.TenantId is null ? SlackAppKind.Deployment : SlackAppKind.Tenant, Name = rows.App.Name,
        Ingress = (SlackAppIngressMode)rows.Slack.Ingress, SlackAppId = rows.Slack.SlackAppId, Status = (SlackAppStatus)rows.App.State,
        Revision = rows.App.Revision
    };

    // An app with HTTP ingress has nothing left to check once its credentials are set: Slack's request URL verification checks the signing
    // secret. The app-level token of a Socket Mode app is checked by opening a connection, which the integrations role does.
    private static bool Complete(SlackApp app) =>
        app.Ingress == SlackAppIngress.Http && app.SlackAppId is not null && app.ClientId is not null && app.ClientSecretId is not null && app.SigningSecretId is not null;

    private static AuditRef Subject(IntegrationApp app) => AuditRef.IntegrationApp(app.AppId, app.Name);
}

/// <summary>A Slack app's shared row and its Slack record.</summary>
internal sealed record SlackAppRows
{
    public required IntegrationApp App { get; init; }
    public required SlackApp Slack { get; init; }
}
