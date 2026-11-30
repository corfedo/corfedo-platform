using Corfedo.Contracts.Access;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Members;

/// <summary>
/// The member status of the member and group reads and of the Status filter, from the membership conditions of effective access
/// (<see cref="ProductAccessQueries.Conditions"/>): Active alone without any condition, otherwise each condition that holds.
/// </summary>
internal static class MemberStatuses
{
    /// <summary>The status of each actor's membership among <paramref name="memberships"/>.</summary>
    public static Task<Dictionary<Guid, IReadOnlyList<MemberStatus>>> OfAsync(CorfedoDbContext db, IQueryable<TenantMembership> memberships,
        CancellationToken cancellationToken) =>
        ProductAccessQueries.Conditions(db, memberships)
            .Select(x => new { x.Membership.ActorId, x.Suspended, x.DirectoryDeactivated, x.NotProvisioned, x.AccountDisabled })
            .ToDictionaryAsync(x => x.ActorId, x => Of(x.Suspended, x.DirectoryDeactivated, x.NotProvisioned, x.AccountDisabled), cancellationToken);

    /// <summary>The memberships with <paramref name="status"/>.</summary>
    public static IQueryable<TenantMembership> Where(CorfedoDbContext db, IQueryable<TenantMembership> memberships, MemberStatus status)
    {
        var conditions = ProductAccessQueries.Conditions(db, memberships);
        return (status switch
        {
            MemberStatus.Active => conditions.Where(x => !x.Suspended && !x.AccountDisabled && !x.DirectoryDeactivated && !x.NotProvisioned),
            MemberStatus.Suspended => conditions.Where(x => x.Suspended),
            MemberStatus.DirectoryDeactivated => conditions.Where(x => x.DirectoryDeactivated),
            MemberStatus.NotProvisioned => conditions.Where(x => x.NotProvisioned),
            MemberStatus.AccountDisabled => conditions.Where(x => x.AccountDisabled),
            _ => throw new ArgumentOutOfRangeException(nameof(status))
        }).Select(x => x.Membership);
    }

    private static IReadOnlyList<MemberStatus> Of(bool suspended, bool directoryDeactivated, bool notProvisioned, bool accountDisabled)
    {
        var status = new List<MemberStatus>(4);
        if (suspended) status.Add(MemberStatus.Suspended);
        if (directoryDeactivated) status.Add(MemberStatus.DirectoryDeactivated);
        if (notProvisioned) status.Add(MemberStatus.NotProvisioned);
        if (accountDisabled) status.Add(MemberStatus.AccountDisabled);
        if (status.Count == 0) status.Add(MemberStatus.Active);
        return status;
    }
}
