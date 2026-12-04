using Corfedo.Contracts.Authorization;
using Corfedo.Data.Context;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Runtime.Authorization;

/// <summary>
/// Whether work admitted for a member may still take effect: the member has effective access in the workspace
/// (<see cref="ProductAccessQueries.Members(CorfedoDbContext, Guid, Guid)"/>, directory conditions included) in the access episode the
/// work was admitted in. A member removed and restored, suspended and restored, or deactivated and reactivated by a directory is in a
/// later episode, so work admitted before the change never takes effect. The effect's own permissions are the caller's to check.
/// </summary>
public static class AccessStamps
{
    /// <summary>
    /// The current stamps among <paramref name="stamps"/>. Call inside the transaction of the effect after locking the
    /// <c>identity.tenant_access</c> row of every stamped workspace <c>FOR SHARE</c>, then every stamped actor's
    /// <c>identity.actors</c> row <c>FOR SHARE</c> or stronger, and keep the transaction until the effect commits. The writers that
    /// restrict, lift, remove or restore a member's access hold the workspace's row <c>FOR UPDATE</c>, and the writers of the actor's
    /// security revision update the actor's row, so each one either commits before this read or waits for the effect. A context bound
    /// to no workspace reads each stamp's workspace by explicit predicates.
    /// </summary>
    public static async Task<IReadOnlySet<AccessStamp>> CurrentAsync(CorfedoDbContext db, IEnumerable<AccessStamp> stamps,
        CancellationToken cancellationToken)
    {
        var current = new HashSet<AccessStamp>();
        foreach (var stamp in stamps.Distinct().OrderBy(x => x.TenantId).ThenBy(x => x.ActorId))
        {
            var episode = await ProductAccessQueries.Members(db, stamp.TenantId, stamp.ActorId)
                .Select(x => new { x.MemberRevision, x.SecurityRevision }).SingleOrDefaultAsync(cancellationToken);
            if (episode is not null && episode.MemberRevision == stamp.MemberRevision && episode.SecurityRevision == stamp.SecurityRevision)
                current.Add(stamp);
        }
        return current;
    }
}
