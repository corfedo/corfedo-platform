using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Identity;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Profiles;

/// <summary>
/// Which profiles an actor may use. Profile use is a resource access check beside <c>AiInvoke</c>: administrators and holders of the
/// AI administrator role use every profile; other members use profiles available to all members or to a group they belong to. The same
/// availability applies on every channel.
/// </summary>
public static class ProfileAvailability
{
    public static async Task<IQueryable<AgentProfile>> AvailableAsync(CorfedoDbContext db, Guid actor, CancellationToken cancellationToken)
    {
        var profiles = db.AgentProfiles.AsNoTracking().Where(x => !x.IsDeleted);
        return await UsesEveryProfileAsync(db, actor, cancellationToken) ? profiles
            : profiles.Where(profile => profile.Availability == AgentProfileAvailability.AllMembers
                || db.AgentProfileGroups.Any(available => available.ProfileId == profile.ProfileId
                    && db.GroupMembers.Any(member => member.GroupId == available.GroupId && member.ActorId == actor)));
    }

    private static Task<bool> UsesEveryProfileAsync(CorfedoDbContext db, Guid actor, CancellationToken cancellationToken) =>
        db.Memberships.AsNoTracking().AnyAsync(membership => membership.ActorId == actor && membership.State == MembershipState.Active
            && (membership.Role == MembershipRole.Administrator
                    && db.Actors.IgnoreQueryFilters(new[] { CorfedoQueryFilters.IdentityAccess }).Any(x => x.ActorId == actor && x.Kind == ActorKind.User)
                || db.ActorGrants.Any(grant => grant.ActorId == actor && grant.Role == TenantRole.AiAdministrator)
                || db.GroupGrants.Any(grant => grant.Role == TenantRole.AiAdministrator
                    && db.GroupMembers.Any(member => member.GroupId == grant.GroupId && member.ActorId == actor))), cancellationToken);
}
