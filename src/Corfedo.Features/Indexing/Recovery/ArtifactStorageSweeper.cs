using Microsoft.Extensions.Logging;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Features.Indexing.Storage;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Persistence.Storage;
using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Work;

namespace Corfedo.Features.Indexing.Recovery;

public sealed record SweepArtifactStorage;

/// <summary>Control's artifact storage sweep, every <see cref="Interval"/> across its replicas.</summary>
public static class ArtifactStorageSweep
{
    public static readonly JobDefinition<SweepArtifactStorage> Definition = JobDefinition.Create<SweepArtifactStorage>("indexing.artifact-storage-sweep");

    // Part of the stored recurrence: a change takes a new definition revision.
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    // A sweep measures the whole namespace and deletes what is reclaimable, which can take longer than a default job lease.
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);
}

/// <summary>Runs one artifact storage sweep (<see cref="ArtifactStorageSweeper"/>) in the process that claims the occurrence.</summary>
public sealed class ArtifactStorageSweepExecutor(ArtifactStorageSweeper sweeper) : IJobHandler<SweepArtifactStorage>
{
    public async ValueTask<JobDisposition> RunAsync(SweepArtifactStorage args, JobRun run, CancellationToken cancellationToken)
    {
        await sweeper.SweepAsync(cancellationToken);
        return JobResult.Completed;
    }
}

/// <summary>
/// Verifies the shared storage and measures the artifact namespace, then deletes unreachable attempt prefixes and expired orphans. Deletion follows the
/// durable reclaiming state and precedes every credit, so an interrupted sweep keeps the charge and repeats safely; every step is
/// idempotent. Before <c>artifact-storage configure</c> has activated the storage identity the sweep does nothing. A process whose storage
/// does not hold the installation's identity fails the sweep, which another process retries. On a shared
/// volume each sweep also compares free space with the unused budget plus headroom and logs a warning when this process's sweep first
/// finds a shortfall, and again when it ends.
/// </summary>
public sealed class ArtifactStorageSweeper(OperationInvoker destination, EngineArtifactStorage storage, SharedStorageBinding binding,
    ILogger<ArtifactStorageSweeper> logger)
{
    private bool? _spaceShort;

    public async Task SweepAsync(CancellationToken ct)
    {
        if (!await binding.ActiveAsync(ct)) return;
        // A namespace that does not hold the installation's identity is neither charged nor reclaimed.
        await storage.Driver.VerifyAsync(ct);
        var usage = await Task.Run(() => EngineArtifactNamespace.MeasureAsync(storage.Driver, ct), ct);
        await destination.InvokeSystemAsync(new RecordArtifactUsage { Usage = usage }, cancellationToken: ct);
        if (await destination.InvokeSystemAsync(new ReadArtifactStorageLimits(), cancellationToken: ct) is { Volume: ArtifactVolume.Shared } limits
            && storage.Driver.Volume() is { } volume)
            CheckSpace(limits, EngineArtifactNamespace.Total(usage), volume.AvailableBytes);
        foreach (var attempt in await destination.InvokeSystemAsync(new ListReclaimableAttempts(), cancellationToken: ct))
        {
            try
            {
                if (!await destination.InvokeSystemAsync(new BeginAttemptReclaim { Attempt = attempt }, ct)) continue;
                await EngineArtifactNamespace.DeleteAsync(storage.Driver, attempt.OutputKeyPrefix, ct);
                var remaining = await EngineArtifactNamespace.MeasureKeyAsync(storage.Driver, attempt.OutputKeyPrefix, ct);
                await destination.InvokeSystemAsync(new CompleteAttemptReclaim { Attempt = attempt, RemainingBytes = remaining }, ct);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { logger.DeleteFailed(error); }
        }
        foreach (var key in await destination.InvokeSystemAsync(new ListExpiredOrphans(), cancellationToken: ct))
        {
            try
            {
                await EngineArtifactNamespace.DeleteAsync(storage.Driver, key, ct);
                var remaining = await EngineArtifactNamespace.MeasureKeyAsync(storage.Driver, key, ct);
                await destination.InvokeSystemAsync(new RemoveStorageOrphan { Key = key, RemainingBytes = remaining }, cancellationToken: ct);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { logger.DeleteFailed(error); }
        }
    }

    // Logs a shortage when a sweep first finds it and again when it ends, not on every sweep while it lasts.
    private void CheckSpace(ArtifactStorageState limits, long measured, long available)
    {
        var missing = ArtifactSpace.Shortfall(limits.BudgetBytes, limits.HeadroomBytes, measured, available);
        if (missing > 0 && _spaceShort is not true) logger.SpaceShort(missing, available, limits.BudgetBytes, limits.HeadroomBytes, measured);
        else if (missing <= 0 && _spaceShort is true) logger.SpaceRecovered(available);
        _spaceShort = missing > 0;
    }
}

internal static partial class ArtifactStorageSweeperLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Free space on the shared artifact volume is {missingBytes} bytes short of the unused budget plus headroom ({availableBytes} available, budget {budgetBytes}, headroom {headroomBytes}, measured {measuredBytes}); indexing can fill the volume.")]
    internal static partial void SpaceShort(this ILogger logger, long missingBytes, long availableBytes, long budgetBytes, long headroomBytes, long measuredBytes);
    [LoggerMessage(Level = LogLevel.Information, Message = "Free space on the shared artifact volume covers the unused budget plus headroom again ({availableBytes} available).")]
    internal static partial void SpaceRecovered(this ILogger logger, long availableBytes);
    [LoggerMessage(Level = LogLevel.Warning, Message = "Artifact deletion failed; the charge is kept and the next sweep retries.")]
    internal static partial void DeleteFailed(this ILogger logger, Exception error);
}
