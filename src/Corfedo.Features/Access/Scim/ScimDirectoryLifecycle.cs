using Corfedo.Contracts.Access;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Access.Groups;
using Corfedo.Features.Access.Scim.Users;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Authorization;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Scim;

/// <summary>
/// A directory's state changes after Draft and its detachment, shared by administration and recovery. The caller holds the tenant access lock,
/// has checked the directory's revision and applies the administrator safeguard where it applies.
/// </summary>
public sealed class ScimDirectoryLifecycle(CorfedoDbContext db, ScimCoverage coverage, TenantAccessRevisionUpdater revisions, AuditLog audit, JobOperations jobs)
{
    /// <summary>
    /// Moves a directory between Syncing and Required. Turning on Required keeps out the covered members without a directory user, evaluated
    /// before the state changes; turning it off lets the same members in again with a fresh sign-in.
    /// </summary>
    public async Task SetStateAsync(TenantAccessState access, ScimDirectory directory, string connectionName, ScimDirectoryState state, AuditSource source,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var from = directory.State;
        var unprovisioned = from == ScimDirectoryState.Draft ? []
            : await ScimCoverage.Unprovisioned(db, directory).OrderBy(x => x.ActorId).ToListAsync(cancellationToken);
        directory.State = state;
        directory.Revision = checked(directory.Revision + 1);
        ScimDirectoryHandlers.Announce(db, directory);
        audit.Append(db, source, AuditActions.ScimDirectoryStateChanged.For(ScimDirectoryHandlers.Subject(directory, connectionName),
            new() { From = AuditNames.Of(from), To = AuditNames.Of(state) }).WithTime(now));
        if (state == ScimDirectoryState.Required) await coverage.KeepOutAsync(access, source, unprovisioned, cancellationToken);
        else await coverage.LetInAsync(access, source, unprovisioned);
    }

    /// <summary>What detaching the directory changes, read without locks for its confirmation.</summary>
    public static async Task<GetScimDetachmentResponse> PreviewAsync(CorfedoDbContext db, ScimDirectory directory, long accessRevision,
        CancellationToken cancellationToken)
    {
        static ScimListedMember Listed(TenantMembership member) =>
            new() { ActorId = member.ActorId, DisplayName = member.DisplayName, Administrator = member.Role == MembershipRole.Administrator };
        var managed = await Managed(db, directory).AsNoTracking().ToListAsync(cancellationToken);
        var deactivated = await Deactivated(db, directory).ToListAsync(cancellationToken);
        var restored = directory.State == ScimDirectoryState.Required
            ? await ScimCoverage.Unprovisioned(db, directory).AsNoTracking().ToListAsync(cancellationToken) : [];
        var removed = await Removed(db, directory).AsNoTracking().ToListAsync(cancellationToken);
        var groups = await db.Groups.AsNoTracking().Where(x => x.SourceDirectoryId == directory.DirectoryId).OrderBy(x => x.Name)
            .Select(x => new ScimDetachedGroup { GroupId = x.GroupId, Name = x.Name }).ToListAsync(cancellationToken);
        return new()
        {
            DirectoryId = directory.DirectoryId, AccessRevision = accessRevision, ManagedMembers = managed.Count,
            Suspended = Order(managed.Where(x => x.State == MembershipState.Active && deactivated.Contains(x.ActorId))).Select(Listed).ToArray(),
            Restored = Order(restored).Select(Listed).ToArray(), Removed = Order(removed).Select(Listed).ToArray(), Groups = groups
        };
    }

    /// <summary>
    /// Detaches the directory: revokes its credentials, so later SCIM requests get <c>401</c>; Corfedo administrators manage its members
    /// and groups afterwards. Members it deactivated (no active directory user there) become suspended in Corfedo, so the restriction
    /// outlives the directory; members its Required state kept out are let in again with a fresh sign-in; members it deleted stay removed
    /// and become suspended, so only Allow to rejoin readmits them; its groups become manual with their members; offers of groups to it are
    /// withdrawn. Its live users end at the detachment time; they and its tombstones stay for audit, and its problems are deleted. Staged
    /// users of other directories that were refused because one of its users had the same person become due again.
    /// </summary>
    public async Task DetachAsync(TenantAccessState access, ScimDirectory directory, string connectionName, AuditSource source, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var reference = ScimDirectoryHandlers.Subject(directory, connectionName);
        var credentials = await db.ScimDirectoryCredentials.Where(x => x.DirectoryId == directory.DirectoryId && x.RevokedAt == null).ToListAsync(cancellationToken);
        foreach (var credential in credentials) credential.RevokedAt = now;
        var restored = directory.State == ScimDirectoryState.Required
            ? await ScimCoverage.Unprovisioned(db, directory).OrderBy(x => x.ActorId).ToListAsync(cancellationToken) : [];
        var deactivated = (await Deactivated(db, directory).ToListAsync(cancellationToken)).ToHashSet();
        var managed = await Managed(db, directory).OrderBy(x => x.ActorId).ToListAsync(cancellationToken);
        var removed = await Removed(db, directory).OrderBy(x => x.ActorId).ToListAsync(cancellationToken);
        var suspended = 0;
        foreach (var member in managed.Concat(removed))
        {
            member.SourceDirectoryId = null;
            if (member.State != MembershipState.Active || member.RemovedAt is null && !deactivated.Contains(member.ActorId)) continue;
            member.State = MembershipState.Suspended;
            if (member.RemovedAt is null) suspended++;
            await revisions.AdvanceAsync(access, source, ChangeKind.MemberAccess, member.ActorId, AuditActions.MembershipChanged.For(AuditRef.Actor(member.ActorId),
                new() { State = new() { From = AuditNames.Of(MembershipState.Active), To = AuditNames.Of(MembershipState.Suspended) } })
                .With(AuditReferenceRole.Directory, reference).WithTime(now));
        }
        await coverage.LetInAsync(access, source, restored);
        var groups = await db.Groups.Where(x => x.SourceDirectoryId == directory.DirectoryId).OrderBy(x => x.GroupId).ToListAsync(cancellationToken);
        foreach (var group in groups)
            await revisions.AdvanceAsync(access, source, ChangeKind.GroupAccess, group.GroupId,
                await GroupSources.SetAsync(db, group, new() { Kind = GroupSourceKind.Manual }, [], new(), cancellationToken));
        db.ScimGroupHandovers.RemoveRange(await db.ScimGroupHandovers.Where(x => x.DirectoryId == directory.DirectoryId).ToListAsync(cancellationToken));
        await db.ScimRequestProblems.Where(x => x.DirectoryId == directory.DirectoryId).ExecuteDeleteAsync(cancellationToken);
        // Its live users end with it, after the reads above, so a directory attached later can provision the same people.
        var ended = await db.ScimDirectoryUsers.Where(x => x.DirectoryId == directory.DirectoryId && x.DeletedAt == null && x.ActorId != null)
            .Select(x => x.ActorId!.Value).ToListAsync(cancellationToken);
        await db.ScimDirectoryUsers.Where(x => x.DirectoryId == directory.DirectoryId && x.DeletedAt == null)
            .ExecuteUpdateAsync(x => x.SetProperty(user => user.DeletedAt, now).SetProperty(user => user.Revision, user => user.Revision + 1), cancellationToken);
        await ScimUserApplication.ReleaseAsync(db, jobs, ended, cancellationToken);
        directory.State = ScimDirectoryState.Detached;
        directory.DetachedAt = now;
        directory.Revision = checked(directory.Revision + 1);
        ScimDirectoryHandlers.Announce(db, directory);
        audit.Append(db, source, AuditActions.ScimDirectoryDetached.For(reference, new()
        {
            Managed = managed.Count, Suspended = suspended, Restored = restored.Count, Removed = removed.Count, Groups = groups.Count, Credentials = credentials.Count
        }).WithTime(now));
    }

    private static IEnumerable<TenantMembership> Order(IEnumerable<TenantMembership> members) => members.OrderBy(x => x.DisplayName).ThenBy(x => x.ActorId);

    private static IQueryable<TenantMembership> Managed(CorfedoDbContext db, ScimDirectory directory) =>
        db.Memberships.Where(x => x.SourceDirectoryId == directory.DirectoryId);

    // Managed members the directory keeps out, by the standing rule of effective access, so detachment never lets in someone it withheld.
    private static IQueryable<Guid> Deactivated(CorfedoDbContext db, ScimDirectory directory) =>
        ProductAccessQueries.Conditions(db, Managed(db, directory)).Where(x => x.DirectoryDeactivated).Select(x => x.Membership.ActorId);

    // A membership the directory deleted stays removed with the directory as its source.
    private static IQueryable<TenantMembership> Removed(CorfedoDbContext db, ScimDirectory directory) =>
        db.Memberships.IgnoreQueryFilters([CorfedoQueryFilters.SoftDeletion]).Where(x => x.SourceDirectoryId == directory.DirectoryId && x.RemovedAt != null);
}
