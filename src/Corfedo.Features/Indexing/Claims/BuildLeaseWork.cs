using Corfedo.Data.Context;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Indexing.Claims;

/// <summary>The build lease source (<see cref="BuildLeases"/>) that Control registers, with its lease duration (<c>Indexing:Builds:Lease</c>).</summary>
public sealed class BuildLeaseSource(EngineIndexingOptions options)
{
    public LeaseSource<Guid> Source { get; } = BuildLeases.Define(options.Lease);
}

/// <summary>
/// Corfedo Work operations on build leases inside the platform's EF transactions. An indexer holds a build as a remote holder: the claim's
/// owner is its incarnation and the epoch is its attempt number, so a lease is rebuilt from the attempt authority each call carries and the
/// token it returns is never read back. A pending build is due; leaving <c>Pending</c> for good makes it due for nothing. Revocation writes
/// only the build's state: the indexer's next call answers from it, and the lease expires and settles.
/// </summary>
public sealed class BuildClaimLeases(LeaseOperations operations, BuildLeaseSource source)
{
    /// <summary>The lease of attempt <paramref name="attempt"/> of <paramref name="build"/>, held by indexer incarnation <paramref name="incarnation"/>.</summary>
    public Lease<Guid> Lease(Guid build, Guid incarnation, long attempt) => new(source.Source, build, new OwnerId(incarnation), attempt);

    /// <summary>Claims a due build for an indexer incarnation in the caller's transaction, which holds the build's lock; null when it is not claimable.</summary>
    public async Task<Lease<Guid>?> ClaimAsync(CorfedoDbContext db, Guid build, Guid incarnation, CancellationToken cancellationToken)
    {
        var claims = await operations.ClaimAsync(db.Database.WorkTransaction(), source.Source, [build], 1, cancellationToken, new OwnerId(incarnation));
        return claims.Count == 0 ? null : claims[0].Lease;
    }

    /// <summary>Guards and so renews the lease, which locks the build until the transaction ends; false when the lease was lost.</summary>
    public async Task<bool> GuardAsync(CorfedoDbContext db, Lease<Guid> lease, CancellationToken cancellationToken)
    {
        try { await operations.GuardAsync(lease, db.Database.WorkTransaction(), cancellationToken); return true; }
        catch (LeaseLostException) { return false; }
    }

    /// <summary>Renews the lease in the caller's transaction; false when it was lost.</summary>
    public async Task<bool> RenewAsync(CorfedoDbContext db, Lease<Guid> lease, CancellationToken cancellationToken) =>
        (await operations.RenewAsync(lease, db.Database.WorkTransaction(), cancellationToken)).Valid;

    /// <summary>Ends a valid lease in the caller's transaction, leaving the build due for nothing; false when the lease was lost.</summary>
    public async Task<bool> EndAsync(CorfedoDbContext db, Lease<Guid> lease, CancellationToken cancellationToken)
    {
        try { await operations.EndAsync(lease, db.Database.WorkTransaction(), cancellationToken: cancellationToken); return true; }
        catch (LeaseLostException) { return false; }
    }

    /// <summary>Makes a build due at <paramref name="due"/>, or due for nothing with <see cref="Due.None"/>, in the caller's transaction.</summary>
    public async Task ScheduleAsync(CorfedoDbContext db, Guid build, Due due, CancellationToken cancellationToken) =>
        await operations.ScheduleAsync(db.Database.WorkTransaction(), source.Source, build, due, cancellationToken: cancellationToken);

    /// <summary>The build's committed or guarded lease expiry, as the caller's transaction sees it.</summary>
    public static Task<DateTimeOffset> ExpiresAtAsync(CorfedoDbContext db, Guid build, CancellationToken cancellationToken) =>
        db.IndexBuilds.Where(x => x.BuildId == build).Select(x => x.LeaseExpiresAt!.Value).SingleAsync(cancellationToken);
}
