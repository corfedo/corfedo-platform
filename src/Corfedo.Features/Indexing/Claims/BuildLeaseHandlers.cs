using Corfedo.Features.Fleet.Nodes;
using Corfedo.Runtime.Persistence;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Repositories;
using Corfedo.Runtime.Execution;
using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;
using Corfedo.Features.Engine;

namespace Corfedo.Features.Indexing.Claims;

[Operation("indexing.attempts.find", PlatformRole.Control)]
public sealed record FindEngineAttempt : IInstallationOperation<BuildCandidate?>
{
    public required AttemptAuthority Authority { get; init; }
    public override string ToString() => "FindEngineAttempt { [redacted] }";
}
[Operation("indexing.attempts.update", PlatformRole.Control)]
public sealed record UpdateEngineAttempt : IInstallationOperation<RenewBuildLeaseResponse>
{
    public required EngineCaller Caller { get; init; }
    public required AttemptAuthority Authority { get; init; }
    public BuildProgress? Progress { get; init; }
    public ulong Sequence { get; init; }
    public override string ToString() => "UpdateEngineAttempt { [redacted] }";
}
[Operation("indexing.attempts.commit_update", PlatformRole.Control)]
public sealed record CommitEngineAttemptUpdate : ITenantSystemOperation<RenewBuildLeaseResponse>
{
    public Guid TenantId => Candidate.TenantId;
    public required BuildCandidate Candidate { get; init; }
    public required UpdateEngineAttempt Input { get; init; }
    public override string ToString() => "CommitEngineAttemptUpdate { [redacted] }";
}

public sealed class FindEngineAttemptHandler(CorfedoDbContext db) : IOperationHandler<FindEngineAttempt, BuildCandidate?>
{
    public async ValueTask<BuildCandidate?> Handle(FindEngineAttempt request, CancellationToken cancellationToken)
    {
        var authority = request.Authority;
        var incarnation = EngineNodes.Incarnation(authority?.Node);
        if (authority?.Build is null || !EngineGuid.TryFromBytes(authority.Build.BuildId, out var id) || id == Guid.Empty
            || authority.Build.Attempt is 0 or > int.MaxValue)
            throw new OperationFailure(FailureCode.InvalidArgument, "A valid attempt identity is required.");
        // Reviewed authority lookup: only this authenticated worker's persisted attempt identifies the tenant.
        return await db.AcrossTenants(db.IndexBuildAttempts).AsNoTracking()
            .Where(x => x.BuildId == id && x.AttemptNumber == (int)authority.Build.Attempt && x.WorkerId == authority.Node.NodeId && x.WorkerIncarnation == incarnation)
            .Select(x => new BuildCandidate { TenantId = x.TenantId, RepositoryId = x.RepositoryId, BuildId = x.BuildId }).SingleOrDefaultAsync(cancellationToken);
    }
}

public sealed class UpdateEngineAttemptHandler(OperationInvoker destination) : IOperationHandler<UpdateEngineAttempt, RenewBuildLeaseResponse>
{
    public async ValueTask<RenewBuildLeaseResponse> Handle(UpdateEngineAttempt request, CancellationToken cancellationToken)
    {
        var candidate = await destination.InvokeSystemAsync(new FindEngineAttempt { Authority = request.Authority }, cancellationToken: cancellationToken);
        return candidate is null ? new() { Decision = LeaseDecision.Fenced }
            : await destination.InvokeSystemAsync(new CommitEngineAttemptUpdate { Candidate = candidate, Input = request }, cancellationToken);
    }
}

/// <summary>
/// Renews the build lease of a running attempt, or records its progress under the lease's guard, which renews it too. The lease is rebuilt from
/// the call's authority; the attempt's worker and incarnation must be the authenticated node's, since incarnations are unique per node only.
/// </summary>
public sealed class CommitEngineAttemptUpdateHandler(CorfedoDbContext db, BuildClaimLeases leases)
    : IOperationHandler<CommitEngineAttemptUpdate, RenewBuildLeaseResponse>
{
    public async ValueTask<RenewBuildLeaseResponse> Handle(CommitEngineAttemptUpdate request, CancellationToken cancellationToken)
    {
        var input = request.Input; var authority = input.Authority; var incarnation = EngineNodes.Incarnation(authority.Node);
        if (input.Progress is not null && (input.Sequence == 0 || input.Progress.Phase is < BuildPhase.Fetching or > BuildPhase.Reporting))
            throw new OperationFailure(FailureCode.InvalidArgument, "Progress requires a positive sequence and known phase.");
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await EngineNodes.LockAsync(db, authority.Node.NodeId, cancellationToken);
        var node = await db.EngineNodes.SingleOrDefaultAsync(x => x.NodeId == authority.Node.NodeId, cancellationToken);
        // Other repositories may renew concurrently; suspension/deletion still takes the conflicting exclusive lock.
        await TenantAccessLock.AcquireSharedAsync(db, request.Candidate.TenantId, cancellationToken);
        var repository = await RepositoryLock.AcquireAsync(db, request.Candidate.TenantId, request.Candidate.RepositoryId, cancellationToken);
        var build = await BuildClaims.LockBuildAsync(db, request.Candidate, cancellationToken);
        var attempt = await BuildCompletions.LockAsync(db, request.Candidate.BuildId, (int)authority.Build.Attempt, cancellationToken);
        var now = await BuildCompletions.NowAsync(db, cancellationToken);
        if (node is not { Role: EngineNodeRole.Indexer } || !EngineCompatibility.Indexes(node) || node.Incarnation != incarnation || build is null || attempt is null
            || attempt.WorkerId != node.NodeId || attempt.WorkerIncarnation != incarnation || attempt.State != IndexAttemptState.Running
            || build.CurrentAttemptNumber != attempt.AttemptNumber)
            return new() { Decision = LeaseDecision.Fenced };
        var lease = leases.Lease(build.BuildId, incarnation, attempt.AttemptNumber);
        if (!(input.Progress is null ? await leases.RenewAsync(db, lease, cancellationToken) : await leases.GuardAsync(db, lease, cancellationToken)))
            return new() { Decision = LeaseDecision.Fenced };
        if (!await BuildClaims.TenantActiveAsync(db, cancellationToken) || repository is not { Lifecycle: RepositoryLifecycle.Active, IndexingEnabled: true } || repository.DesiredGeneration != build.Generation || build.State != IndexBuildState.Running)
            return new() { Decision = LeaseDecision.Revoked };
        EngineNodeFences.RequireBound(input.Caller, node, now);
        if (input.Progress is { } progress)
        {
            if (input.Sequence > attempt.ProgressSequence)
            {
                attempt.ProgressSequence = input.Sequence; attempt.Phase = (int)progress.Phase;
                attempt.FilesProcessed = progress.FilesProcessed; attempt.BytesProcessed = progress.BytesProcessed; attempt.SymbolsExtracted = progress.SymbolsExtracted;
                attempt.BytesUploaded = progress.BytesUploaded;
            }
            else if (input.Sequence == attempt.ProgressSequence && ((int)progress.Phase != attempt.Phase || progress.FilesProcessed != attempt.FilesProcessed
                || progress.BytesProcessed != attempt.BytesProcessed || progress.SymbolsExtracted != attempt.SymbolsExtracted
                || progress.BytesUploaded != attempt.BytesUploaded))
                throw new OperationFailure(FailureCode.Conflict, "Progress sequence belongs to different values.");
        }
        await db.SaveChangesAsync(cancellationToken);
        var expires = await BuildClaimLeases.ExpiresAtAsync(db, build.BuildId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Decision = LeaseDecision.Accepted, ExpiresAt = Timestamp.FromDateTimeOffset(expires) };
    }
}
