using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Integrations.Installations;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Scheduling.Events;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Integrations.Apps;

/// <summary>
/// The state every provider's app shares (<see cref="IntegrationApp"/>). A write locks the app at its expected revision, advances the revision
/// and announces it as an <see cref="ChangeKind.IntegrationApp"/> change. Disabling and enabling also advance the revisions of the app's
/// installations, whose eligibility follows the app's; disabling publishes their revocations.
/// </summary>
public static class IntegrationApps
{
    /// <summary>Locks one of the tenant's apps at its expected revision for the caller's transaction.</summary>
    public static async Task<IntegrationApp> LockAsync(CorfedoDbContext db, Guid tenant, Guid appId, long expectedRevision, CancellationToken cancellationToken)
    {
        var app = await LockAsync(db, tenant, appId, cancellationToken);
        return app.Revision == expectedRevision ? app : throw new OperationFailure(FailureCode.RevisionChanged, "The app changed. Reload before editing.");
    }

    /// <summary>Locks one of the tenant's apps at any revision for the caller's transaction.</summary>
    public static async Task<IntegrationApp> LockAsync(CorfedoDbContext db, Guid tenant, Guid appId, CancellationToken cancellationToken) =>
        await db.IntegrationApps.FromSqlInterpolated(
                $"SELECT * FROM channels.integration_apps WHERE \"TenantId\" = {tenant} AND \"AppId\" = {appId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken) ?? throw NotFound();

    /// <summary>
    /// Locks the pending installs of one of the tenant's apps before its removal locks the app: completing an install locks its pending install
    /// before it adds an installation of the app, so both take their locks in this order.
    /// </summary>
    public static async Task LockPendingInstallsAsync(CorfedoDbContext db, Guid tenant, Guid appId, CancellationToken cancellationToken) =>
        await db.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM channels.integration_pending_installs WHERE \"TenantId\" = {tenant} AND \"AppId\" = {appId} FOR UPDATE", cancellationToken);

    /// <summary>
    /// Announces the removal of a locked app that no installation uses or used, and removes it in the caller's transaction: its checks, pending
    /// installs and their consent requests, and Socket Mode leases cascade. The provider's record and secrets are the caller's.
    /// </summary>
    public static async Task RemoveAsync(CorfedoDbContext db, IntegrationApp app, CancellationToken cancellationToken)
    {
        if (await db.IntegrationInstallations.AnyAsync(x => x.AppId == app.AppId, cancellationToken))
            throw new OperationFailure(FailureCode.Conflict, "Integrations use or used this app, so it cannot be removed.");
        Announce(db, app);
        db.IntegrationApps.Remove(app);
    }

    /// <summary>Advances the app's revision and announces it in the caller's transaction.</summary>
    public static void Announce(CorfedoDbContext db, IntegrationApp app)
    {
        app.Revision = checked(app.Revision + 1);
        ChangeFeed.Record(db, ChangeKind.IntegrationApp, app.TenantId, app.AppId, app.Revision);
    }

    /// <summary>
    /// Disables the app, or enables it in <paramref name="enabled"/>, in the caller's transaction: the app is announced and its installations
    /// advanced, and disabling publishes their revocations. Saving and committing are the caller's.
    /// </summary>
    public static async Task SetEnabledAsync(CorfedoDbContext db, PlatformEvents events, IntegrationApp app, IntegrationAppState enabled, bool enable,
        CancellationToken cancellationToken)
    {
        app.State = enable ? enabled : IntegrationAppState.Disabled;
        Announce(db, app);
        var revoked = await InstallationWriteHandlers.AdvanceAppAsync(db, app.AppId, cancellationToken);
        if (!enable)
            foreach (var installation in revoked) await events.PublishAsync(db, installation, cancellationToken);
    }

    public static OperationFailure NotFound() => new(FailureCode.NotFound, "The app does not exist.");
}
