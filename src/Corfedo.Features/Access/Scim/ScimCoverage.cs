using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Identity.ClientConnections;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Scim;

/// <summary>
/// The members a directory covers: an identity of theirs lies in the directory's population (its issuer and subject mapping), whichever
/// connection they signed in through. Covered members without a live directory user of the directory are those Required keeps out.
/// </summary>
public sealed class ScimCoverage(MemberCredentialRevocation credentials, TenantAccessRevisionUpdater revisions)
{
    public static IQueryable<TenantMembership> Unprovisioned(CorfedoDbContext db, ScimDirectory directory)
    {
        var identities = db.ExternalIdentities.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]);
        return db.Memberships.Where(member => identities.Any(x => x.ActorId == member.ActorId && x.Issuer == directory.Issuer
                && x.SubjectMapping == directory.SubjectMapping)
            && !db.ScimDirectoryUsers.Any(x => x.DirectoryId == directory.DirectoryId && x.DeletedAt == null && x.ActorId == member.ActorId));
    }

    /// <summary>
    /// Keeps out the members the directory's Required state covers without a directory user: their credentials are revoked, so a later
    /// provisioning lets them in only with a fresh sign-in, and each member's access change is recorded. The caller holds the tenant access
    /// lock, evaluates the members before the state changes and applies the administrator safeguard after saving.
    /// </summary>
    public async Task KeepOutAsync(TenantAccessState access, AuditSource source, IReadOnlyList<TenantMembership> members, CancellationToken cancellationToken)
    {
        foreach (var member in members)
        {
            await credentials.RevokeAsync(member, source, MemberRestriction.DirectoryNotProvisioned, cancellationToken);
            await revisions.AdvanceAsync(access, source, ChangeKind.MemberAccess, member.ActorId);
        }
    }

    /// <summary>
    /// Lets the members a Required state kept out in again once it ends: their credential revisions advance, so nothing issued before or during
    /// it works and they sign in afresh, and each member's access change is recorded.
    /// </summary>
    public async Task LetInAsync(TenantAccessState access, AuditSource source, IReadOnlyList<TenantMembership> members)
    {
        foreach (var member in members)
        {
            member.AdvanceCredentialRevision();
            await revisions.AdvanceAsync(access, source, ChangeKind.MemberAccess, member.ActorId);
        }
    }
}
