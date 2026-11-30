using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.System;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Runtime.Persistence.Storage;

/// <summary>
/// The installation's storage identity (<see cref="SharedStorageClaim"/>, <c>system.shared_storage</c>): a GUID that the first
/// <c>artifact-storage configure</c> generates, stores in the database and writes to the namespace's marker, and that the platform's
/// processes take from the database (<see cref="SharedStorageBinding"/>). A claim is pending until the configuration that made it
/// completes and activates it, and it stays bound to the target it was claimed for. No process uses a namespace whose marker belongs to
/// another installation.
/// </summary>
public static class SharedStorageIdentity
{
    /// <summary>
    /// Claims the namespace of <paramref name="options"/> for the installation and returns its identity; every step can be repeated after
    /// a crash. The target is inspected first: a marker that is not a storage identity or a store that cannot be read fails. Without a
    /// claim, an empty namespace without a marker and outside every other marked namespace gets a pending claim pinned to this target,
    /// then the marker; a namespace with a marker is refused, and so is a database that <paramref name="databaseHoldsStorage"/> says
    /// already holds storage state of a namespace it has no claim for. With a claim, an equal marker continues, a different one is
    /// refused, and a missing one is created only while the claim is pending and the namespace is still empty. A claim for another target
    /// is refused. The marker is written under a lock of the claim, which activation (<see cref="ActivateAsync"/>) also takes.
    /// </summary>
    public static async Task<Guid> ClaimAsync(CorfedoDbContext db, StorageOptions options, bool databaseHoldsStorage,
        CancellationToken cancellationToken)
    {
        options.Validate();

        var claim = await ReadAsync(db, cancellationToken);
        if (claim is null && databaseHoldsStorage)
            throw Refused("This database was configured for artifact storage before it held a storage claim, so it claims no storage now. "
                + "Insert the storage claim of the storage it was configured for into system.shared_storage, active, with the GUID of that "
                + "storage's .corfedo-root-id marker; or start with a new database and empty storage.");

        var target = options.Target();
        RequireTarget(claim, target);
        using var driver = StorageDrivers.Unbound(options);
        var storage = (IStorageNamespace)driver;

        if (claim is null)
        {
            await CheckUnclaimedAsync(storage, options, cancellationToken);
            // The single row admits one identity, whichever configuration inserts it first.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO system.shared_storage ("Id", "Identity", "Driver", "Endpoint", "Location", "Prefix", "ClaimedAt")
                VALUES (1, {Guid.NewGuid()}, {target.Driver.ToString()}, {target.Endpoint}, {target.Location}, {target.Prefix}, now())
                ON CONFLICT ("Id") DO NOTHING
                """, cancellationToken);
            claim = await ReadAsync(db, cancellationToken) ?? throw new InvalidOperationException("The storage claim was not stored.");
            RequireTarget(claim, target);
        }

        // The store is probed before a marker is published, once the namespace is this installation's or free to claim.
        if (await CheckClaimedAsync(storage, options, claim, cancellationToken))
            await storage.PrepareAsync(claim.Identity, cancellationToken);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        claim = await LockAsync(db, cancellationToken);
        if (claim is null || !Targets(claim, target))
            throw new InvalidOperationException("The storage claim changed during configuration.");

        // Only a pending claim whose marker is missing publishes one; an equal marker is made durable and never written again.
        if (await CheckClaimedAsync(storage, options, claim, cancellationToken))
            await storage.CreateMarkerAsync(claim.Identity, cancellationToken);
        else
            await storage.SyncMarkerAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return claim.Identity;
    }

    // A namespace without a claim: it has no marker, lies inside no marked namespace and is empty.
    private static async Task CheckUnclaimedAsync(IStorageNamespace storage, StorageOptions options, CancellationToken cancellationToken)
    {
        if (await storage.ReadMarkerAsync(cancellationToken) is { } foreign)
            throw Refused($"The storage holds the marker of another installation ({foreign:D}). Use an unused {Place(options)}.");
        await CheckFreeAsync(storage, options, null, cancellationToken);
    }

    // The namespace of a claim: its marker is the claim's, or it is missing while the claim is pending and the namespace is free.
    // Returns whether the marker is missing.
    private static async Task<bool> CheckClaimedAsync(IStorageNamespace storage, StorageOptions options, SharedStorageClaim claim,
        CancellationToken cancellationToken)
    {
        if (await storage.ReadMarkerAsync(cancellationToken) is { } found)
        {
            if (found != claim.Identity)
                throw Refused($"The storage holds the marker of another installation ({found:D}), not this installation's storage identity {claim.Identity:D}. Use the storage this installation was set up with.");
            return false;
        }

        if (claim.ActivatedAt is not null)
            throw Refused($"The storage marker of this installation ({claim.Identity:D}) is missing from the {Place(options)}. Restore the marker, or use a new database and an empty {Place(options)}.");
        await CheckFreeAsync(storage, options, claim.Identity, cancellationToken);
        return true;
    }

    // Free to claim: inside no marked namespace and empty, apart from what a stopped configuration of the pending claim left.
    private static async Task CheckFreeAsync(IStorageNamespace storage, StorageOptions options, Guid? claim, CancellationToken cancellationToken)
    {
        if (await storage.EnclosingMarkerAsync(cancellationToken) is { } enclosing)
            throw Refused($"The {Place(options)} lies inside the storage at {enclosing}, which holds a marker. Use a {Place(options)} outside every other installation's storage.");
        if (!await storage.EmptyAsync(claim, cancellationToken)) throw NotEmpty(options);
    }

    private static Task<SharedStorageClaim?> LockAsync(CorfedoDbContext db, CancellationToken cancellationToken) =>
        db.SharedStorageClaims.FromSqlRaw("SELECT * FROM system.shared_storage WHERE \"Id\" = 1 FOR UPDATE").AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);

    /// <summary>
    /// Activates the pending claim of <paramref name="identity"/> in the caller's transaction, so the binding becomes active only when the
    /// configuration that claimed it commits. Returns whether the claim changed; an active claim of the identity is unchanged.
    /// </summary>
    public static async Task<bool> ActivateAsync(CorfedoDbContext db, Guid identity, CancellationToken cancellationToken)
    {
        var claim = await LockAsync(db, cancellationToken);
        if (claim is null || claim.Identity != identity)
            throw new InvalidOperationException("The storage claim changed during configuration.");
        if (claim.ActivatedAt is not null) return false;
        await db.Database.ExecuteSqlRawAsync("UPDATE system.shared_storage SET \"ActivatedAt\" = now() WHERE \"Id\" = 1", cancellationToken);
        return true;
    }

    /// <summary>
    /// The active identity of the namespace of <paramref name="options"/>, or null before a configuration has completed; a claim for another
    /// target is refused.
    /// </summary>
    public static async Task<Guid?> ActiveAsync(CorfedoDbContext db, StorageOptions options, CancellationToken cancellationToken)
    {
        var claim = await ReadAsync(db, cancellationToken);
        RequireTarget(claim, options.Target());
        return claim?.ActivatedAt is null ? null : claim.Identity;
    }

    internal static Task<SharedStorageClaim?> ReadAsync(CorfedoDbContext db, CancellationToken cancellationToken) =>
        db.SharedStorageClaims.AsNoTracking().SingleOrDefaultAsync(cancellationToken);

    /// <summary>Whether <paramref name="claim"/> was made for <paramref name="target"/>.</summary>
    internal static bool Targets(SharedStorageClaim claim, StorageTarget target) => TargetOf(claim) == target;

    /// <summary>Why <paramref name="target"/> is not the namespace <paramref name="claim"/> was made for.</summary>
    internal static string OtherTarget(SharedStorageClaim claim, StorageTarget target) =>
        $"The installation's storage identity {claim.Identity:D} belongs to {TargetOf(claim)}, not to {target}.";

    private static StorageTarget TargetOf(SharedStorageClaim claim) =>
        new() { Driver = Enum.Parse<StorageDriver>(claim.Driver), Endpoint = claim.Endpoint, Location = claim.Location, Prefix = claim.Prefix };

    private static void RequireTarget(SharedStorageClaim? claim, StorageTarget target)
    {
        if (claim is not null && !Targets(claim, target))
            throw Refused(OtherTarget(claim, target) + " Configure that storage.");
    }

    private static OperationFailure NotEmpty(StorageOptions options) =>
        Refused($"The {Place(options)} is not empty and has no marker. Use an empty {Place(options)}.");

    private static string Place(StorageOptions options) => options.Driver == StorageDriver.Disk ? "directory"
        : options.S3.Prefix.Length == 0 ? "bucket" : "bucket or prefix";

    private static OperationFailure Refused(string message) => new(FailureCode.FailedPrecondition, message);
}
