using System.Data;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Data.Entities.Indexing;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Fleet.Serving;

/// <summary>
/// The stored serving state of one repository of the bound tenant (<c>serving-status</c>), read in one snapshot: the repository, the serving
/// policy, its publication, the stored evaluation, the builds it names and the placements. Stored evaluation timestamps qualify the counts;
/// timings are observations, not availability or freshness promises.
/// </summary>
[Operation("fleet.serving_status.read", PlatformRole.Operator)]
public sealed record ReadServingStatus : ITenantSystemOperation<ServingStatusReport>
{
    public required Guid TenantId { get; init; }
    public required long RepositoryId { get; init; }

    public void Validate()
    {
        if (RepositoryId <= 0) throw new OperationFailure(FailureCode.InvalidArgument, "Serving status requires a tenant and canonical repository ID.");
    }
}

/// <summary>The status document; the projections are serialized as read.</summary>
public sealed record ServingStatusReport
{
    public required DateTimeOffset DatabaseTime { get; init; }
    public required object Repository { get; init; }
    public required ServingPolicyState Policy { get; init; }
    public RepositoryPublication? Publication { get; init; }
    public object? StoredEvaluation { get; init; }
    public object? LatestBuild { get; init; }
    public required object[] Placements { get; init; }
    public double? LatestBuildAgeSeconds { get; init; }
    public double? TargetPublicationWaitSeconds { get; init; }
    public double? LastPublicationLatencySeconds { get; init; }
}

public sealed class ReadServingStatusHandler(CorfedoDbContext db) : IOperationHandler<ReadServingStatus, ServingStatusReport>
{
    public async ValueTask<ServingStatusReport> Handle(ReadServingStatus request, CancellationToken ct)
    {
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var repository = await db.Repositories.AsNoTracking().Where(x => x.RepositoryId == request.RepositoryId)
            .Select(x => new { x.TenantId, x.RepositoryId, x.CurrentName, x.Lifecycle, x.IndexingEnabled, x.DesiredGeneration, x.Revision }).SingleOrDefaultAsync(ct)
            ?? throw new OperationFailure(FailureCode.NotFound, "The repository is not present in this tenant.");
        var policy = await db.ServingPolicies.AsNoTracking().SingleAsync(ct);
        var publication = await db.RepositoryPublications.AsNoTracking().SingleOrDefaultAsync(x => x.RepositoryId == request.RepositoryId, ct);
        var targetId = publication?.TargetBuildId; var servingId = publication?.ServingBuildId;
        var evaluation = await db.RepositoryReconciliations.AsNoTracking().Where(x => x.RepositoryId == request.RepositoryId)
            .Select(x => new { x.Outcome, x.WaitingReason, x.DesiredReplicaCount, x.ServingReadyReplicaCount, x.TargetReadyReplicaCount,
                x.EligibleNodeCount, x.LastEvaluatedAt, DueAt = EF.Property<DateTimeOffset?>(x, "DueAt"), x.RetryAt,
                RequestedRevision = EF.Property<long>(x, "RequestedRevision"), ConvergedRevision = EF.Property<long>(x, "ConvergedRevision"),
                x.EvaluatedPolicyRevision, Failures = EF.Property<int>(x, "Failures"), x.LastError }).SingleOrDefaultAsync(ct);
        var builds = await (from build in db.IndexBuilds.AsNoTracking()
                            join attempt in db.IndexBuildAttempts.AsNoTracking()
                                on new { build.BuildId, Number = build.CurrentAttemptNumber } equals new { attempt.BuildId, Number = (long)attempt.AttemptNumber }
                                into attempts
                            from attempt in attempts.DefaultIfEmpty()
                            where build.RepositoryId == repository.RepositoryId
                                && (build.Generation == repository.DesiredGeneration || build.BuildId == targetId || build.BuildId == servingId)
                            select new { build.BuildId, build.Generation, build.State, build.RequestedAt,
                                AcceptedAt = attempt != null && attempt.State == IndexAttemptState.Accepted ? attempt.CompletedAt : null }).ToArrayAsync(ct);
        var placements = await db.ObservedPlacements.AsNoTracking().Where(x => x.RepositoryId == repository.RepositoryId)
            .OrderBy(x => x.BuildId).ThenBy(x => x.Ordinal).ThenBy(x => x.NodeId)
            .Select(x => new { x.NodeId, x.BuildId, x.Kind, x.Ordinal, x.State, x.DiagnosticCode, x.DiagnosticMessage, x.FailureObservedAt, x.StateChangedAt })
            .ToArrayAsync(ct);
        var now = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);
        await snapshot.CommitAsync(ct);
        var latest = builds.SingleOrDefault(x => x.Generation == repository.DesiredGeneration);
        var target = builds.SingleOrDefault(x => x.BuildId == publication?.TargetBuildId);
        var serving = builds.SingleOrDefault(x => x.BuildId == publication?.ServingBuildId);
        return new()
        {
            DatabaseTime = now, Repository = repository, Policy = policy, Publication = publication, StoredEvaluation = evaluation, LatestBuild = latest,
            Placements = placements,
            LatestBuildAgeSeconds = latest is null ? null : Math.Max(0, (now - latest.RequestedAt).TotalSeconds),
            TargetPublicationWaitSeconds = target?.AcceptedAt is { } accepted && target.BuildId != publication?.ServingBuildId
                ? Math.Max(0, (now - accepted).TotalSeconds) : null,
            LastPublicationLatencySeconds = publication?.PublishedAt is { } published && serving is not null
                ? Math.Max(0, (published - serving.RequestedAt).TotalSeconds) : null
        };
    }
}
