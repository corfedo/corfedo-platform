using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;
using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Runtime.Persistence.Storage;

namespace Corfedo.Features.Indexing.Storage;

/// <summary>
/// Deployment configuration of the artifact namespace: the shared storage that holds it, the build cap, how its storage is bounded,
/// the storage budget, the headroom and the outstanding-completion limits. A <see cref="ArtifactVolume.Dedicated"/> root declares the enforced
/// volume limit, which must fit the budget plus headroom. A <see cref="ArtifactVolume.Shared"/> root declares none; free
/// space must cover the unused budget plus headroom instead. Both describe a filesystem and declare positive headroom; storage that is
/// not one, such as an object store, is <see cref="ArtifactVolume.Unbounded"/>, reserves no space, has no headroom and is limited by
/// the budget alone.
/// </summary>
public sealed record ArtifactStorageConfiguration
{
    public required StorageOptions Storage { get; init; }
    public EngineArtifactStorageOptions Artifacts { get; init; } = new();
    public ArtifactVolume? Volume { get; init; }
    public int MaximumOutstanding { get; init; } = 32;
    public int MaximumOutstandingPerTenant { get; init; } = 8;
    public long BudgetBytes { get; init; }
    public long VolumeLimitBytes { get; init; }
    public long HeadroomBytes { get; init; }

    public void Validate()
    {
        Storage.Validate(); Artifacts.Validate();
        if (MaximumOutstanding is < 1 or > 1024 || MaximumOutstandingPerTenant is < 1 or > 1024 || BudgetBytes < Artifacts.MaximumBuildBytes)
            throw new InvalidOperationException("Artifact storage requires finite outstanding limits and a budget of at least one build.");
        if (Volume is null)
            throw new InvalidOperationException("Artifact storage requires Volume: Dedicated, Shared or Unbounded.");
        // The volume kind follows from the storage before its fields are checked.
        if (Storage.OnFilesystem() == (Volume == ArtifactVolume.Unbounded))
            throw new InvalidOperationException(Storage.OnFilesystem()
                ? "Storage on a filesystem is a Dedicated or Shared volume."
                : "Storage that is not a filesystem is Unbounded.");
        switch (Volume)
        {
            case ArtifactVolume.Dedicated or ArtifactVolume.Shared when HeadroomBytes <= 0:
                throw new InvalidOperationException("An artifact volume on a filesystem requires positive headroom.");
            case ArtifactVolume.Dedicated when VolumeLimitBytes <= HeadroomBytes || BudgetBytes > VolumeLimitBytes - HeadroomBytes:
                throw new InvalidOperationException("A dedicated artifact volume requires a volume limit that fits the budget plus headroom.");
            case ArtifactVolume.Shared or ArtifactVolume.Unbounded when VolumeLimitBytes != 0:
                throw new InvalidOperationException("Only a dedicated artifact volume has a volume limit; VolumeLimitBytes applies only to it.");
            case ArtifactVolume.Unbounded when HeadroomBytes != 0:
                throw new InvalidOperationException("Unbounded storage reserves no space and has no headroom; HeadroomBytes applies only to a filesystem.");
        }
    }
}

/// <summary>Free space of the artifact root compared with what admission can still write there; storage without a filesystem has none.</summary>
public sealed record ArtifactSpace
{
    public required ArtifactVolume Volume { get; init; }
    public required long BudgetBytes { get; init; }
    public required long HeadroomBytes { get; init; }
    public required long ChargedBytes { get; init; }
    /// <summary>Bytes under the namespace at the time of the check.</summary>
    public required long MeasuredBytes { get; init; }
    public required long? AvailableBytes { get; init; }
    /// <summary>On a shared volume, why free space does not cover the unused budget plus headroom; otherwise null.</summary>
    public string? Warning => Volume == ArtifactVolume.Shared && AvailableBytes is { } available
        && Shortfall(BudgetBytes, HeadroomBytes, MeasuredBytes, available) is > 0 and var missing
        ? $"Free space on the artifact volume is {missing} bytes short of the unused budget plus headroom."
        : null;

    /// <summary>Bytes by which free space falls short of the budget not yet on disk plus headroom.</summary>
    public static long Shortfall(long budget, long headroom, long measured, long available) =>
        checked(budget + headroom - measured - available);
}

/// <summary>The configured limits Control compares with the measured namespace, or null before configuration.</summary>
[Operation("indexing.storage.read_limits", PlatformRole.Control)]
public sealed record ReadArtifactStorageLimits : IInstallationOperation<ArtifactStorageState?>;

public sealed record ArtifactStorageState
{
    public required ArtifactVolume Volume { get; init; }
    public required long BudgetBytes { get; init; }
    public required long HeadroomBytes { get; init; }
    public required long ChargedBytes { get; init; }

    /// <summary>The configured limits, or null before configuration.</summary>
    public static Task<ArtifactStorageState?> ReadAsync(CorfedoDbContext db, CancellationToken cancellationToken) =>
        db.CompletionCapacities.AsNoTracking().Where(x => x.ConfiguredAt != null)
            .Select(x => new ArtifactStorageState { Volume = x.Volume, BudgetBytes = x.BudgetBytes, HeadroomBytes = x.HeadroomBytes, ChargedBytes = x.ChargeBytes })
            .SingleOrDefaultAsync(cancellationToken);
}

public sealed class ReadArtifactStorageLimitsHandler(CorfedoDbContext db) : IOperationHandler<ReadArtifactStorageLimits, ArtifactStorageState?>
{
    public async ValueTask<ArtifactStorageState?> Handle(ReadArtifactStorageLimits request, CancellationToken cancellationToken) =>
        await ArtifactStorageState.ReadAsync(db, cancellationToken);
}

/// <summary>
/// Sets the artifact storage limits (<c>artifact-storage configure</c>) once the shared storage is claimed for the installation
/// (<see cref="SharedStorageIdentity.ClaimAsync"/>) and passes its volume checks, and activates the storage identity in the same
/// transaction. Returns whether anything changed. A change reopens admission only after the next sweep has measured the namespace; a lower
/// budget keeps existing charges and stops new assignments until reclamation frees capacity.
/// </summary>
[Operation("indexing.artifact_storage.configure", PlatformRole.Operator)]
public sealed record ConfigureArtifactStorage : IInstallationOperation<bool>
{
    public required ArtifactStorageConfiguration Configuration { get; init; }
    public void Validate() => Configuration.Validate();
}

public sealed class ConfigureArtifactStorageHandler(CorfedoDbContext db, AuditLog audit) : IOperationHandler<ConfigureArtifactStorage, bool>
{
    public const string Command = "artifact-storage configure";

    public async ValueTask<bool> Handle(ConfigureArtifactStorage request, CancellationToken ct)
    {
        var configuration = request.Configuration;
        // Limits or attempt output in the database belong to the namespace they were configured for, which a new claim must not replace.
        var holdsStorage = await db.CompletionCapacities.AnyAsync(x => x.ConfiguredAt != null, ct)
            || await db.AcrossTenants(db.IndexBuildAttempts).AnyAsync(x => x.StorageState != AttemptStorageState.Reclaimed, ct);
        // The storage checks run before the transaction, which holds no connection meanwhile.
        var identity = await SharedStorageIdentity.ClaimAsync(db, configuration.Storage, holdsStorage, ct);
        using (var storage = StorageDrivers.Create(configuration.Storage, identity))
        {
            await storage.VerifyAsync(ct);
            if (configuration.Volume == ArtifactVolume.Dedicated)
                EngineArtifactNamespace.VerifyVolume(storage, configuration.VolumeLimitBytes, checked(configuration.BudgetBytes + configuration.HeadroomBytes));
            else if (configuration.Volume == ArtifactVolume.Shared)
            {
                var measured = EngineArtifactNamespace.Total(await EngineArtifactNamespace.MeasureAsync(storage, ct));
                var missing = ArtifactSpace.Shortfall(configuration.BudgetBytes, configuration.HeadroomBytes, measured, storage.Volume()!.AvailableBytes);
                if (missing > 0)
                    throw new InvalidOperationException($"Free space on the shared artifact volume is {missing} bytes short of the unused budget plus headroom; lower the budget or free space.");
            }
        }
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var row = await db.CompletionCapacities.FromSqlRaw("SELECT * FROM indexing.completion_capacity WHERE \"Id\" = 1 FOR UPDATE").SingleAsync(ct);
        var activated = await SharedStorageIdentity.ActivateAsync(db, identity, ct);
        var configured = row.ConfiguredAt is not null;
        if (!activated && configured && row.BudgetBytes == configuration.BudgetBytes && row.MaximumOutstanding == configuration.MaximumOutstanding
            && row.MaximumOutstandingPerTenant == configuration.MaximumOutstandingPerTenant && row.Volume == configuration.Volume
            && row.HeadroomBytes == configuration.HeadroomBytes) return false;
        var now = await BuildCompletions.NowAsync(db, ct);
        // The first configuration changes from no limits; the row's values before it are placeholders.
        var detail = new StorageLimitsChangedDetail
        {
            Volume = AuditChange.Of<string?>(configured ? AuditNames.Of(row.Volume) : null, AuditNames.Of(configuration.Volume!.Value)),
            BudgetBytes = AuditChange.Of<long?>(configured ? row.BudgetBytes : null, configuration.BudgetBytes),
            HeadroomBytes = AuditChange.Of<long?>(configured ? row.HeadroomBytes : null, configuration.HeadroomBytes),
            MaximumOutstanding = AuditChange.Of<int?>(configured ? row.MaximumOutstanding : null, configuration.MaximumOutstanding),
            MaximumOutstandingPerTenant = AuditChange.Of<int?>(configured ? row.MaximumOutstandingPerTenant : null, configuration.MaximumOutstandingPerTenant)
        };
        row.BudgetBytes = configuration.BudgetBytes; row.ConfiguredAt = now;
        row.Volume = configuration.Volume!.Value; row.HeadroomBytes = configuration.HeadroomBytes;
        row.MaximumOutstanding = configuration.MaximumOutstanding; row.MaximumOutstandingPerTenant = configuration.MaximumOutstandingPerTenant;
        audit.Append(db, AuditSource.Operator(await audit.SystemActorAsync(db, ct), Command),
            AuditActions.StorageLimitsChanged.For(AuditRef.ArtifactStorage(identity), detail).WithTime(now));
        await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
        return true;
    }
}

/// <summary>
/// The configured limits with the storage's measured namespace and, on a filesystem, its free space (<c>artifact-storage status</c>), or null
/// before configuration has completed. The storage is verified against the installation's storage identity first.
/// </summary>
[Operation("indexing.artifact_storage.status", PlatformRole.Operator)]
public sealed record ReadArtifactStorageStatus : IInstallationOperation<ArtifactSpace?>
{
    /// <summary>The shared storage the status measures.</summary>
    public required StorageOptions Storage { get; init; }
}

public sealed class ReadArtifactStorageStatusHandler(CorfedoDbContext db) : IOperationHandler<ReadArtifactStorageStatus, ArtifactSpace?>
{
    public async ValueTask<ArtifactSpace?> Handle(ReadArtifactStorageStatus request, CancellationToken ct)
    {
        if (await ArtifactStorageState.ReadAsync(db, ct) is not { } state
            || await SharedStorageIdentity.ActiveAsync(db, request.Storage, ct) is not { } identity) return null;
        using var storage = StorageDrivers.Create(request.Storage, identity);
        await storage.VerifyAsync(ct);
        return new()
        {
            Volume = state.Volume, BudgetBytes = state.BudgetBytes, HeadroomBytes = state.HeadroomBytes, ChargedBytes = state.ChargedBytes,
            MeasuredBytes = EngineArtifactNamespace.Total(await EngineArtifactNamespace.MeasureAsync(storage, ct)),
            AvailableBytes = storage.Volume()?.AvailableBytes
        };
    }
}
