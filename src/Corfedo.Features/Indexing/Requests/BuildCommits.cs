using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Features.Engine;
using Corfedo.Contracts.Indexing;
using Corfedo.Contracts.Repositories;
using Corfedo.Features.Repositories;
using Corfedo.Features.Repositories.Catalogue;
using Corfedo.Features.Sources.Forge;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Features.Indexing.Revocation;

namespace Corfedo.Features.Indexing.Requests;

/// <summary>A build to record for a locked repository: where its commit comes from, the inputs it is built with and what requested it.</summary>
internal sealed record BuildCommit
{
    public required Repository Repository { get; init; }
    public required RepositoryIndexConfiguration Configuration { get; init; }
    public required BuildInputValues Inputs { get; init; }
    public required BuildSource Source { get; init; }
    public required Guid IdempotencyKey { get; init; }
    public required IndexBuildOrigin Origin { get; init; }
    public Guid? RequestedBy { get; init; }
    public Guid? DiscoveryRuleId { get; init; }
    public Guid? ForgeConnectionId { get; init; }
}

/// <summary>Where a build's commit and ref selector come from.</summary>
internal abstract record BuildSource;

/// <summary>A commit the forge resolved from the configuration's ref selector; the forge's observation updates the repository's values.</summary>
internal sealed record ResolvedCommit : BuildSource
{
    public required ForgeRevision Revision { get; init; }
}

/// <summary>
/// The commit and ref selector of the build the repository is built for (<see cref="BuildCommits.Intended"/>), built again with the current
/// inputs. Nothing is asked of the forge, so the repository keeps its stored values.
/// </summary>
internal sealed record InputRebuild : BuildSource
{
    public required IndexBuild Intended { get; init; }
}

/// <summary>
/// How an observed commit and the current inputs compare with the repository's desired build and its serving build. The rows of
/// <see cref="BuildCommits.Decide"/> apply in order; the first that matches decides.
/// </summary>
public enum BuildDecision
{
    /// <summary>No desired build, or the desired build is at another commit: request a build of the observed commit.</summary>
    Request,
    /// <summary>The desired build has the observed commit and inputs and is pending, running or accepted, or it is unneeded and the serving
    /// build has them.</summary>
    Covered,
    /// <summary>The desired build failed at the observed commit and inputs; only a new commit, other inputs or a manual request builds again.</summary>
    FailedAtInputs,
    /// <summary>The serving build has the observed commit and inputs while the desired build is pending, running or failed: the desired
    /// build is no longer needed.</summary>
    Restorable,
    /// <summary>The desired build is at the observed commit with other inputs: the rebuild reconciler requests it again at that commit.</summary>
    Stale
}

/// <summary>
/// The build request commit shared by manual requests, synchronization and the rebuild reconciler. Callers hold the repository lock, have
/// checked their authority in the same transaction and supply the commit, so the forge is not asked again. A commit publishes
/// <see cref="IndexBuildRequested"/> in the caller's transaction.
/// </summary>
internal static class BuildCommits
{
    public static async Task<IndexBuild> CommitAsync(CorfedoDbContext db, PlatformEvents events, AuditLog audit, AuditSource source,
        DateTimeOffset now, BuildCommit commit, CancellationToken cancellationToken)
    {
        var repository = commit.Repository; var configuration = commit.Configuration; var inputs = commit.Inputs;
        if (repository.DesiredGeneration > 0)
        {
            var previous = await db.IndexBuilds.FromSqlInterpolated($"SELECT * FROM indexing.builds WHERE \"TenantId\" = {repository.TenantId} AND \"RepositoryId\" = {repository.RepositoryId} AND \"Generation\" = {repository.DesiredGeneration} FOR UPDATE").SingleAsync(cancellationToken);
            if (previous.State is IndexBuildState.Pending or IndexBuildState.Running)
            {
                previous.State = IndexBuildState.Superseded; previous.DueAt = null;
                await CompletionInvalidation.RevokeBuildAsync(db, audit, source, repository, previous, cancellationToken);
            }
        }
        repository.DesiredGeneration = checked(repository.DesiredGeneration + 1);
        var (pinned, refSelector) = commit.Source switch
        {
            ResolvedCommit resolved => (resolved.Revision.Commit, configuration.RefSelector),
            InputRebuild rebuild => (rebuild.Intended.PinnedCommit, rebuild.Intended.RefSelector),
            _ => throw new ArgumentOutOfRangeException(nameof(commit), commit.Source, "Unknown build source.")
        };
        var renamed = false;
        if (commit.Source is ResolvedCommit { Revision.Repository: var observed })
        {
            if (repository.CurrentName != observed.Name || repository.CloneUrl != observed.CloneUrl)
            {
                renamed = repository.CurrentName != observed.Name;
                repository.CurrentName = observed.Name; repository.CloneUrl = observed.CloneUrl;
                repository.Revision = checked(repository.Revision + 1);
            }
            repository.ExternalGlobalId = observed.ExternalGlobalId;
        }
        // The build captures the repository's name after the forge's observation above, so a rename it reports is built in.
        var build = new IndexBuild { BuildId = Guid.NewGuid(), TenantId = repository.TenantId, RepositoryId = repository.RepositoryId,
            Generation = repository.DesiredGeneration, RequestIdempotencyKey = commit.IdempotencyKey, Origin = commit.Origin, RequestedBy = commit.RequestedBy,
            DiscoveryRuleId = commit.DiscoveryRuleId, ForgeConnectionId = commit.ForgeConnectionId,
            ConfigurationRevision = configuration.Revision, RefSelector = refSelector, CapturedSettings = inputs.Captured,
            SettingsHash = inputs.Hashes.SettingsHash.ToArray(), WorkspaceInputsHash = inputs.Hashes.WorkspaceInputsHash.ToArray(),
            PolicyHash = inputs.Hashes.PolicyHash.ToArray(), PolicyRevision = inputs.Hashes.PolicyRevision, RepositoryName = repository.CurrentName,
            ArtifactFormat = EngineCompatibility.BuildArtifactFormat, OutputRevision = inputs.Hashes.OutputRevision, PinnedCommit = pinned, RequestedAt = now, DueAt = now };
        db.IndexBuilds.Add(build);
        await events.PublishAsync(db, new IndexBuildRequested { TenantId = build.TenantId, RepositoryId = build.RepositoryId, BuildId = build.BuildId }, cancellationToken);
        audit.Append(db, source, AuditActions.BuildRequested.For(AuditRef.Build(build.BuildId)).WithRepository(repository).WithRequester(build));
        if (renamed)
            await RepositoryCatalogue.RepositoryChangedAsync(db, events, repository.TenantId, repository.RepositoryId, RepositoryCatalogueChanges.Name,
                cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return build;
    }

    /// <summary>
    /// The repository's current build when it is pending or running at these inputs, read under its lock.
    /// </summary>
    public static async Task<IndexBuild?> InProgressAsync(CorfedoDbContext db, Repository repository, BuildInputHashes inputs, string commit,
        CancellationToken cancellationToken)
    {
        if (repository.DesiredGeneration == 0) return null;
        var current = await db.IndexBuilds.AsNoTracking().SingleAsync(x => x.RepositoryId == repository.RepositoryId && x.Generation == repository.DesiredGeneration,
            cancellationToken);
        return current.State is IndexBuildState.Pending or IndexBuildState.Running && current.PinnedCommit == commit && Matches(current, inputs) ? current : null;
    }

    /// <summary>The decision for a repository, from its desired and serving builds read under its lock.</summary>
    public static async Task<BuildDecision> DecideAsync(CorfedoDbContext db, Repository repository, BuildInputHashes inputs, string commit,
        CancellationToken cancellationToken)
    {
        var (desired, serving) = await BuildsAsync(db, repository, cancellationToken);
        return Decide(desired, serving, commit, inputs);
    }

    /// <summary>The repository's desired build (its desired generation) and the build its publication serves, read without tracking.</summary>
    public static async Task<(IndexBuild? Desired, IndexBuild? Serving)> BuildsAsync(CorfedoDbContext db, Repository repository,
        CancellationToken cancellationToken)
    {
        if (repository.DesiredGeneration == 0) return (null, null);
        var desired = await db.IndexBuilds.AsNoTracking().SingleAsync(x => x.RepositoryId == repository.RepositoryId && x.Generation == repository.DesiredGeneration,
            cancellationToken);
        var serving = await (from publication in db.RepositoryPublications
                             join build in db.IndexBuilds on publication.ServingBuildId equals build.BuildId
                             where publication.RepositoryId == repository.RepositoryId select build).AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        return (desired, serving);
    }

    /// <summary>
    /// Marks the repository's desired build unneeded, revoking a running attempt as on supersession. The caller holds the repository lock and
    /// decided <see cref="BuildDecision.Restorable"/>: the serving build has the commit and inputs, so the desired generation rests on this build.
    /// </summary>
    public static async Task<bool> CancelAsync(CorfedoDbContext db, AuditLog audit, AuditSource source, Repository repository, CancellationToken cancellationToken)
    {
        var desired = await db.IndexBuilds.FromSqlInterpolated($"SELECT * FROM indexing.builds WHERE \"TenantId\" = {repository.TenantId} AND \"RepositoryId\" = {repository.RepositoryId} AND \"Generation\" = {repository.DesiredGeneration} FOR UPDATE").SingleAsync(cancellationToken);
        if (desired.State is not (IndexBuildState.Pending or IndexBuildState.Running or IndexBuildState.Failed)) return false;
        var running = desired.State == IndexBuildState.Running;
        desired.State = IndexBuildState.Unneeded; desired.DueAt = null;
        if (running) await CompletionInvalidation.RevokeBuildAsync(db, audit, source, repository, desired, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// The build the repository is built for: its desired build, or the serving build while the desired build is unneeded, since the serving
    /// build then stands for it. The rebuild reconciler decides at its commit and rebuilds it.
    /// </summary>
    public static IndexBuild? Intended(IndexBuild? desired, IndexBuild? serving) => desired?.State == IndexBuildState.Unneeded ? serving : desired;

    /// <summary>
    /// Whether a build has these settings and workspace inputs and the repository's name, was built under the inputs' build policy or a newer
    /// one, targets the platform's artifact format, and targets the inputs' output revision or a newer one. The policy matches at a newer
    /// policy revision, or at the same revision with the same policy hash. A build at a newer policy or output revision was requested by a
    /// newer release during a rolling update; it counts as matching so this release leaves it alone.
    /// </summary>
    public static bool Matches(IndexBuild build, BuildInputHashes inputs) =>
        build.SettingsHash.AsSpan().SequenceEqual(inputs.SettingsHash) && build.WorkspaceInputsHash.AsSpan().SequenceEqual(inputs.WorkspaceInputsHash)
        && (build.PolicyRevision > inputs.PolicyRevision || build.PolicyRevision == inputs.PolicyRevision && build.PolicyHash.AsSpan().SequenceEqual(inputs.PolicyHash))
        && string.Equals(build.RepositoryName, inputs.RepositoryName, StringComparison.Ordinal)
        && build.ArtifactFormat == EngineCompatibility.BuildArtifactFormat && build.OutputRevision >= inputs.OutputRevision;

    /// <summary>
    /// The single coverage rule, evaluated top to bottom: (1) no desired build requests; (2) a desired build at the commit and inputs that is
    /// pending, running or accepted covers; (3) one that failed there is failed at the inputs; (4) an unneeded desired build is covered while
    /// the serving build has the commit and inputs; (5) a pending, running or failed desired build is restorable when the serving build has
    /// them; (6) a desired build at the commit with other inputs is stale, an unneeded one standing for the serving build; (7) anything else
    /// requests.
    /// </summary>
    public static BuildDecision Decide(IndexBuild? desired, IndexBuild? serving, string commit, BuildInputHashes inputs)
    {
        if (desired is null) return BuildDecision.Request;
        bool At(IndexBuild build) => string.Equals(build.PinnedCommit, commit, StringComparison.Ordinal) && Matches(build, inputs);
        if (At(desired) && desired.State is IndexBuildState.Pending or IndexBuildState.Running or IndexBuildState.Accepted) return BuildDecision.Covered;
        if (At(desired) && desired.State == IndexBuildState.Failed) return BuildDecision.FailedAtInputs;
        var served = serving is not null && At(serving);
        if (served && desired.State == IndexBuildState.Unneeded) return BuildDecision.Covered;
        if (served && desired.State is IndexBuildState.Pending or IndexBuildState.Running or IndexBuildState.Failed) return BuildDecision.Restorable;
        var intended = Intended(desired, serving);
        return intended is not null && string.Equals(intended.PinnedCommit, commit, StringComparison.Ordinal) && !Matches(intended, inputs)
            ? BuildDecision.Stale : BuildDecision.Request;
    }
}
