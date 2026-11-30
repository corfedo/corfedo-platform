using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Features.Repositories;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Persistence;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Corfedo.Features.Indexing.Claims;

namespace Corfedo.Features.Indexing.Recovery;

/// <summary>
/// Settles an expired build lease in Corfedo Work's transaction, in a scope bound to the build's tenant: the attempt of the expired epoch, if
/// still reserved or running, becomes expired, or revoked when the build is no longer current, and releases its completion capacity; the build
/// returns to pending and is due at once, or fails after its last attempt, or is superseded. Work has locked the build, so the tenant and
/// repository rows, which the platform locks before the build, are tried without waiting: while either is held the settlement is busy and Work
/// settles it in a later pass. The attempt and the completion capacity come after the build and are waited for.
/// </summary>
public sealed class BuildLeaseExpiry(CorfedoDbContext db, EngineIndexingOptions options, AuditLog audit, BuildClaimLeases leases) : ILeaseExpiryHandler<Guid>
{
    public async ValueTask ExpiredAsync(LeaseExpiry<Guid> expiry, WorkTransaction transaction, CancellationToken cancellationToken)
    {
        var build = await db.IndexBuilds.SingleOrDefaultAsync(x => x.BuildId == expiry.Key, cancellationToken);
        if (build is null) return;
        await TenantAccessLock.AcquireSharedWithoutWaitingAsync(db, build.TenantId, cancellationToken);
        var repository = await RepositoryLock.AcquireWithoutWaitingAsync(db, build.TenantId, build.RepositoryId, cancellationToken);
        var attempt = await BuildCompletions.LockAsync(db, build.BuildId, checked((int)expiry.Epoch), cancellationToken);
        if (attempt is not { State: IndexAttemptState.Running or IndexAttemptState.Reserved }) return;
        await CompletionAdmission.LockAsync(db, cancellationToken);
        var now = await BuildCompletions.NowAsync(db, cancellationToken);
        var eligible = repository is { Lifecycle: RepositoryLifecycle.Active, IndexingEnabled: true } && repository.DesiredGeneration == build.Generation
            && build.State == IndexBuildState.Running;
        attempt.State = eligible ? IndexAttemptState.Expired : IndexAttemptState.Revoked;
        attempt.CompletedAt = now;
        await CompletionAdmission.ReleaseAsync(db, attempt, null, cancellationToken);
        if (build.State == IndexBuildState.Running && build.CurrentAttemptNumber == attempt.AttemptNumber)
        {
            // An assigned attempt was counted when it was assigned.
            if (attempt.AssignedAt is null) build.AttemptsUsed++;
            build.State = !eligible ? IndexBuildState.Superseded : build.AttemptsUsed >= options.MaximumAttempts ? IndexBuildState.Failed : IndexBuildState.Pending;
            await leases.ScheduleAsync(db, build.BuildId, build.State == IndexBuildState.Pending ? Due.Now : Due.None, cancellationToken);
        }
        await BuildAudit.AppendWorkerAsync(db, audit, "build-lease-recovery", build.TenantId,
            BuildAudit.Attempt(AuditActions.AttemptExpired, build, repository, attempt.AttemptNumber, now), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }
}
