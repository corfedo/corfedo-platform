using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;
using Corfedo.Runtime.Scheduling.Events;

namespace Corfedo.Features.Integrations.Installations;

/// <summary>
/// Installation administration. Each write locks the installation at its expected revision, advances the revision and announces it as an
/// <see cref="ChangeKind.IntegrationInstallation"/> change in the same transaction. Suspension and uninstall publish
/// <see cref="IntegrationInstallationRevoked"/> with the new revision, on which the runs started through the installation are cancelled.
/// </summary>
public sealed class InstallationWriteHandlers(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller, AuditLog audit,
    AuditSource source, SecretStorage secrets, PlatformEvents events, TimeProvider time)
    : IOperationHandler<ChangeIntegrationInstallationRequest, ChangeIntegrationInstallationResponse>,
        IOperationHandler<SuspendIntegrationInstallationRequest, SuspendIntegrationInstallationResponse>,
        IOperationHandler<ResumeIntegrationInstallationRequest, ResumeIntegrationInstallationResponse>,
        IOperationHandler<UninstallIntegrationInstallationRequest, UninstallIntegrationInstallationResponse>
{
    public async ValueTask<ChangeIntegrationInstallationResponse> Handle(ChangeIntegrationInstallationRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var installation = await LockAsync(request.InstallationId, request.ExpectedRevision, cancellationToken);
        if (installation.State == IntegrationInstallationState.Uninstalled)
            throw new OperationFailure(FailureCode.Conflict, "An uninstalled integration cannot be changed.");
        if (request.ProfileId is { } profile && profile != installation.ProfileId
            && !await db.AgentProfiles.AnyAsync(x => x.ProfileId == profile && !x.IsDeleted, cancellationToken))
            throw new OperationFailure(FailureCode.NotFound, "The profile does not exist.");
        var selection = new IntegrationResourceSelection
        {
            Mode = (Data.Entities.Integrations.IntegrationSelectionMode)request.Selection.Mode, RepositoryIds = [.. request.Selection.RepositoryIds.Order()]
        };
        if (selection.RepositoryIds.Except(installation.Selection.RepositoryIds).ToArray() is { Length: > 0 } added
            && await authorization.Repositories(RepositoryPermissions.MetadataRead).CountAsync(x => added.Contains(x.RepositoryId), cancellationToken) != added.Length)
            throw new OperationFailure(FailureCode.NotFound, "A selected repository does not exist.");

        string[] changed =
        [
            .. request.ProfileId != installation.ProfileId ? ["profile"] : Array.Empty<string>(),
            .. selection.Mode != installation.Selection.Mode || !selection.RepositoryIds.SequenceEqual(installation.Selection.RepositoryIds)
                ? ["selection"] : Array.Empty<string>(),
            .. !request.Channels.Select(x => (x.Id, x.Name)).ToHashSet().SetEquals(installation.Channels.Select(x => (x.Id, x.Name)))
                ? ["channels"] : Array.Empty<string>(),
            .. (int)request.ChannelMode != (int)installation.ChannelMode ? ["channel_mode"] : Array.Empty<string>(),
        ];
        if (changed.Length > 0)
        {
            if (Narrows(installation.Selection, selection)) installation.AccessRevision = checked(installation.AccessRevision + 1);
            installation.ProfileId = request.ProfileId;
            installation.Selection = selection;
            installation.Channels = [.. request.Channels.Select(x => new InstallationChannel { Id = x.Id, Name = x.Name })];
            installation.ChannelMode = (Data.Entities.Integrations.IntegrationChannelMode)request.ChannelMode;
            Announce(installation, AuditActions.IntegrationChanged.For(Subject(installation), new() { Fields = changed }));
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new() { Installation = await InstallationViews.DetailAsync(db, authorization, time, installation, cancellationToken) };
    }

    public async ValueTask<SuspendIntegrationInstallationResponse> Handle(SuspendIntegrationInstallationRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var installation = await LockAsync(request.InstallationId, request.ExpectedRevision, cancellationToken);
        if (installation.State != IntegrationInstallationState.Active)
            throw new OperationFailure(FailureCode.Conflict, "Only an active integration can be suspended.");
        installation.State = IntegrationInstallationState.Suspended;
        Announce(installation, AuditActions.IntegrationSuspended.For(Subject(installation)));
        await RevokeAsync(installation, cancellationToken);
        return new() { Installation = await InstallationViews.DetailAsync(db, authorization, time, installation, cancellationToken) };
    }

    public async ValueTask<ResumeIntegrationInstallationResponse> Handle(ResumeIntegrationInstallationRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var installation = await LockAsync(request.InstallationId, request.ExpectedRevision, cancellationToken);
        if (installation.State != IntegrationInstallationState.Suspended)
            throw new OperationFailure(FailureCode.Conflict, "Only a suspended integration can be resumed.");
        installation.State = IntegrationInstallationState.Active;
        Announce(installation, AuditActions.IntegrationResumed.For(Subject(installation)));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Installation = await InstallationViews.DetailAsync(db, authorization, time, installation, cancellationToken) };
    }

    public async ValueTask<UninstallIntegrationInstallationResponse> Handle(UninstallIntegrationInstallationRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var installation = await LockAsync(request.InstallationId, request.ExpectedRevision, cancellationToken);
        if (installation.State == IntegrationInstallationState.Uninstalled)
            throw new OperationFailure(FailureCode.Conflict, "The integration is already uninstalled.");
        var credential = installation.CredentialSecretId;
        var links = await UninstallAsync(db, installation, time.GetUtcNow(), cancellationToken);
        Announce(installation, AuditActions.IntegrationUninstalled.For(Subject(installation), new() { Links = links }));
        await db.SaveChangesAsync(cancellationToken);
        if (credential is { } secret) await secrets.DeleteTenantAsync(secret, cancellationToken);
        await RevokeAsync(installation, cancellationToken);
        return new() { Installation = await InstallationViews.DetailAsync(db, authorization, time, installation, cancellationToken) };
    }

    /// <summary>
    /// Marks a locked installation uninstalled in the caller's transaction and removes its links, link requests and conversation bindings;
    /// the caller announces it, deletes the bot token's envelope after saving and publishes the revocation. Returns the removed links.
    /// </summary>
    public static async Task<int> UninstallAsync(CorfedoDbContext db, IntegrationInstallation installation, DateTimeOffset now, CancellationToken cancellationToken)
    {
        installation.State = IntegrationInstallationState.Uninstalled;
        installation.UninstalledAt = now;
        installation.CredentialSecretId = null;
        // Links are append-only and removed by deletion; a request's attempts go with it.
        var links = await db.IntegrationAccountLinks.Where(x => x.InstallationId == installation.InstallationId).ExecuteDeleteAsync(cancellationToken);
        await db.IntegrationLinkRequests.Where(x => x.InstallationId == installation.InstallationId).ExecuteDeleteAsync(cancellationToken);
        await db.IntegrationConversationBindings.Where(x => x.InstallationId == installation.InstallationId).ExecuteDeleteAsync(cancellationToken);
        return links;
    }

    /// <summary>
    /// Advances, in the caller's transaction, the revision of every installation of an app whose state changed, since its eligibility follows
    /// the app's; each is locked and announced. Returns the revocations to publish when the change ends their eligibility.
    /// </summary>
    public static async Task<IReadOnlyList<IntegrationInstallationRevoked>> AdvanceAppAsync(CorfedoDbContext db, Guid appId, CancellationToken cancellationToken)
    {
        // A context bound to a tenant advances only that tenant's installations; an unbound one advances a deployment app's in every tenant.
        var tenant = db.BoundTenantId;
        var advanced = await db.Database.SqlQuery<Advanced>($"""
            UPDATE channels.integration_installations SET "Revision" = "Revision" + 1
            WHERE "AppId" = {appId} AND "State" <> {(int)IntegrationInstallationState.Uninstalled}
                AND ({tenant}::uuid IS NULL OR "TenantId" = {tenant})
            RETURNING "TenantId", "InstallationId", "Revision"
            """).ToListAsync(cancellationToken);
        foreach (var installation in advanced)
            ChangeFeed.Record(db, ChangeKind.IntegrationInstallation, installation.TenantId, installation.InstallationId, installation.Revision);
        return [.. advanced.Select(x => new IntegrationInstallationRevoked { TenantId = x.TenantId, InstallationId = x.InstallationId, Revision = x.Revision })];
    }

    private sealed class Advanced
    {
        public Guid TenantId { get; init; }
        public Guid InstallationId { get; init; }
        public long Revision { get; init; }
    }

    private async Task<IntegrationInstallation> LockAsync(Guid installationId, long expectedRevision, CancellationToken cancellationToken)
    {
        var installation = await InstallationViews.LockAsync(db, caller.TenantId, installationId, expectedRevision, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        return installation;
    }

    private void Announce(IntegrationInstallation installation, AuditEntry entry)
    {
        installation.Revision = checked(installation.Revision + 1);
        ChangeFeed.Record(db, ChangeKind.IntegrationInstallation, installation.TenantId, installation.InstallationId, installation.Revision);
        audit.Append(db, source, entry);
    }

    // Saves and commits the transaction with the revocation event.
    private async Task RevokeAsync(IntegrationInstallation installation, CancellationToken cancellationToken)
    {
        await events.PublishAsync(db, new IntegrationInstallationRevoked
        {
            TenantId = installation.TenantId, InstallationId = installation.InstallationId, Revision = installation.Revision
        }, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await db.Database.CommitTransactionAsync(cancellationToken);
    }

    // A selection narrows when a repository it allowed is no longer allowed.
    private static bool Narrows(IntegrationResourceSelection from, IntegrationResourceSelection to) =>
        to.Mode == Data.Entities.Integrations.IntegrationSelectionMode.Only
        && (from.Mode == Data.Entities.Integrations.IntegrationSelectionMode.All || from.RepositoryIds.Except(to.RepositoryIds).Any());

    private static AuditRef Subject(IntegrationInstallation installation) =>
        AuditRef.IntegrationInstallation(installation.InstallationId, installation.ExternalWorkspaceName);
}
