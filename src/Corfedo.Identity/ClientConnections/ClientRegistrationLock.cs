using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;

namespace Corfedo.Identity.ClientConnections;

/// <summary>
/// Holds a shared lock on the client's application row for the caller's transaction, so maintenance retirement (which skips locked
/// rows) cannot delete a client while a grant for it is being issued.
/// </summary>
public static class ClientRegistrationLock
{
    /// <summary>Locks the client's application row, or returns null when the client does not exist.</summary>
    public static async Task<OpenIddictEntityFrameworkCoreApplication<Guid>?> TryAcquireAsync(CorfedoDbContext db, string clientId,
        CancellationToken cancellationToken)
    {
        var application = await db.Set<OpenIddictEntityFrameworkCoreApplication<Guid>>()
            .FromSqlInterpolated($"SELECT * FROM oauth.applications WHERE \"ClientId\" = {clientId} FOR SHARE")
            .AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (application is null) return null;
        // Framework request validation may have tracked this row before the lock.
        var tracked = db.ChangeTracker.Entries<OpenIddictEntityFrameworkCoreApplication<Guid>>().SingleOrDefault(x => x.Entity.Id == application.Id);
        if (tracked is not null) await tracked.ReloadAsync(cancellationToken);
        if (tracked is null) db.Attach(application);
        return tracked?.Entity ?? application;
    }

    public static async Task RequireAuthorizationAsync(CorfedoDbContext db, IOpenIddictApplicationManager applications,
        string clientId, CancellationToken cancellationToken)
    {
        var application = await TryAcquireAsync(db, clientId, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The client is not registered.");
        if (!await applications.HasPermissionAsync(application, OpenIddictConstants.Permissions.Endpoints.Authorization, cancellationToken))
            throw new OperationFailure(FailureCode.PermissionDenied, "The client is disabled.");
    }
}
