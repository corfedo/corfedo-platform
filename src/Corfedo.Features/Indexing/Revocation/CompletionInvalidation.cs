using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Indexing.Revocation;

internal static class CompletionInvalidation
{
    // The caller holds the tenant access lock and the repository row lock.
    public static async Task RevokeRepositoryAsync(CorfedoDbContext db, AuditLog audit, AuditSource source, Repository repository, CancellationToken ct)
    {
        var builds = await db.IndexBuilds.FromSqlInterpolated($"""
            SELECT * FROM indexing.builds WHERE "TenantId" = {repository.TenantId} AND "RepositoryId" = {repository.RepositoryId}
              AND "State" IN (0,1) ORDER BY "BuildId" FOR UPDATE
            """).ToArrayAsync(ct);
        var attempts = await db.IndexBuildAttempts.FromSqlInterpolated($"""
            SELECT * FROM indexing.build_attempts WHERE "TenantId" = {repository.TenantId} AND "RepositoryId" = {repository.RepositoryId}
              AND "State" IN (0,5,7) ORDER BY "BuildId", "AttemptNumber" FOR UPDATE
            """).ToArrayAsync(ct);
        var now = await BuildCompletions.NowAsync(db, ct);
        // A superseded build is due for nothing; a held lease expires and settles.
        foreach (var build in builds) { build.State = IndexBuildState.Superseded; build.DueAt = null; }
        foreach (var attempt in attempts) await RevokeAsync(db, audit, source, repository,
            builds.FirstOrDefault(x => x.BuildId == attempt.BuildId)?.PinnedCommit, attempt, CompletionRevocationCause.RepositoryDeleted, now, ct);
    }
    public static async Task RevokeBuildAsync(CorfedoDbContext db, AuditLog audit, AuditSource source, Repository repository, IndexBuild build, CancellationToken ct)
    {
        var attempts = await db.IndexBuildAttempts.FromSqlInterpolated($"""
            SELECT * FROM indexing.build_attempts WHERE "TenantId" = {build.TenantId} AND "BuildId" = {build.BuildId}
              AND "State" IN (0,5,7) ORDER BY "AttemptNumber" FOR UPDATE
            """).ToArrayAsync(ct);
        var now = await BuildCompletions.NowAsync(db, ct);
        foreach (var attempt in attempts) await RevokeAsync(db, audit, source, repository, build.PinnedCommit, attempt, CompletionRevocationCause.Superseded, now, ct);
    }
    private static async Task RevokeAsync(CorfedoDbContext db, AuditLog audit, AuditSource source, Repository repository, string? commit,
        IndexBuildAttempt attempt, CompletionRevocationCause cause, DateTimeOffset now, CancellationToken ct)
    {
        attempt.State = IndexAttemptState.Revoked;
        attempt.CompletedAt = now;
        if (attempt.CompletionReceivedAt is not null)
        {
            attempt.ValidationLastErrorCode = "PRODUCT_REVOKED"; attempt.ValidationLastFailedAt = now;
            audit.Append(db, source, AuditActions.CompletionRevoked.For(AuditRef.Build(attempt.BuildId),
                new() { Attempt = attempt.AttemptNumber, Commit = commit, Cause = cause }).WithRepository(repository).WithTime(now));
        }
        await CompletionAdmission.ReleaseAsync(db, attempt, null, ct);
    }
}
