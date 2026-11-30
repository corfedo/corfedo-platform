using System.Text.Json.Nodes;
using Corfedo.Channel.Integrations.Installations;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Integrations.Installations;
using Corfedo.Features.Integrations.Links;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;
using Corfedo.Runtime.Scheduling.Events;

namespace Corfedo.Channel.Integrations.Slack;

/// <summary>
/// Installation lifecycle from Slack, processed in every state. <c>app_uninstalled</c> uninstalls the workspace's installation of the app.
/// <c>tokens_revoked</c> naming the bot user, or Slack rejecting the bot token (<see cref="RequireSlackReauthorization"/>), requires
/// reauthorization of an active installation; the user tokens it names remove those users' links. Uninstalled is final: events for a workspace
/// whose installation is uninstalled change nothing.
/// </summary>
public sealed class SlackLifecycle(OperationInvoker destination)
{
    public const string Source = "integrations.slack-lifecycle";

    /// <summary>Whether the event is a lifecycle event, which it then processes.</summary>
    public async Task<bool> HandleAsync(Guid appId, string team, JsonObject @event, CancellationToken cancellationToken)
    {
        var type = @event["type"] is JsonValue value && value.TryGetValue<string>(out var name) ? name : null;
        if (type is not ("app_uninstalled" or "tokens_revoked")) return false;
        if (await destination.InvokeSystemAsync(new ResolveInstallation { AppId = appId, ExternalWorkspaceId = team }, cancellationToken: cancellationToken)
            is not { } installation)
            return true;
        if (type == "app_uninstalled")
            await destination.InvokeSystemAsync(new UninstallSlackInstallation { TenantId = installation.TenantId, InstallationId = installation.InstallationId }, cancellationToken);
        else
        {
            var tokens = @event["tokens"] as JsonObject;
            await destination.InvokeSystemAsync(new RevokeSlackTokens
            {
                TenantId = installation.TenantId, InstallationId = installation.InstallationId, BotUserIds = Users(tokens?["bot"]), UserIds = Users(tokens?["oauth"])
            }, cancellationToken);
        }
        return true;
    }

    private static string[] Users(JsonNode? node) =>
        node is JsonArray users ? [.. users.OfType<JsonValue>().Select(x => x.TryGetValue<string>(out var id) ? id : null).OfType<string>().Distinct()] : [];
}

/// <summary>Uninstalls a Slack installation on the app's <c>app_uninstalled</c> event; an uninstalled installation stays as it is. Invoked for the installation's tenant.</summary>
[Operation("integrations.slack_installations.uninstall", PlatformRole.Integrations)]
public sealed record UninstallSlackInstallation : ITenantSystemOperation<Unit>
{
    public required Guid TenantId { get; init; }
    public required Guid InstallationId { get; init; }
}

/// <summary>
/// Applies Slack's <c>tokens_revoked</c>: removes the links of the users whose tokens it names, and requires reauthorization of an active
/// installation when it names the bot user. Invoked for the installation's tenant.
/// </summary>
[Operation("integrations.slack_installations.revoke_tokens", PlatformRole.Integrations)]
public sealed record RevokeSlackTokens : ITenantSystemOperation<Unit>
{
    public required Guid TenantId { get; init; }
    public required Guid InstallationId { get; init; }
    public required string[] BotUserIds { get; init; }
    public required string[] UserIds { get; init; }
}

/// <summary>Records that Slack rejected the installation's bot token, which requires reauthorization of an active installation. Invoked for the installation's tenant.</summary>
[Operation("integrations.slack_installations.token_rejected", PlatformRole.Integrations)]
public sealed record RequireSlackReauthorization : ITenantSystemOperation<Unit>
{
    public required Guid TenantId { get; init; }
    public required Guid InstallationId { get; init; }
}

/// <summary>
/// Each change locks the installation, advances its revision, is announced and audited with the <see cref="SlackLifecycle.Source"/> worker
/// source, and uninstall and reauthorization publish <see cref="IntegrationInstallationRevoked"/>, on which the installation's runs are cancelled.
/// </summary>
public sealed class SlackLifecycleHandlers(CorfedoDbContext db, AuditLog audit, SecretEncryption encryption, PlatformEvents events, TimeProvider time)
    : IOperationHandler<UninstallSlackInstallation, Unit>, IOperationHandler<RevokeSlackTokens, Unit>, IOperationHandler<RequireSlackReauthorization, Unit>
{
    public async ValueTask<Unit> Handle(UninstallSlackInstallation request, CancellationToken cancellationToken)
    {
        await ChangeAsync(request.TenantId, request.InstallationId, async (installation, source) =>
        {
            if (installation.State == IntegrationInstallationState.Uninstalled) return false;
            var credential = installation.CredentialSecretId;
            var links = await InstallationWriteHandlers.UninstallAsync(db, installation, time.GetUtcNow(), cancellationToken);
            Announce(installation, source, AuditActions.IntegrationUninstalled.For(Subject(installation), new() { Links = links }));
            await db.SaveChangesAsync(cancellationToken);
            if (credential is { } secret) await new SecretStorage(db, encryption).DeleteTenantAsync(secret, cancellationToken);
            return true;
        }, cancellationToken);
        return default;
    }

    public async ValueTask<Unit> Handle(RevokeSlackTokens request, CancellationToken cancellationToken)
    {
        await ChangeAsync(request.TenantId, request.InstallationId, async (installation, source) =>
        {
            if (installation.State == IntegrationInstallationState.Uninstalled) return false;
            var revokedLinks = db.IntegrationAccountLinks.Where(x => x.InstallationId == installation.InstallationId && request.UserIds.Contains(x.ExternalUserId));
            var links = await revokedLinks.AsNoTracking().ToListAsync(cancellationToken);
            // Links are append-only and removed by deletion.
            await revokedLinks.ExecuteDeleteAsync(cancellationToken);
            foreach (var link in links)
                audit.Append(db, source, AccountLinks.Unlinked(link, installation.ExternalWorkspaceName, AccountUnlinkCause.TokenRevoked));
            var revoked = request.BotUserIds.Contains(installation.BotUserId) && RequireReauthorization(installation, source);
            await db.SaveChangesAsync(cancellationToken);
            return revoked;
        }, cancellationToken);
        return default;
    }

    public async ValueTask<Unit> Handle(RequireSlackReauthorization request, CancellationToken cancellationToken)
    {
        await ChangeAsync(request.TenantId, request.InstallationId, async (installation, source) =>
        {
            var revoked = RequireReauthorization(installation, source);
            await db.SaveChangesAsync(cancellationToken);
            return revoked;
        }, cancellationToken);
        return default;
    }

    private bool RequireReauthorization(IntegrationInstallation installation, AuditSource source)
    {
        if (installation.State != IntegrationInstallationState.Active) return false;
        installation.State = IntegrationInstallationState.ReauthorizationRequired;
        Announce(installation, source, AuditActions.IntegrationReauthorizationRequired.For(Subject(installation)));
        return true;
    }

    private async Task ChangeAsync(Guid tenantId, Guid installationId, Func<IntegrationInstallation, AuditSource, Task<bool>> change,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var installation = await db.IntegrationInstallations.FromSqlInterpolated($"""
            SELECT * FROM channels.integration_installations WHERE "TenantId" = {tenantId} AND "InstallationId" = {installationId} FOR UPDATE
            """).SingleAsync(cancellationToken);
        var source = AuditSource.Worker(await audit.SystemActorAsync(db, cancellationToken), SlackLifecycle.Source, tenantId);
        if (!await change(installation, source))
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        await events.PublishAsync(db, new IntegrationInstallationRevoked { TenantId = tenantId, InstallationId = installationId, Revision = installation.Revision }, cancellationToken);
        await db.SaveChangesAsync(cancellationToken); await transaction.CommitAsync(cancellationToken);
    }

    private void Announce(IntegrationInstallation installation, AuditSource source, AuditEntry entry)
    {
        installation.Revision = checked(installation.Revision + 1);
        ChangeFeed.Record(db, ChangeKind.IntegrationInstallation, installation.TenantId, installation.InstallationId, installation.Revision);
        audit.Append(db, source, entry);
    }

    private static AuditRef Subject(IntegrationInstallation installation) =>
        AuditRef.IntegrationInstallation(installation.InstallationId, installation.ExternalWorkspaceName);
}
