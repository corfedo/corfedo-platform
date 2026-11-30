using System.Security.Cryptography;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Engine;
using Corfedo.Features.Fleet.Nodes;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Indexing;

internal static class BuildCompletions
{
    public static Task<DateTimeOffset> NowAsync(CorfedoDbContext db, CancellationToken ct) =>
        db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);
    public static Task<IndexBuildAttempt?> LockAsync(CorfedoDbContext db, Guid build, int number, CancellationToken ct) =>
        db.IndexBuildAttempts.FromSqlInterpolated($"SELECT * FROM indexing.build_attempts WHERE \"BuildId\" = {build} AND \"AttemptNumber\" = {number} FOR UPDATE").SingleOrDefaultAsync(ct);
    public static byte[] Fingerprint(CompleteBuildRequest input) => SHA256.HashData(input.ToByteArray());
    public static CompletionDecision? Replay(IndexBuildAttempt? attempt, CompleteBuildRequest input)
    {
        if (attempt is null || attempt.WorkerId != input.Authority.Node.NodeId || attempt.WorkerIncarnation != EngineNodes.Incarnation(input.Authority.Node))
            return CompletionDecision.Fenced;
        if (attempt.CompletionId is null) return null;
        if (attempt.CompletionId != EngineGuid.FromBytes(input.CompletionId) || attempt.CompletionFingerprint is not { } hash
            || !CryptographicOperations.FixedTimeEquals(hash, Fingerprint(input))) return CompletionDecision.Conflict;
        return attempt.State switch
        {
            IndexAttemptState.Completing => CompletionDecision.Received,
            IndexAttemptState.Accepted => CompletionDecision.AlreadyAccepted,
            IndexAttemptState.Failed => CompletionDecision.FailureRecorded,
            IndexAttemptState.Rejected => CompletionDecision.Rejected,
            IndexAttemptState.Revoked => CompletionDecision.Revoked,
            _ => throw new InvalidOperationException("Invalid durable completion state.")
        };
    }
    // The build lease is checked when the receipt ends it.
    public static bool Eligible(IndexBuildAttempt? attempt, IndexBuild? build, Repository? repository, EngineNode? node, AttemptAuthority authority) =>
        attempt is { State: IndexAttemptState.Running, CompletionCapacityHeld: true }
        && build is { State: IndexBuildState.Running } && node is { Role: EngineNodeRole.Indexer } && EngineCompatibility.Indexes(node)
        && node.Incarnation == EngineNodes.Incarnation(authority.Node)
        && attempt.WorkerId == node.NodeId && attempt.WorkerIncarnation == node.Incarnation && build.CurrentAttemptNumber == attempt.AttemptNumber
        && repository is { Lifecycle: RepositoryLifecycle.Active, IndexingEnabled: true } && repository.DesiredGeneration == build.Generation;
    public static ContentIdentity Content(IndexBuild build, IndexBuildAttempt attempt) => new() { TenantId = EngineGuid.ToBytes(build.TenantId),
        RepositoryId = (ulong)build.RepositoryId, Build = new() { BuildId = EngineGuid.ToBytes(build.BuildId), Attempt = (uint)attempt.AttemptNumber }, SourceRevision = build.PinnedCommit };
}
