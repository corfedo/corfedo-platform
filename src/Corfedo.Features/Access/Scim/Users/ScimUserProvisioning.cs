using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Access.Members;
using Corfedo.Features.Access.Scim.Problems;
using Corfedo.Identity.ClientConnections;
using Corfedo.Identity.SignIn;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Scim.Users;

/// <summary>
/// What a directory user of a syncing or required directory does to the workspace. The caller holds the tenant access lock in its transaction
/// and saves; every change is audited with <paramref name="source"/> and references the directory.
/// <list type="bullet">
/// <item>Applying a staged user resolves its identity key: an existing identity gives its actor, otherwise a user actor and an unverified
/// identity are created. The actor's membership is created as an active Member, restored from removal as a Member with the inherited API-key
/// policy and its local state kept, or adopted as it is; the directory then manages it and names it. A service account, or an actor that
/// already has a live directory user in the workspace, cannot be applied.</item>
/// <item>Deactivation by the directory revokes the member's credentials in the workspace; reactivation advances the credential revision, so
/// the person signs in again. Neither touches a local suspension.</item>
/// <item>Deleting an applied user removes its membership through <see cref="MemberRemoval"/>, which keeps the local state and the managing
/// directory, so admission does not restore it (the readmission barrier).</item>
/// </list>
/// </summary>
public sealed class ScimUserProvisioning(CorfedoDbContext db, AuditLog audit, TenantAccessRevisionUpdater revisions, MemberCredentialRevocation credentials,
    MemberRemoval removal)
{
    /// <summary>Applies the staged <paramref name="user"/>; returns why it cannot be applied, and then changes nothing.</summary>
    public async Task<ScimProblem?> ApplyAsync(TenantAccessState access, ScimDirectory directory, ScimDirectoryUser user, AuditSource source,
        CancellationToken cancellationToken)
    {
        await IdentityLocks.LockSubjectAsync(db, directory.Issuer, directory.SubjectMapping, user.Subject, cancellationToken);
        var identity = await db.ExternalIdentities.SingleOrDefaultAsync(x => x.Issuer == directory.Issuer && x.SubjectMapping == directory.SubjectMapping
            && x.Subject == user.Subject, cancellationToken);
        if (identity is not null)
        {
            var kind = await db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).Where(x => x.ActorId == identity.ActorId).Select(x => x.Kind)
                .SingleAsync(cancellationToken);
            if (kind != ActorKind.User || await db.ServiceAccounts.AnyAsync(x => x.ActorId == identity.ActorId, cancellationToken))
                return ScimProblem.Uniqueness("The identity belongs to a service account, which a directory cannot provision.", ScimProblemCause.ServiceAccount);
            // Users applied earlier in this unit of work, such as a batch of the application job, are not saved yet.
            if (db.ScimDirectoryUsers.Local.Any(x => x.ActorId == identity.ActorId && x.DeletedAt == null && x.UserId != user.UserId)
                || await db.ScimDirectoryUsers.AnyAsync(x => x.ActorId == identity.ActorId && x.DeletedAt == null && x.UserId != user.UserId, cancellationToken))
                return ScimProblem.Uniqueness("The person already has a directory user in this workspace.", ScimProblemCause.ProvisionedElsewhere);
        }
        var actorId = identity?.ActorId ?? Guid.NewGuid();
        if (identity is null)
        {
            db.Actors.Add(new() { ActorId = actorId, Kind = ActorKind.User });
            // The identity is proven by its first sign-in; SCIM never writes its profile, which other workspaces read.
            db.ExternalIdentities.Add(new() { Issuer = directory.Issuer, SubjectMapping = directory.SubjectMapping, Subject = user.Subject, ActorId = actorId });
            audit.Append(db, source, AuditActions.IdentityCreated.For(AuditRef.Actor(actorId)));
        }
        var member = identity is null ? null
            : await db.Memberships.IgnoreQueryFilters([CorfedoQueryFilters.SoftDeletion]).SingleOrDefaultAsync(x => x.ActorId == actorId, cancellationToken);
        var before = member is { RemovedAt: null } ? await ProductAccessQueries.DirectoryStandingAsync(db, access.TenantId, actorId, cancellationToken) : null;
        ScimMembershipProvisioning provisioning;
        if (member is null)
        {
            member = new() { TenantId = access.TenantId, ActorId = actorId, Role = MembershipRole.Member, State = MembershipState.Active };
            db.Memberships.Add(member);
            provisioning = ScimMembershipProvisioning.Created;
        }
        else if (member.RemovedAt is not null)
        {
            member.Role = MembershipRole.Member;
            member.PersonalApiKeys = MemberApiKeyPolicy.Inherit;
            member.RemovedAt = null;
            // Nothing authenticated while the membership was removed becomes usable.
            member.AdvanceCredentialRevision();
            provisioning = ScimMembershipProvisioning.Restored;
        }
        else provisioning = ScimMembershipProvisioning.Adopted;
        member.SourceDirectoryId = directory.DirectoryId;
        member.DisplayName = await NameAsync(user, actorId, cancellationToken);
        user.ActorId = actorId;
        user.RefusedRevision = null;
        await ScimRequestProblems.ResolveAsync(db, directory.DirectoryId, ScimResourceKind.User, user.UserId, cancellationToken);
        if (provisioning == ScimMembershipProvisioning.Adopted)
        {
            if (!user.Active) await credentials.RevokeAsync(member, source, MemberRestriction.DirectoryDeactivated, cancellationToken);
            // A member that a required directory kept out signs in again now that it is provisioned.
            else if (before == DirectoryStanding.NotProvisioned) member.AdvanceCredentialRevision();
        }
        await revisions.AdvanceAsync(access, source, ChangeKind.MemberAccess, actorId, AuditActions.ScimUserProvisioned.For(AuditRef.Actor(actorId),
            new() { Membership = provisioning, IdentityCreated = identity is null, Active = user.Active })
            .With(AuditReferenceRole.Directory, await ReferenceAsync(directory, cancellationToken)));
        return null;
    }

    /// <summary>
    /// The effects of a change of the applied <paramref name="user"/> from <paramref name="previous"/>: a change of <c>active</c> restricts or
    /// lifts the member's access, and the directory's profile names the membership. Writes nothing when neither changed.
    /// </summary>
    public async Task ChangeAsync(TenantAccessState access, ScimDirectory directory, ScimDirectoryUser user, ScimUserValues previous, AuditSource source,
        CancellationToken cancellationToken)
    {
        var actorId = user.ActorId!.Value;
        var member = await db.Memberships.SingleOrDefaultAsync(x => x.ActorId == actorId, cancellationToken);
        if (member is null) return;
        var activeChanged = previous.Active != user.Active;
        var attributes = ChangedAttributes(previous, user);
        if (!activeChanged && attributes.Count == 0) return;
        if (activeChanged && !user.Active) await credentials.RevokeAsync(member, source, MemberRestriction.DirectoryDeactivated, cancellationToken);
        else if (activeChanged) member.AdvanceCredentialRevision();
        if (await NameAsync(user, actorId, cancellationToken) is var name && name != member.DisplayName) member.DisplayName = name;
        var entry = AuditActions.ScimUserChanged.For(AuditRef.Actor(actorId), new()
        {
            Active = activeChanged ? new() { From = previous.Active ?? true, To = user.Active } : null, Attributes = attributes
        }).With(AuditReferenceRole.Directory, await ReferenceAsync(directory, cancellationToken));
        if (activeChanged) await revisions.AdvanceAsync(access, source, ChangeKind.MemberAccess, actorId, entry);
        else audit.Append(db, source, entry);
    }

    /// <summary>Removes the membership of the deleted, applied <paramref name="user"/>; a membership already removed stays as it is.</summary>
    public async Task DeleteAsync(TenantAccessState access, ScimDirectory directory, ScimDirectoryUser user, AuditSource source, CancellationToken cancellationToken)
    {
        if (await db.Memberships.SingleOrDefaultAsync(x => x.ActorId == user.ActorId, cancellationToken) is { } member)
            await removal.RemoveAsync(access, member, source, (AuditReferenceRole.Directory, await ReferenceAsync(directory, cancellationToken)), cancellationToken);
    }

    // The directory's name for the person, or the name their identities give when it sends none.
    private async Task<string?> NameAsync(ScimDirectoryUser user, Guid actorId, CancellationToken cancellationToken) =>
        ManagedName(user) ?? await MemberNames.UserAsync(db, actorId, cancellationToken);

    internal static string? ManagedName(ScimDirectoryUser user)
    {
        if (!string.IsNullOrWhiteSpace(user.DisplayName)) return user.DisplayName;
        if (!string.IsNullOrWhiteSpace(user.FormattedName)) return user.FormattedName;
        var parts = string.Join(' ', new[] { user.GivenName, user.FamilyName }.Where(x => !string.IsNullOrWhiteSpace(x)));
        return parts.Length > 0 ? parts : null;
    }

    private static List<string> ChangedAttributes(ScimUserValues previous, ScimDirectoryUser user)
    {
        var changed = new List<string>();
        if (previous.UserName != user.UserName) changed.Add("userName");
        if (previous.DisplayName != user.DisplayName) changed.Add("displayName");
        if ((previous.GivenName, previous.FamilyName, previous.Formatted) != (user.GivenName, user.FamilyName, user.FormattedName)) changed.Add("name");
        if (!previous.Emails.SequenceEqual(user.Emails.Select(x => new ScimUserEmail { Value = x.Value, Type = x.Type, Primary = x.Primary }))) changed.Add("emails");
        return changed;
    }

    // The directory reference of the entries, labelled with the linked connection's name, read once per directory.
    private async Task<AuditRef> ReferenceAsync(ScimDirectory directory, CancellationToken cancellationToken)
    {
        if (_reference is { } known && known.Directory == directory.DirectoryId) return known.Ref;
        var reference = ScimDirectoryHandlers.Subject(directory, await db.SignInConnections.Where(x => x.ConnectionId == directory.ConnectionId)
            .Select(x => x.Name).SingleAsync(cancellationToken));
        _reference = (directory.DirectoryId, reference);
        return reference;
    }

    private (Guid Directory, AuditRef Ref)? _reference;
}
