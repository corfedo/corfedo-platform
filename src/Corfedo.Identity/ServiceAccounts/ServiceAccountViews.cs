using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.OAuth;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.ServiceAccounts;

internal static class ServiceAccountViews
{
    internal static IQueryable<ServiceAccountSummary> Query(CorfedoDbContext db) =>
        from profile in db.ServiceAccounts.AsNoTracking()
        join member in db.Memberships.AsNoTracking() on profile.ActorId equals member.ActorId
        join actor in db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking() on profile.ActorId equals actor.ActorId
        where actor.Kind == ActorKind.ServiceAccount
        select new ServiceAccountSummary
        {
            ActorId = profile.ActorId, Name = profile.Name, Description = profile.Description,
            State = member.State == MembershipState.Active ? ServiceAccountState.Active : ServiceAccountState.Disabled,
            TenantRoles = db.ActorGrants.Where(x => x.ActorId == profile.ActorId).OrderBy(x => x.Role)
                .Select(x => (ServiceAccountTenantRole)x.Role).ToArray(),
            RepositoryReaderIds = db.RepositoryActorGrants.Where(x => x.ActorId == profile.ActorId && x.Role == RepositoryRole.Reader)
                .OrderBy(x => x.RepositoryId).Select(x => x.RepositoryId).ToArray(),
            KeyCount = db.ClientConnections.Count(x => x.ActorId == profile.ActorId && x.Kind == ClientConnectionKind.ApiKey),
            CreatedByActorId = profile.CreatedByActorId, CreatedAt = profile.CreatedAt, Revision = profile.Revision
        };
}
