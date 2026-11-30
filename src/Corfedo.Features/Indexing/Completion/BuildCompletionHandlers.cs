using Corfedo.Features.Fleet.Nodes;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Persistence;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Repositories;
using Corfedo.Runtime.Execution;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Corfedo.Work;
using Corfedo.Features.Engine;
using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Features.Indexing.Claims;

namespace Corfedo.Features.Indexing.Completion;

[Operation("indexing.builds.complete", PlatformRole.Control)]
public sealed record CompleteEngineBuild : IInstallationOperation<CompleteBuildResponse>
{
    public required EngineCaller Caller { get; init; }
    public required CompleteBuildRequest Input { get; init; }
    public override string ToString() => "CompleteEngineBuild { [redacted] }";
}
[Operation("indexing.completions.receive", PlatformRole.Control)]
public sealed record ReceiveEngineCompletion : ITenantSystemOperation<CompleteBuildResponse>
{
    public Guid TenantId => Candidate.TenantId;
    public required EngineCaller Caller { get; init; }
    public required BuildCandidate Candidate { get; init; }
    public required CompleteBuildRequest Input { get; init; }
    public override string ToString() => "ReceiveEngineCompletion { [redacted] }";
}

public sealed class CompleteEngineBuildHandler(OperationInvoker destination) : IOperationHandler<CompleteEngineBuild, CompleteBuildResponse>
{
    public async ValueTask<CompleteBuildResponse> Handle(CompleteEngineBuild request, CancellationToken cancellationToken)
    {
        var input = request.Input;
        if (!EngineGuid.TryFromBytes(input.CompletionId, out var id) || id == Guid.Empty
            || input.CalculateSize() > EngineLimits.MaxMessageBytes
            || input.OutcomeCase == CompleteBuildRequest.OutcomeOneofCase.None
            || (input.Failure is { } failure && failure.Kind is < BuildFailureKind.Fetch or > BuildFailureKind.Internal))
            throw new OperationFailure(FailureCode.InvalidArgument, "A canonical completion ID and a bounded known outcome are required.");
        var candidate = await destination.InvokeSystemAsync(new FindEngineAttempt { Authority = input.Authority }, cancellationToken: cancellationToken);
        return candidate is null ? new() { Decision = CompletionDecision.Fenced }
            : await destination.InvokeSystemAsync(new ReceiveEngineCompletion { Caller = request.Caller, Candidate = candidate, Input = input }, cancellationToken);
    }
}

/// <summary>
/// Receives a running attempt's completion: ends the build lease, moves the attempt to <c>Completing</c> and makes its validation due, in one
/// transaction. Replays answer from the attempt's recorded completion.
/// </summary>
public sealed class ReceiveEngineCompletionHandler(CorfedoDbContext db, EngineArtifactStorage storage, AuditLog audit, ValidationLeases validations,
    BuildClaimLeases leases) : IOperationHandler<ReceiveEngineCompletion, CompleteBuildResponse>
{
    public async ValueTask<CompleteBuildResponse> Handle(ReceiveEngineCompletion request, CancellationToken cancellationToken)
    {
        var input = request.Input; var candidate = request.Candidate; var number = checked((int)input.Authority.Build.Attempt);
        await EngineNodeFences.RequireLiveAsync(db, request.Caller, input.Authority.Node.NodeId,
            EngineNodeRole.Indexer, await BuildCompletions.NowAsync(db, cancellationToken), cancellationToken);
        var existing = await db.IndexBuildAttempts.AsNoTracking().SingleOrDefaultAsync(x => x.BuildId == candidate.BuildId && x.AttemptNumber == number, cancellationToken);
        if (BuildCompletions.Replay(existing, input) is { } recorded) return new() { Decision = recorded };
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await EngineNodes.LockAsync(db, input.Authority.Node.NodeId, cancellationToken);
        var node = await db.EngineNodes.SingleOrDefaultAsync(x => x.NodeId == input.Authority.Node.NodeId, cancellationToken);
        // Receipt preserves its existing capacity hold and only reads tenant eligibility.
        await TenantAccessLock.AcquireSharedAsync(db, candidate.TenantId, cancellationToken);
        var repository = await RepositoryLock.AcquireAsync(db, candidate.TenantId, candidate.RepositoryId, cancellationToken);
        var build = await BuildClaims.LockBuildAsync(db, candidate, cancellationToken);
        var attempt = await BuildCompletions.LockAsync(db, candidate.BuildId, number, cancellationToken);
        if (BuildCompletions.Replay(attempt, input) is { } replay) return new() { Decision = replay };
        var now = await BuildCompletions.NowAsync(db, cancellationToken);
        if (!BuildCompletions.Eligible(attempt, build, repository, node, input.Authority)
            || !await BuildClaims.TenantActiveAsync(db, cancellationToken)) return new() { Decision = CompletionDecision.Fenced };
        EngineNodeFences.RequireBound(request.Caller, node!, now);
        if (!await leases.EndAsync(db, leases.Lease(build!.BuildId, attempt!.WorkerIncarnation, attempt.AttemptNumber), cancellationToken))
            return new() { Decision = CompletionDecision.Fenced };
        if (input.Manifest is { } manifest)
        {
            try { storage.ValidateReceiptReference(manifest, BuildCompletions.Content(build!, attempt!), attempt!.OutputBackend, attempt.OutputKeyPrefix, attempt.MaximumOutputBytes); }
            catch (ArtifactValidationException) { throw new OperationFailure(FailureCode.InvalidArgument, "Invalid completion manifest reference."); }
        }
        attempt!.CompletionId = EngineGuid.FromBytes(input.CompletionId); attempt.CompletionFingerprint = BuildCompletions.Fingerprint(input);
        attempt.CompletionReceivedAt = now; attempt.State = IndexAttemptState.Completing;
        attempt.CompletionPayloadVersion = 1; attempt.CompletionOutcomeKind = (int)input.OutcomeCase;
        attempt.CompletionPayload = input.Manifest is { } outcome ? outcome.ToByteArray() : input.Failure.ToByteArray();
        await validations.ScheduleAsync(db, new() { BuildId = attempt.BuildId, AttemptNumber = attempt.AttemptNumber }, Due.Now, cancellationToken);
        await BuildAudit.AppendEngineAsync(db, audit, build!, attempt.WorkerId, BuildAudit.Attempt(AuditActions.CompletionReceived, build!, repository, attempt.AttemptNumber, now),
            cancellationToken);
        await db.SaveChangesAsync(cancellationToken); await transaction.CommitAsync(cancellationToken);
        return new() { Decision = CompletionDecision.Received };
    }
}
