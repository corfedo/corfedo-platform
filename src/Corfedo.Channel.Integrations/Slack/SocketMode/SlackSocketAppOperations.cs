using System.Text;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Apps;
using Corfedo.Features.Integrations.Slack;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Channel.Integrations.Slack.SocketMode;

/// <summary>The tenant apps that connect over Socket Mode: enabled, with a Slack app ID, client credentials and an app-level token. Invoked unbound.</summary>
[Operation("integrations.slack_socket_apps.list", PlatformRole.Integrations)]
public sealed record ListSlackSocketApps : IInstallationOperation<SlackSocketApp[]>;

/// <summary>The app-level token a Socket Mode connection opens with. Invoked for the app's tenant.</summary>
[Operation("integrations.slack_socket_apps.app_token", PlatformRole.Integrations)]
public sealed record ReadSlackAppToken : ITenantSystemOperation<string>
{
    public required Guid TenantId { get; init; }
    public required Guid AppTokenSecretId { get; init; }
}

/// <summary>
/// Records a connection's outcome as the check of the app-level token (<see cref="IntegrationAppChecks"/>); without a failure, a draft app whose
/// connection was opened with its current token and named its Slack app becomes ready. Returns whether it became ready. Invoked for the app's
/// tenant.
/// </summary>
[Operation("integrations.slack_socket_apps.checked", PlatformRole.Integrations)]
public sealed record RecordSlackSocketCheck : ITenantSystemOperation<bool>
{
    public Guid TenantId => App.TenantId;
    public required SlackSocketApp App { get; init; }
    public string? Failure { get; init; }
}

public sealed class SlackSocketAppHandlers(CorfedoDbContext db, SecretEncryption encryption, AuditLog audit, TimeProvider time)
    : IOperationHandler<ListSlackSocketApps, SlackSocketApp[]>, IOperationHandler<ReadSlackAppToken, string>, IOperationHandler<RecordSlackSocketCheck, bool>
{
    public async ValueTask<SlackSocketApp[]> Handle(ListSlackSocketApps request, CancellationToken cancellationToken) =>
        await (from x in db.AcrossTenants(db.SlackApps).AsNoTracking()
               join a in db.AcrossTenants(db.IntegrationApps).AsNoTracking() on x.AppId equals a.AppId
               where x.Ingress == SlackAppIngress.Socket && a.State != IntegrationAppState.Disabled && x.TenantId != null && x.SlackAppId != null
                   && x.ClientId != null && x.ClientSecretId != null && x.AppTokenSecretId != null
               select x)
            .Select(x => new SlackSocketApp { AppId = x.AppId, TenantId = x.TenantId!.Value, SlackAppId = x.SlackAppId!, AppTokenSecretId = x.AppTokenSecretId!.Value })
            .ToArrayAsync(cancellationToken);

    public async ValueTask<string> Handle(ReadSlackAppToken request, CancellationToken cancellationToken) =>
        Encoding.UTF8.GetString(await new SecretStorage(db, encryption).ReadTenantAsync(request.AppTokenSecretId, SlackAppHandlers.AppTokenPurpose,
            cancellationToken));

    public async ValueTask<bool> Handle(RecordSlackSocketCheck request, CancellationToken cancellationToken)
    {
        var app = request.App;
        await IntegrationAppChecks.RecordAsync(db, app.AppId, app.AppTokenSecretId, request.Failure, time.GetUtcNow(), cancellationToken);
        if (request.Failure is not null) return false;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var draft = await db.IntegrationApps.FromSqlInterpolated($"""
            SELECT g.* FROM channels.integration_apps g JOIN channels.slack_apps s ON s."AppId" = g."AppId"
            WHERE g."TenantId" = {app.TenantId} AND g."AppId" = {app.AppId} AND g."State" = {(int)IntegrationAppState.Draft}
                AND s."AppTokenSecretId" = {app.AppTokenSecretId} AND s."ClientSecretId" IS NOT NULL AND s."SlackAppId" = {app.SlackAppId} FOR UPDATE
            """).SingleOrDefaultAsync(cancellationToken);
        if (draft is null) return false;
        draft.State = IntegrationAppState.Ready;
        IntegrationApps.Announce(db, draft);
        audit.Append(db, AuditSource.Worker(await audit.SystemActorAsync(db, cancellationToken), SlackSocketSupervisor.Source, app.TenantId),
            AuditActions.IntegrationAppReady.For(AuditRef.IntegrationApp(draft.AppId, draft.Name)));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
