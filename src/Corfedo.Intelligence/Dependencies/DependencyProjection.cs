using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Features.Fleet;
using Corfedo.Intelligence.Vulnerabilities;
using Corfedo.Features.Repositories;
using Corfedo.Runtime.Persistence;
using Corfedo.Runtime.Scheduling;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Features.Indexing.Claims;
using Corfedo.Intelligence.Dependencies.Projection;
using Corfedo.Intelligence.Dependencies.Packages;

namespace Corfedo.Intelligence.Dependencies;

public sealed record ProjectRepositoryDependencies
{
    public required long RepositoryId { get; init; }
}

public sealed record ReconcileDependencyProjections;

/// <summary>The projection of one build: its evidence, or the error that prevents projecting it.</summary>
public sealed record DependencyProjectionOutput
{
    public IReadOnlyList<DependencyFile> Files { get; init; } = [];
    public IReadOnlyList<DependencyPackage> Packages { get; init; } = [];
    public IReadOnlyList<DependencyRequirement> Requirements { get; init; } = [];
    public IReadOnlyList<DependencyHash> Hashes { get; init; } = [];
    public IReadOnlyList<PublishedDependencyPackage> Published { get; init; } = [];
    public IReadOnlyList<DependencyContext> Contexts { get; init; } = [];
    /// <summary>
    /// The repository directory of each local package that states one, by package ordinal. It decides lockfile coverage when the
    /// evidence is written (<see cref="LockfileCoverage"/>) and is not stored.
    /// </summary>
    public IReadOnlyDictionary<int, string> Directories { get; init; } = new Dictionary<int, string>();
    public string? Error { get; init; }

    /// <summary>Evidence rows numbered by their position in the payload.</summary>
    public static DependencyProjectionOutput From(EngineDependencies payload) => new()
    {
        Files = [.. payload.Files.Select((x, i) => new DependencyFile
        {
            FileOrdinal = i, Path = x.Path, Ecosystem = x.Ecosystem, Kind = x.Kind, Format = x.Format, Bytes = x.Bytes, Outcome = x.Outcome, Code = x.Code
        })],
        Packages = [.. payload.Packages.Select((x, i) => new DependencyPackage
        {
            PackageOrdinal = i, FileOrdinal = x.File, Ecosystem = x.Ecosystem, Namespace = x.Namespace, Name = x.Name,
            CanonicalName = PackageEcosystems.CanonicalName(x.Ecosystem, x.Name), Version = x.Version,
            Location = x.Location, Kind = x.Kind, IsDirect = x.IsDirect, SourceKind = x.SourceKind, Source = x.Source,
            ReferenceKind = x.ReferenceKind, Reference = x.Reference, ContextOrdinals = [.. x.Contexts]
        })],
        Requirements = [.. payload.Requirements.Select((x, i) => new DependencyRequirement
        {
            RequirementOrdinal = i, FileOrdinal = x.File, FromPackageOrdinal = x.From, Ecosystem = x.Ecosystem, Namespace = x.Namespace, Name = x.Name,
            CanonicalName = PackageEcosystems.CanonicalName(x.Ecosystem, x.Name),
            Constraint = x.Constraint, Kind = x.Kind, ResolvedPackageOrdinal = x.ResolvedTo, Resolution = x.Resolution, SourceKind = x.SourceKind,
            Source = x.Source, ReferenceKind = x.ReferenceKind, Reference = x.Reference, ContextOrdinal = x.Context, Strength = x.Strength, Version = x.Version,
            SuppliedValue = x.Supplied?.Value, SuppliedPath = x.Supplied?.Path, SuppliedProperty = x.Supplied?.Property,
            Condition = x.Condition, GapKind = x.Gap?.Kind, GapDetail = x.Gap?.Detail
        })],
        Hashes = [.. payload.Hashes.Select((x, i) => new DependencyHash
        {
            HashOrdinal = i, FileOrdinal = x.File, PackageOrdinal = x.Package, RequirementOrdinal = x.Requirement, Name = x.Name, Version = x.Version,
            Kind = x.Kind, Algorithm = x.Algorithm, Value = x.Value
        })],
        Published = [.. payload.Published.Select((x, i) => new PublishedDependencyPackage
        {
            PackageOrdinal = i, FileOrdinal = x.File, Ecosystem = x.Ecosystem, Namespace = x.Namespace, Name = x.Name, Source = x.Source
        })],
        Contexts = [.. payload.Contexts.Select((x, i) => new DependencyContext
        {
            ContextOrdinal = i, FileOrdinal = x.File, Name = x.Name, RefinesContextOrdinal = x.Refines
        })],
        Directories = payload.Packages.Select((x, i) => (x.Directory, Ordinal: i)).Where(x => x.Directory is not null)
            .ToDictionary(x => x.Ordinal, x => x.Directory!)
    };
}

/// <summary>
/// Dependency projection of a repository's accepted builds. The desired build (newest accepted) and the serving and retained
/// builds each get one immutable projection version; the checkpoint records the applied desired build.
/// </summary>
public static class DependencyProjection
{
    public const string InvalidArtifact = "invalid_artifact";
    public const string UnsupportedSchema = "unsupported_schema";

    public static readonly JobDefinition<ProjectRepositoryDependencies> Definition = JobDefinition.Create<ProjectRepositoryDependencies>(
        "intelligence.dependency-projection", policy: new() { Attempts = 5 }, subject: PlatformJobs.RepositorySubject);
    public static readonly JobDefinition<ReconcileDependencyProjections> ReconciliationDefinition =
        JobDefinition.Create<ReconcileDependencyProjections>("intelligence.dependency-reconciliation");

    // The checkpoint and publication rows are the durable intent; the request only schedules the run, 30 seconds after the latest request
    // and at most 5 minutes after the first outstanding one.
    internal static async Task RequestAsync(CorfedoDbContext db, JobOperations jobs, Guid tenantId, long repositoryId, CancellationToken cancellationToken) =>
        await jobs.RequestAsync(db.Database.WorkTransaction(), Definition, new() { RepositoryId = repositoryId },
            Schedule.Debounce(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5)), PlatformJobs.ForRepository(tenantId, repositoryId), cancellationToken);

    // A running projection is cancelled too; its fenced writes no longer commit.
    internal static async Task<int> CancelAsync(CorfedoDbContext db, JobOperations jobs, Guid tenantId, long repositoryId, CancellationToken cancellationToken) =>
        await jobs.CancelAsync(db.Database.WorkTransaction(), Definition, PlatformJobs.ForRepository(tenantId, repositoryId).Subject!, cancellationToken);

    /// <summary>Accepted builds that need a projection version: serving first, then desired, then retained.</summary>
    internal static async Task<Guid[]> TargetsAsync(CorfedoDbContext db, long repositoryId, CancellationToken cancellationToken)
    {
        if (!await db.Repositories.AnyAsync(x => x.RepositoryId == repositoryId && x.Lifecycle == RepositoryLifecycle.Active, cancellationToken)) return [];
        var publication = await db.RepositoryPublications.AsNoTracking().SingleOrDefaultAsync(x => x.RepositoryId == repositoryId, cancellationToken);
        var desired = await db.DependencyProjections.Where(x => x.RepositoryId == repositoryId).Select(x => (Guid?)x.DesiredBuildId).SingleOrDefaultAsync(cancellationToken);
        Guid[] candidates = [.. new[] { publication?.ServingBuildId, desired, publication?.RetainedBuildId }.OfType<Guid>().Distinct()];
        var accepted = await db.IndexBuilds.Where(x => x.RepositoryId == repositoryId && candidates.Contains(x.BuildId) && x.State == IndexBuildState.Accepted)
            .Select(x => x.BuildId).ToArrayAsync(cancellationToken);
        var projected = await db.DependencyProjectionVersions.Where(x => x.RepositoryId == repositoryId && candidates.Contains(x.BuildId))
            .Select(x => x.BuildId).ToArrayAsync(cancellationToken);
        return [.. candidates.Where(x => accepted.Contains(x) && !projected.Contains(x))];
    }

    /// <summary>
    /// Reads and decodes one accepted build's evidence from accepted storage; call it with no transaction open. An invalid
    /// artifact is an output with <see cref="InvalidArtifact"/>. Storage faults throw <see cref="IOException"/> or
    /// <see cref="ArtifactIntegrityException"/>, and an unknown schema version <see cref="UnsupportedDependencySchemaException"/>.
    /// </summary>
    internal static async Task<DependencyProjectionOutput> ReadAsync(CorfedoDbContext db, EngineArtifactReader reader, long repositoryId, Guid buildId,
        CancellationToken cancellationToken)
    {
        var build = await db.IndexBuilds.AsNoTracking().SingleAsync(x => x.RepositoryId == repositoryId && x.BuildId == buildId, cancellationToken);
        var artifacts = await db.IndexArtifacts.AsNoTracking()
            .Where(x => x.BuildId == buildId && (x.Kind == IndexArtifactKind.BuildManifest || x.Kind == IndexArtifactKind.Dependencies))
            .ToArrayAsync(cancellationToken);
        var manifest = artifacts.Single(x => x.Kind == IndexArtifactKind.BuildManifest && x.ContentHash.SequenceEqual(build.AcceptedManifestHash!));
        var dependencies = artifacts.SingleOrDefault(x => x.Kind == IndexArtifactKind.Dependencies);
        try
        {
            return DependencyProjectionOutput.From(await DependencyArtifacts.ReadAsync(reader, AcceptedArtifacts.Reference(manifest, build),
                dependencies is null ? null : AcceptedArtifacts.Reference(dependencies, build), cancellationToken));
        }
        catch (ArtifactValidationException)
        {
            return new() { Error = InvalidArtifact };
        }
    }

    /// <summary>
    /// Commits one build's projection version, its evidence and the checkpoint in one transaction under the job's fence. The
    /// version and checkpoint are saved first; the evidence follows with binary COPY. Writes nothing and
    /// returns false when the repository is no longer active, the tenant is inactive, or the build is no longer desired, serving
    /// or retained or already has a version.
    /// </summary>
    internal static async Task<bool> ApplyAsync(CorfedoDbContext db, JobRun job, Guid tenantId, long repositoryId, Guid buildId,
        DependencyProjectionOutput output, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var state = await LockAsync(db, tenantId, repositoryId, buildId, cancellationToken);
        if (state is null || !state.Live.Contains(buildId)
            || await db.DependencyProjectionVersions.AnyAsync(x => x.BuildId == buildId, cancellationToken)) return false;

        var now = await FleetDatabaseClock.ReadAsync(db, cancellationToken);
        var applied = output.Error is null;
        db.DependencyProjectionVersions.Add(new()
        {
            TenantId = tenantId, RepositoryId = repositoryId, BuildId = buildId, CompletedAt = now,
            Outcome = applied ? DependencyProjectionOutcome.Applied : DependencyProjectionOutcome.Failed, Error = output.Error
        });
        if (state.Projection is { } projection && projection.DesiredBuildId == buildId)
        {
            if (applied) projection.AppliedBuildId = buildId;
            projection.ProcessingState = applied ? ProjectionProcessingState.Applied : ProjectionProcessingState.Failed;
            projection.LastError = output.Error;
        }
        await db.SaveChangesAsync(cancellationToken);
        if (applied) await DependencyEvidenceCopy.WriteAsync(db, tenantId, repositoryId, buildId, output, cancellationToken);
        await job.GuardAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Records on the checkpoint that the desired build's payload needs a newer decoder. The build keeps no version, so the
    /// reconciliation requests it again; returns false when it is not the desired build without a version.
    /// </summary>
    internal static async Task<bool> RecordUnsupportedAsync(CorfedoDbContext db, JobRun job, Guid tenantId, long repositoryId, Guid buildId,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var state = await LockAsync(db, tenantId, repositoryId, buildId, cancellationToken);
        if (state?.Projection is not { } projection || projection.DesiredBuildId != buildId
            || await db.DependencyProjectionVersions.AnyAsync(x => x.BuildId == buildId, cancellationToken)) return false;
        projection.ProcessingState = ProjectionProcessingState.Pending;
        projection.LastError = UnsupportedSchema;
        await job.GuardAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Ends a projection run: deletes, with their evidence, the versions of builds that are no longer desired, applied, serving or
    /// retained, and requests vulnerability analysis and the package directory update of the repository when they do not match
    /// its serving build's evidence. This is the only place that requests them for a new serving build or version. It runs under
    /// the repository lock, which publication and every version write hold; a publication that commits later requests another
    /// projection run, which checks again. Returns the number of removed versions; nothing is removed or requested for an
    /// inactive repository or tenant.
    /// </summary>
    internal static async Task<int> FinishAsync(CorfedoDbContext db, JobOperations jobs, JobRun job, Guid tenantId, long repositoryId,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var state = await LockAsync(db, tenantId, repositoryId, null, cancellationToken);
        if (state is null) return 0;
        Guid[] keep = [.. state.Live.Append(state.Projection?.AppliedBuildId).OfType<Guid>()];
        var removed = await db.DependencyProjectionVersions.Where(x => x.TenantId == tenantId && x.RepositoryId == repositoryId && !keep.Contains(x.BuildId))
            .ExecuteDeleteAsync(cancellationToken);
        if (await VulnerabilityAnalysis.Due(db, tenantId).AnyAsync(x => x.RepositoryId == repositoryId, cancellationToken))
            await VulnerabilityAnalysis.RequestAsync(db, jobs, tenantId, cancellationToken);
        if (await PackageDirectoryRollup.IncludesOtherBuildAsync(db, tenantId, repositoryId, cancellationToken))
            await PackageDirectoryRollup.RequestAsync(db, jobs, tenantId, repositoryId, cancellationToken);
        await job.GuardAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return removed;
    }

    private sealed record LockedRepository
    {
        public DependencyProjectionState? Projection { get; init; }
        public required Guid?[] Live { get; init; }
        public Guid? Serving { get; init; }
    }

    // Lock order: tenant access (shared), repository, build, checkpoint. Null when the repository or tenant is inactive or the
    // build is not accepted.
    private static async Task<LockedRepository?> LockAsync(CorfedoDbContext db, Guid tenantId, long repositoryId, Guid? buildId,
        CancellationToken cancellationToken)
    {
        await TenantAccessLock.AcquireSharedAsync(db, tenantId, cancellationToken);
        var repository = await RepositoryLock.AcquireAsync(db, tenantId, repositoryId, cancellationToken);
        var build = buildId is { } id
            ? await BuildClaims.LockBuildAsync(db, new() { TenantId = tenantId, RepositoryId = repositoryId, BuildId = id }, cancellationToken)
            : null;
        var projection = await db.DependencyProjections.FromSqlInterpolated($"""
            SELECT * FROM intelligence.dependency_projections WHERE "TenantId" = {tenantId} AND "RepositoryId" = {repositoryId} FOR UPDATE
            """).SingleOrDefaultAsync(cancellationToken);
        if (repository is not { Lifecycle: RepositoryLifecycle.Active } || buildId is not null && build is not { State: IndexBuildState.Accepted }
            || !await BuildClaims.TenantActiveAsync(db, cancellationToken)) return null;
        // Publication changes hold the repository lock, so the pointers are stable for this transaction.
        var publication = await db.RepositoryPublications.AsNoTracking().SingleOrDefaultAsync(x => x.RepositoryId == repositoryId, cancellationToken);
        return new()
        {
            Projection = projection, Live = [projection?.DesiredBuildId, publication?.ServingBuildId, publication?.RetainedBuildId],
            Serving = publication?.ServingBuildId
        };
    }
}

/// <summary>
/// Projects a repository's outstanding accepted builds, each read and decoded with no transaction open and applied in its own
/// fenced transaction, then prunes versions no build pointer needs and requests the analyses of the serving build that are out of date.
/// </summary>
public sealed class DependencyProjectionExecutor(CorfedoDbContext db, EngineArtifactReader reader, JobOperations jobs) : IJobHandler<ProjectRepositoryDependencies>
{
    public async ValueTask<JobDisposition> RunAsync(ProjectRepositoryDependencies args, JobRun run, CancellationToken cancellationToken)
    {
        var tenantId = run.Tenant();
        foreach (var buildId in await DependencyProjection.TargetsAsync(db, args.RepositoryId, cancellationToken))
        {
            DependencyProjectionOutput output;
            try
            {
                output = await DependencyProjection.ReadAsync(db, reader, args.RepositoryId, buildId, cancellationToken);
            }
            catch (Exception error) when (error is IOException or ArtifactIntegrityException)
            {
                return JobResult.Retry(TimeSpan.Zero, "artifact_storage");
            }
            catch (UnsupportedDependencySchemaException)
            {
                await DependencyProjection.RecordUnsupportedAsync(db, run, tenantId, args.RepositoryId, buildId, cancellationToken);
                db.ChangeTracker.Clear();
                continue;
            }
            await DependencyProjection.ApplyAsync(db, run, tenantId, args.RepositoryId, buildId, output, cancellationToken);
            db.ChangeTracker.Clear();
        }
        await DependencyProjection.FinishAsync(db, jobs, run, tenantId, args.RepositoryId, cancellationToken);
        return JobResult.Completed;
    }
}

/// <summary>
/// Requests a projection run for repositories of active tenants with an accepted serving, desired or retained build without a
/// version, or with a version no build pointer needs. Selection crosses tenants explicitly. Each run walks every matching
/// repository in RepositoryId order, one bounded batch and one transaction at a time, so repositories that no
/// projection run can satisfy cannot keep later ones from being requested; they are requested again on every run.
/// </summary>
public sealed class DependencyReconciliationExecutor(CorfedoDbContext db, JobOperations jobs) : IJobHandler<ReconcileDependencyProjections>
{
    public const int BatchSize = 1000;

    private sealed record PendingProjection
    {
        public Guid TenantId { get; init; }
        public long RepositoryId { get; init; }
    }

    public async ValueTask<JobDisposition> RunAsync(ReconcileDependencyProjections args, JobRun run, CancellationToken cancellationToken)
    {
        var after = 0L;
        while (true)
        {
            // Every pointer may be null; array_position finds a version's build among the non-null ones.
            var repositories = await db.Database.SqlQuery<PendingProjection>($"""
                SELECT r."TenantId", r."RepositoryId"
                FROM catalog.repositories r
                JOIN identity.tenants t ON t."TenantId" = r."TenantId" AND t."State" = {(int)TenantState.Active}
                LEFT JOIN serving.repository_publications p ON p."TenantId" = r."TenantId" AND p."RepositoryId" = r."RepositoryId"
                LEFT JOIN intelligence.dependency_projections d ON d."TenantId" = r."TenantId" AND d."RepositoryId" = r."RepositoryId"
                WHERE r."Lifecycle" = {(int)RepositoryLifecycle.Active} AND r."RepositoryId" > {after} AND (
                    EXISTS (SELECT 1 FROM indexing.builds b
                        WHERE b."TenantId" = r."TenantId" AND b."RepositoryId" = r."RepositoryId" AND b."State" = {(int)IndexBuildState.Accepted}
                            AND b."BuildId" IN (p."ServingBuildId", d."DesiredBuildId", p."RetainedBuildId")
                            AND NOT EXISTS (SELECT 1 FROM intelligence.dependency_versions v WHERE v."BuildId" = b."BuildId"))
                    OR EXISTS (SELECT 1 FROM intelligence.dependency_versions v
                        WHERE v."TenantId" = r."TenantId" AND v."RepositoryId" = r."RepositoryId"
                            AND array_position(ARRAY[d."DesiredBuildId", d."AppliedBuildId", p."ServingBuildId", p."RetainedBuildId"], v."BuildId") IS NULL))
                ORDER BY r."RepositoryId"
                LIMIT {BatchSize}
                """).ToArrayAsync(cancellationToken);
            if (repositories.Length == 0) return JobResult.Completed;
            await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
            {
                foreach (var x in repositories) await DependencyProjection.RequestAsync(db, jobs, x.TenantId, x.RepositoryId, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            if (repositories.Length < BatchSize) return JobResult.Completed;
            after = repositories[^1].RepositoryId;
        }
    }
}
