using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Indexing;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Fleet;
using Corfedo.Features.Repositories;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Persistence;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Corfedo.Features.Engine;
using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Features.Indexing.Claims;

namespace Corfedo.Features.Indexing.Completion;

public enum CompletionProcessingResult { Accepted, IndexerFailure, Rejected, Retry, Missing }
[Operation("indexing.completions.finalize", PlatformRole.Control)]
public sealed record FinalizeEngineCompletion : ITenantSystemOperation<bool>
{
    public Guid TenantId => Claim.TenantId;
    public required CompletionClaim Claim { get; init; }
    public required CompletionProcessingResult Result { get; init; }
    public ValidatedEngineArtifacts? Artifacts { get; init; }
    public string? ErrorCode { get; init; }
    public byte[]? MissingArtifactHash { get; init; }
}

public sealed class FinalizeEngineCompletionHandler(CorfedoDbContext db, EngineIndexingOptions options, PlatformEvents events, AuditLog audit,
    ValidationLeases leases, BuildClaimLeases builds)
    : IOperationHandler<FinalizeEngineCompletion, bool>
{
    public async ValueTask<bool> Handle(FinalizeEngineCompletion request, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(request.Result) || request.ErrorCode is { Length: > 96 }
            || (request.Result == CompletionProcessingResult.Missing && request.MissingArtifactHash?.Length != 32))
            throw new OperationFailure(FailureCode.InvalidArgument, "Invalid completion processing result.");
        var claim = request.Claim;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Product fences remain exclusive; the attempt and capacity locks serialize this receipt's terminal accounting.
        await TenantAccessLock.AcquireSharedAsync(db, claim.TenantId, cancellationToken);
        var repository = await RepositoryLock.AcquireAsync(db, claim.TenantId, claim.RepositoryId, cancellationToken);
        var build = await BuildClaims.LockBuildAsync(db, new() { TenantId = claim.TenantId, RepositoryId = claim.RepositoryId, BuildId = claim.BuildId }, cancellationToken);
        // The guard locks the attempt in its place in the lock order and keeps the lease valid until this transaction ends.
        if (!await leases.GuardAsync(db, claim.Lease, cancellationToken)) return false;
        var attempt = await BuildCompletions.LockAsync(db, claim.BuildId, claim.AttemptNumber, cancellationToken);
        await CompletionAdmission.LockAsync(db, cancellationToken);
        var now = await BuildCompletions.NowAsync(db, cancellationToken);
        if (attempt is not { State: IndexAttemptState.Completing } || attempt.TenantId != claim.TenantId || attempt.RepositoryId != claim.RepositoryId)
        {
            // A revoked attempt wants no validation; its holder ends the lease.
            await leases.EndAsync(db, claim.Lease, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return false;
        }
        var current = build is { State: IndexBuildState.Running } && build.CurrentAttemptNumber == attempt!.AttemptNumber
            && repository is { Lifecycle: RepositoryLifecycle.Active, IndexingEnabled: true } && repository.DesiredGeneration == build.Generation;
        var eligible = current && await BuildClaims.TenantActiveAsync(db, cancellationToken);
        var result = request.Result;
        if (eligible && result is CompletionProcessingResult.Retry or CompletionProcessingResult.Missing)
        {
            var sameMissing = result == CompletionProcessingResult.Missing && attempt!.ValidationMissingSince is not null
                && attempt.ValidationMissingArtifactHash is { } hash && hash.AsSpan().SequenceEqual(request.MissingArtifactHash);
            attempt!.ValidationMissingSince = result == CompletionProcessingResult.Missing ? (sameMissing ? attempt.ValidationMissingSince : now) : null;
            attempt.ValidationMissingArtifactHash = result == CompletionProcessingResult.Missing ? request.MissingArtifactHash : null;
            attempt.ValidationMissingObservationCount = result == CompletionProcessingResult.Missing
                ? sameMissing ? (int)Math.Min(int.MaxValue, (long)attempt.ValidationMissingObservationCount + 1) : 1 : 0;
            if (result == CompletionProcessingResult.Missing && attempt.ValidationMissingObservationCount >= 3
                && now - attempt.ValidationMissingSince!.Value >= TimeSpan.FromMinutes(15)) result = CompletionProcessingResult.Rejected;
            else
            {
                var seconds = 5 * (1 << Math.Min(4, attempt.ValidationFailureCount));
                attempt.ValidationFailureCount = (int)Math.Min(int.MaxValue, (long)attempt.ValidationFailureCount + 1);
                attempt.ValidationLastErrorCode = request.ErrorCode ?? "STORAGE_UNAVAILABLE"; attempt.ValidationLastFailedAt = now;
                await leases.EndAsync(db, claim.Lease, cancellationToken);
                await leases.ScheduleAsync(db, claim.Lease.Key, Due.After(TimeSpan.FromSeconds(Math.Min(60, seconds))), cancellationToken);
                await db.SaveChangesAsync(cancellationToken); await transaction.CommitAsync(cancellationToken);
                return true;
            }
        }
        var accepted = eligible && result == CompletionProcessingResult.Accepted;
        if (accepted)
        {
            var manifest = ArtifactReference.Parser.ParseFrom(attempt!.CompletionPayload!);
            if (attempt.CompletionOutcomeKind != 3 || request.Artifacts is not { } artifacts
                || !artifacts.Manifest.Content.Equals(BuildCompletions.Content(build!, attempt)) || !artifacts.ManifestReference.Sha256.Equals(manifest.Sha256))
                throw new InvalidOperationException("Validation result does not match the received manifest.");
        }
        attempt!.State = !eligible ? IndexAttemptState.Revoked : accepted ? IndexAttemptState.Accepted
            : result == CompletionProcessingResult.IndexerFailure ? IndexAttemptState.Failed : IndexAttemptState.Rejected;
        attempt.CompletedAt = now;
        if (attempt.State == IndexAttemptState.Failed)
        {
            if (attempt.CompletionOutcomeKind != 4) throw new InvalidOperationException("Failure processing requires a received worker failure.");
            attempt.FailureKind = (int)BuildFailure.Parser.ParseFrom(attempt.CompletionPayload!).Kind;
        }
        attempt.ValidationLastErrorCode = !eligible ? "PRODUCT_REVOKED" : accepted || result == CompletionProcessingResult.IndexerFailure ? null : request.ErrorCode ?? "INVALID_ARTIFACT";
        if (attempt.ValidationLastErrorCode is not null) attempt.ValidationLastFailedAt = now;
        if (request.Result != CompletionProcessingResult.Missing)
        {
            attempt.ValidationMissingSince = null; attempt.ValidationMissingArtifactHash = null; attempt.ValidationMissingObservationCount = 0;
        }
        var validatedBytes = accepted ? checked(request.Artifacts!.Artifacts.Sum(x => checked((long)x.SizeBytes)) + checked((long)request.Artifacts.ManifestReference.SizeBytes)) : (long?)null;
        await CompletionAdmission.ReleaseAsync(db, attempt, validatedBytes, cancellationToken);
        if (accepted)
        {
            build!.State = IndexBuildState.Accepted; build.AcceptedManifestHash = request.Artifacts!.ManifestReference.Sha256.ToByteArray();
            build.CommittedAt = request.Artifacts.Manifest.CommittedAt.ToDateTimeOffset();
            foreach (var reference in request.Artifacts.Artifacts.Append(request.Artifacts.ManifestReference))
                db.IndexArtifacts.Add(new IndexArtifact { BuildId = build.BuildId, TenantId = build.TenantId, RepositoryId = build.RepositoryId,
                    AttemptNumber = attempt.AttemptNumber, Kind = EngineArtifactKinds.Stored(reference.Kind), Ordinal = checked((int)(reference.Partition?.Ordinal ?? 0)),
                    PartitionCount = reference.Partition is null ? null : checked((int)reference.Partition.Count), ArtifactId = EngineGuid.FromBytes(reference.ArtifactId),
                    ContentHash = reference.Sha256.ToByteArray(), SizeBytes = checked((long)reference.SizeBytes),
                    ResidentBytes = checked((long)reference.ResidentBytes), FormatVersion = checked((int)reference.FormatVersion),
                    StorageBackend = reference.Location.Backend, StorageKey = reference.Location.Key });
            var publication = await db.RepositoryPublications.SingleOrDefaultAsync(x => x.RepositoryId == build.RepositoryId, cancellationToken);
            if (publication is null) db.RepositoryPublications.Add(new() { TenantId = build.TenantId, RepositoryId = build.RepositoryId, TargetBuildId = build.BuildId });
            else publication.TargetBuildId = build.BuildId;
            var projection = await db.DependencyProjections.SingleOrDefaultAsync(x => x.RepositoryId == build.RepositoryId, cancellationToken);
            if (projection is null) db.DependencyProjections.Add(new() { TenantId = build.TenantId, RepositoryId = build.RepositoryId, DesiredBuildId = build.BuildId });
            else { projection.DesiredBuildId = build.BuildId; projection.ProcessingState = ProjectionProcessingState.Pending; projection.LastError = null; }
            await FleetTransitions.AdvanceRoutingAsync(db, build.TenantId, build.RepositoryId, cancellationToken);
            await events.PublishAsync(db, new IndexBuildAccepted { TenantId = build.TenantId, RepositoryId = build.RepositoryId, BuildId = build.BuildId }, cancellationToken);
        }
        else if (build is { State: IndexBuildState.Running } && build.CurrentAttemptNumber == attempt.AttemptNumber)
        {
            build.State = !current ? IndexBuildState.Superseded : !eligible ? IndexBuildState.Pending
                : build.AttemptsUsed >= options.MaximumAttempts ? IndexBuildState.Failed : IndexBuildState.Pending;
            if (build.State == IndexBuildState.Pending) await builds.ScheduleAsync(db, build.BuildId, Due.After(TimeSpan.FromSeconds(30)), cancellationToken);
        }
        // Repository deletion is the only change that disables indexing on a repository.
        var entry = attempt.State == IndexAttemptState.Revoked
            ? BuildAudit.Entry(AuditActions.CompletionRevoked, build!, repository, new() { Attempt = claim.AttemptNumber, Commit = build!.PinnedCommit,
                Cause = repository is not { Lifecycle: RepositoryLifecycle.Active, IndexingEnabled: true } ? CompletionRevocationCause.RepositoryDeleted
                    : !current ? CompletionRevocationCause.Superseded : CompletionRevocationCause.TenantInactive }, now)
            : accepted ? BuildAudit.Attempt(AuditActions.BuildAccepted, build!, repository, claim.AttemptNumber, now)
            : BuildAudit.Entry(attempt.State == IndexAttemptState.Failed ? AuditActions.AttemptFailed : AuditActions.CompletionRejected, build!, repository,
                new() { Attempt = claim.AttemptNumber, Commit = build!.PinnedCommit, ErrorCode = attempt.ValidationLastErrorCode,
                    FailureKind = attempt.FailureKind is { } kind ? AuditNames.Of((BuildFailureKind)kind) : null }, now);
        await BuildAudit.AppendWorkerAsync(db, audit, "completion-recovery", claim.TenantId, entry, cancellationToken);
        await leases.EndAsync(db, claim.Lease, cancellationToken);
        await db.SaveChangesAsync(cancellationToken); await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
