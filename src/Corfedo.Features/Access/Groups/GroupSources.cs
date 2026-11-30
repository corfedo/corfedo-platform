using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Groups;

/// <summary>Who writes a group's members: an administrator, the claims of a sign-in connection, or a provisioning directory.</summary>
internal sealed record GroupSource
{
    public required GroupSourceKind Kind { get; init; }
    public Guid? ConnectionId { get; init; }
    public Guid? DirectoryId { get; init; }
    /// <summary>The SCIM <c>externalId</c> of a directory group.</summary>
    public string? ExternalId { get; init; }
}

/// <summary>
/// Moves a group to another source, as an administrator's source change and a directory's takeover do. The caller holds the tenant access lock,
/// decides which members stay, advances the access revision with the returned entry and adds claim values of a claims source after saving.
/// </summary>
internal static class GroupSources
{
    /// <summary>
    /// Deletes the group's <paramref name="claimValues"/> and saves, since their foreign key includes the source; sets the source, which clears
    /// the directory fields of a group leaving a directory; and returns the <c>group.changed</c> entry with the source change and references
    /// to the connection and the directory it sets or leaves.
    /// </summary>
    public static async Task<AuditEntry> SetAsync(CorfedoDbContext db, Group group, GroupSource target, IReadOnlyList<GroupClaimValue> claimValues,
        GroupChangedDetail detail, CancellationToken cancellationToken)
    {
        db.GroupClaimValues.RemoveRange(claimValues);
        await db.SaveChangesAsync(cancellationToken);
        var (from, connection, directory) = (group.SourceKind, group.SourceConnectionId, group.SourceDirectoryId);
        (group.SourceKind, group.SourceConnectionId, group.SourceDirectoryId, group.ExternalId) = (target.Kind, target.ConnectionId, target.DirectoryId, target.ExternalId);
        group.Revision = checked(group.Revision + 1);
        var entry = AuditActions.GroupChanged.For(AuditRef.Group(group.GroupId, group.Name), detail with
        {
            Source = from == target.Kind ? null : new() { From = AuditNames.Of(from), To = AuditNames.Of(target.Kind) },
            ClaimValuesChanged = detail.ClaimValuesChanged || claimValues.Count > 0
        });
        if ((target.ConnectionId ?? connection) is { } named)
            entry = entry.With(AuditReferenceRole.Connection, AuditRef.SignInConnection(named,
                await db.SignInConnections.Where(x => x.ConnectionId == named).Select(x => x.Name).SingleAsync(cancellationToken)));
        if ((target.DirectoryId ?? directory) is { } managing)
            entry = entry.With(AuditReferenceRole.Directory, await (from row in db.ScimDirectories
                                                                    join linked in db.SignInConnections on row.ConnectionId equals linked.ConnectionId
                                                                    where row.DirectoryId == managing
                                                                    select AuditRef.ScimDirectory(row.DirectoryId, linked.Name)).SingleAsync(cancellationToken));
        return entry;
    }
}
