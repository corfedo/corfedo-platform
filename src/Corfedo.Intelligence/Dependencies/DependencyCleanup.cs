using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Repositories;
using Corfedo.Intelligence.Vulnerabilities;
using Corfedo.Runtime.Scheduling;
using Corfedo.Work;
using Corfedo.Intelligence.Dependencies.Packages;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Intelligence.Dependencies;

public sealed record CleanUpDependencyProjections;
public sealed record CleanUpTenantDependencyProjections;

/// <summary>Fixed batch sizes of dependency projection cleanup, not configured.</summary>
public sealed record DependencyCleanupLimits
{
    public int TenantBatchSize { get; init; } = 1000;
    public int RepositoryBatchSize { get; init; } = 100;
}

/// <summary>
/// Removes the dependency projections of deleted repositories. A periodic installation job finds tenants with pending
/// <see cref="RepositoryCleanupIntent.ProjectionCleanupPending"/> intents and requests one tenant job each.
/// </summary>
public static class DependencyCleanup
{
    public static readonly JobDefinition<CleanUpDependencyProjections> Definition = JobDefinition.Create<CleanUpDependencyProjections>("intelligence.dependency-cleanup");
    public static readonly JobDefinition<CleanUpTenantDependencyProjections> TenantDefinition = JobDefinition.Create<CleanUpTenantDependencyProjections>(
        "intelligence.dependency-cleanup-tenant", policy: new() { Attempts = 5 }, subject: PlatformJobs.TenantSubject);

    /// <summary>
    /// Subtracts the repository from the package directory and the security overview, deletes its projection versions (their evidence
    /// cascades), checkpoint and vulnerability rows with their transitions and range overlaps, and clears the intent's projection flag, in
    /// one transaction under the repository lock. Repeating it is harmless, so a superseded run needs no fence.
    /// </summary>
    internal static async Task RemoveRepositoryAsync(CorfedoDbContext db, Guid tenantId, long repositoryId, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var repository = await RepositoryLock.AcquireAsync(db, tenantId, repositoryId, cancellationToken);
        var intent = await db.RepositoryCleanupIntents.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.RepositoryId == repositoryId, cancellationToken);
        if (repository is null || repository.Lifecycle == RepositoryLifecycle.Active || intent is not { ProjectionCleanupPending: true }) return;
        await PackageDirectoryRollup.RemoveAsync(db, tenantId, repositoryId, cancellationToken);
        await SecurityOverviewReadModel.RemoveAsync(db, tenantId, repositoryId, cancellationToken);
        await db.DependencyProjectionVersions.Where(x => x.TenantId == tenantId && x.RepositoryId == repositoryId).ExecuteDeleteAsync(cancellationToken);
        await db.DependencyProjections.Where(x => x.TenantId == tenantId && x.RepositoryId == repositoryId).ExecuteDeleteAsync(cancellationToken);
        // Vulnerability findings (their matches cascade), their transitions, range overlaps, keys, coverage and checkpoint; audit rows stay.
        await db.VulnerabilityFindings.Where(x => x.TenantId == tenantId && x.RepositoryId == repositoryId).ExecuteDeleteAsync(cancellationToken);
        await db.VulnerabilityFindingTransitions.Where(x => x.TenantId == tenantId && x.RepositoryId == repositoryId).ExecuteDeleteAsync(cancellationToken);
        await db.VulnerabilityRangeOverlaps.Where(x => x.TenantId == tenantId && x.RepositoryId == repositoryId).ExecuteDeleteAsync(cancellationToken);
        await db.VulnerabilityPackageKeys.Where(x => x.TenantId == tenantId && x.RepositoryId == repositoryId).ExecuteDeleteAsync(cancellationToken);
        await db.VulnerabilityCoverage.Where(x => x.TenantId == tenantId && x.RepositoryId == repositoryId).ExecuteDeleteAsync(cancellationToken);
        await db.VulnerabilityProjections.Where(x => x.TenantId == tenantId && x.RepositoryId == repositoryId).ExecuteDeleteAsync(cancellationToken);
        intent.ProjectionCleanupPending = false;
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}

/// <summary>Selects tenants with pending projection cleanup across tenants and requests their tenant jobs in one commit.</summary>
public sealed class DependencyCleanupExecutor(CorfedoDbContext db, DependencyCleanupLimits options, JobOperations jobs) : IJobHandler<CleanUpDependencyProjections>
{
    public async ValueTask<JobDisposition> RunAsync(CleanUpDependencyProjections args, JobRun run, CancellationToken cancellationToken)
    {
        var tenants = await db.AcrossTenants(db.RepositoryCleanupIntents)
            .Where(x => x.ProjectionCleanupPending).Select(x => x.TenantId).Distinct().OrderBy(x => x).Take(options.TenantBatchSize)
            .ToArrayAsync(cancellationToken);
        if (tenants.Length == 0) return JobResult.Completed;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await jobs.RequestForTenantsAsync(db, DependencyCleanup.TenantDefinition, tenants, new(), null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return JobResult.Completed;
    }
}

/// <summary>
/// Removes the projections of up to a batch of the tenant's deleted repositories, one transaction per repository, and requests
/// itself again when the batch was full.
/// </summary>
public sealed class TenantDependencyCleanupExecutor(CorfedoDbContext db, DependencyCleanupLimits options, JobOperations jobs)
    : IJobHandler<CleanUpTenantDependencyProjections>
{
    public async ValueTask<JobDisposition> RunAsync(CleanUpTenantDependencyProjections args, JobRun run, CancellationToken cancellationToken)
    {
        var tenantId = run.Tenant();
        var repositories = await db.RepositoryCleanupIntents.Where(x => x.TenantId == tenantId && x.ProjectionCleanupPending)
            .OrderBy(x => x.RequestedAt).ThenBy(x => x.RepositoryId).Select(x => x.RepositoryId).Take(options.RepositoryBatchSize).ToArrayAsync(cancellationToken);
        foreach (var repositoryId in repositories) await DependencyCleanup.RemoveRepositoryAsync(db, tenantId, repositoryId, cancellationToken);
        if (repositories.Length == options.RepositoryBatchSize)
        {
            // Requested while this run holds the job, the request becomes exactly one follow-up run.
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await jobs.RequestForTenantsAsync(db, DependencyCleanup.TenantDefinition, [tenantId], new(), null, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        return JobResult.Completed;
    }
}
