using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Access.Groups;
using Corfedo.Features.Access.Scim.Endpoint;
using Corfedo.Features.Access.Scim.Problems;
using Corfedo.Features.Access.Scim.Users;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Scim.Groups;

/// <summary>
/// The Groups resource of a directory. A directory group is a workspace group whose members the directory writes: they are its applied
/// users, by directory user ID, and a staged user named as a member is applied first (one that cannot be applied answers <c>409</c>). Names
/// are unique among the workspace's live groups. Groups are refused while the directory is a draft.
/// <para>
/// A group an administrator offered to the directory (a pending handover) is found by the directory's <c>displayName</c> lookups when it
/// matches by name, and only by its <c>externalId</c> when it matches by Entra object ID. The directory's first write to it takes it over in
/// place through the group's source change: its claim values are deleted, the directory becomes its source and the directory's members replace
/// its members. An object-ID handover refuses a different <c>externalId</c>.
/// </para>
/// Reads run without the tenant access lock; each change is one transaction under it (<see cref="ScimChanges"/>). A request that changes nothing
/// writes no audit entry and advances no revision; a change writes one <c>group.changed</c> entry with member counts, with the directory as the
/// source and a reference.
/// </summary>
public sealed class ScimGroupHandlers(CorfedoDbContext db, ScimChanges changes, ScimUserProvisioning users, GroupRemoval removal,
    TenantAccessRevisionUpdater revisions, TimeProvider time)
    : IOperationHandler<GetScimGroup, ScimGroupOutcome>, IOperationHandler<ListScimGroups, ScimGroupPage>, IOperationHandler<CreateScimGroup, ScimGroupOutcome>,
        IOperationHandler<ReplaceScimGroup, ScimGroupOutcome>, IOperationHandler<PatchScimGroup, ScimGroupOutcome>,
        IOperationHandler<DeleteScimGroup, ScimGroupOutcome>
{
    private static readonly ScimProblem Draft = ScimProblem.Forbidden("The directory is a draft. Groups are provisioned once it is turned on.");

    public async ValueTask<ScimGroupOutcome> Handle(GetScimGroup request, CancellationToken cancellationToken)
    {
        if (await IsDraftAsync(request.DirectoryId, cancellationToken)) return new() { Problem = Draft };
        var found = await Visible(request.DirectoryId, all: true).AsNoTracking().SingleOrDefaultAsync(x => x.Group.GroupId == request.GroupId, cancellationToken);
        await ScimRequestAuthentication.RecordUseAsync(db, request.DirectoryId, request.CredentialHash, time.GetUtcNow(), cancellationToken);
        if (found is null) return new() { Problem = ScimProblem.NotFound("group") };
        var members = request.Members ? await MembersAsync(request.DirectoryId, [found.Group.GroupId], cancellationToken) : null;
        return new() { Group = Resource(found, members) };
    }

    public async ValueTask<ScimGroupPage> Handle(ListScimGroups request, CancellationToken cancellationToken)
    {
        if (await IsDraftAsync(request.DirectoryId, cancellationToken)) return new() { Total = 0, StartIndex = request.StartIndex, Groups = [], Problem = Draft };
        // An object-ID handover answers only requests that name its group by externalId or id.
        var query = Visible(request.DirectoryId, all: request.Conditions.Any(x => x.Attribute != ScimGroupFilterAttribute.DisplayName)).AsNoTracking();
        foreach (var condition in request.Conditions)
        {
            var value = condition.Value;
            query = condition.Attribute switch
            {
                ScimGroupFilterAttribute.Id => Guid.TryParse(value, out var id) ? query.Where(x => x.Group.GroupId == id) : query.Where(_ => false),
                ScimGroupFilterAttribute.DisplayName => query.Where(x => x.Group.NameKey == Group.KeyOf(value)),
                _ => query.Where(x => x.Group.SourceKind == GroupSourceKind.Directory ? x.Group.ExternalId == value
                    : x.Handover!.Match == ScimHandoverMatch.ObjectId && x.Handover.ExternalId == ObjectId(value))
            };
        }
        var total = await query.CountAsync(cancellationToken);
        var page = request.Count == 0 || request.StartIndex > total ? []
            : await query.OrderBy(x => x.Group.GroupId).Skip(request.StartIndex - 1).Take(request.Count).ToListAsync(cancellationToken);
        var members = request.Members ? await MembersAsync(request.DirectoryId, [.. page.Select(x => x.Group.GroupId)], cancellationToken) : null;
        await ScimRequestAuthentication.RecordUseAsync(db, request.DirectoryId, request.CredentialHash, time.GetUtcNow(), cancellationToken);
        return new() { Total = total, StartIndex = request.StartIndex, Groups = [.. page.Select(x => Resource(x, members))] };
    }

    public async ValueTask<ScimGroupOutcome> Handle(CreateScimGroup request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var change = await changes.BeginAsync(request, cancellationToken);
        var now = change.Now;
        if (change.Directory.State == ScimDirectoryState.Draft) return new() { Problem = Draft };
        var values = request.Values;
        if (values.Problem() is { } invalid) return new() { Problem = ScimProblem.Invalid(invalid) };
        var directoryId = change.Directory.DirectoryId;
        // An object-ID handover is matched by the externalId the IdP sends; a name handover by the name.
        var objectId = ObjectId(values.ExternalId);
        var offered = await Visible(directoryId, all: true).Where(x => x.Handover != null && (objectId != null && x.Handover.ExternalId == objectId
                || x.Handover.Match == ScimHandoverMatch.Name && x.Group.NameKey == Group.KeyOf(values.DisplayName)))
            .OrderBy(x => x.Handover!.Match).FirstOrDefaultAsync(cancellationToken);
        if (offered is not null && Group.KeyOf(values.DisplayName) != offered.Group.NameKey
            && await NameTakenAsync(values.DisplayName, offered.Group.GroupId, cancellationToken))
            return new() { Problem = NameTaken };
        if (offered is not null)
            return await WriteAsync(request, change, offered, values with { ExternalId = values.ExternalId ?? offered.Handover!.ExternalId }, [], now,
                cancellationToken);
        if (await NameTakenAsync(values.DisplayName, null, cancellationToken))
            return new() { Problem = await RepeatedAsync(directoryId, values, cancellationToken) ? NameTaken with { Cause = null } : NameTaken };
        var group = new Group
        {
            GroupId = Guid.NewGuid(), TenantId = change.Access.TenantId, Name = values.DisplayName, SourceKind = GroupSourceKind.Directory,
            SourceDirectoryId = directoryId, ExternalId = values.ExternalId
        };
        db.Groups.Add(group);
        return await WriteAsync(request, change, new() { Group = group }, values, [], now, cancellationToken, created: true);
    }

    public ValueTask<ScimGroupOutcome> Handle(ReplaceScimGroup request, CancellationToken cancellationToken) =>
        ChangeAsync(request, request.GroupId, (current, members) => (request.Values with
        {
            ExternalId = request.Values.ExternalId ?? current.ExternalId, Members = request.Values.Members ?? members
        }, null), cancellationToken);

    public ValueTask<ScimGroupOutcome> Handle(PatchScimGroup request, CancellationToken cancellationToken) =>
        ChangeAsync(request, request.GroupId, (current, members) => ScimGroupPatching.Apply(current, members, request.Operations), cancellationToken);

    public async ValueTask<ScimGroupOutcome> Handle(DeleteScimGroup request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var change = await changes.BeginAsync(request, cancellationToken);
        var now = change.Now;
        if (change.Directory.State == ScimDirectoryState.Draft) return new() { Problem = Draft };
        var group = await db.Groups.SingleOrDefaultAsync(x => x.GroupId == request.GroupId && !x.IsDeleted && x.SourceKind == GroupSourceKind.Directory
            && x.SourceDirectoryId == change.Directory.DirectoryId, cancellationToken);
        if (group is null) return new() { Problem = ScimProblem.NotFound("group") };
        var source = await changes.SourceAsync(request, change, cancellationToken);
        await removal.RemoveAsync(change.Access, group, source, cancellationToken);
        await ScimRequestProblems.ResolveAsync(db, change.Directory.DirectoryId, ScimResourceKind.Group, group.GroupId, cancellationToken);
        await changes.CompleteAsync(change, cancellationToken);
        return new();
    }

    private async ValueTask<ScimGroupOutcome> ChangeAsync(ScimRequest request, Guid groupId,
        Func<ScimGroupValues, IReadOnlyList<Guid>, (ScimGroupValues? Values, string? Problem)> change, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var begun = await changes.BeginAsync(request, cancellationToken);
        var now = begun.Now;
        if (begun.Directory.State == ScimDirectoryState.Draft) return new() { Problem = Draft };
        var found = await Visible(begun.Directory.DirectoryId, all: true).SingleOrDefaultAsync(x => x.Group.GroupId == groupId, cancellationToken);
        if (found is null) return new() { Problem = ScimProblem.NotFound("group") };
        var members = (await MembersAsync(begun.Directory.DirectoryId, [groupId], cancellationToken))[groupId];
        var current = new ScimGroupValues { DisplayName = found.Group.Name, ExternalId = ExternalId(found), Members = members };
        var (values, problem) = change(current, members);
        if (values is null) return new() { Problem = ScimProblem.Invalid(problem!) };
        if (values.Problem() is { } invalid) return new() { Problem = ScimProblem.Invalid(invalid) };
        if (found.Handover is { Match: ScimHandoverMatch.ObjectId } handover && ObjectId(values.ExternalId) != handover.ExternalId)
            return new() { Problem = ScimProblem.Invalid("externalId must be the object ID of the Entra ID group offered to the directory.",
                ScimProblemCause.ObjectIdMismatch) };
        if (Group.KeyOf(values.DisplayName) != found.Group.NameKey && await NameTakenAsync(values.DisplayName, groupId, cancellationToken))
            return new() { Problem = NameTaken };
        return await WriteAsync(request, begun, found, values, members, now, cancellationToken);
    }

    /// <summary>
    /// Stores <paramref name="values"/> on the group: takes over a group offered to the directory, applies staged users named as new members,
    /// replaces the group's members with the members' actors, audits and announces the change. Members are validated only where they are added;
    /// removing one the group does not have changes nothing.
    /// </summary>
    private async Task<ScimGroupOutcome> WriteAsync(ScimRequest request, ScimChange change, Candidate target, ScimGroupValues values,
        IReadOnlyList<Guid> current, DateTimeOffset now, CancellationToken cancellationToken, bool created = false)
    {
        var directory = change.Directory;
        var group = target.Group;
        var wanted = (values.Members ?? current).Distinct().ToArray();
        var added = wanted.Except(current).ToArray();
        var source = await changes.SourceAsync(request, change, cancellationToken);
        var named = await db.ScimDirectoryUsers.Where(x => x.DirectoryId == directory.DirectoryId && x.DeletedAt == null && added.Contains(x.UserId))
            .ToListAsync(cancellationToken);
        if (named.Count != added.Length) return new() { Problem = ScimProblem.Invalid("A member is not a user of this directory.", ScimProblemCause.UnknownMember) };
        foreach (var user in named.Where(x => x.ActorId is null))
            if (await users.ApplyAsync(change.Access, directory, user, source, cancellationToken) is { } unapplied) return new() { Problem = unapplied };
        var actors = await db.ScimDirectoryUsers.Where(x => x.DirectoryId == directory.DirectoryId && x.DeletedAt == null && wanted.Contains(x.UserId)
            && x.ActorId != null).Select(x => x.ActorId!.Value).ToListAsync(cancellationToken);
        actors.AddRange(named.Where(x => x.ActorId is not null && !actors.Contains(x.ActorId.Value)).Select(x => x.ActorId!.Value));
        var existing = created ? [] : await db.GroupMembers.Where(x => x.GroupId == group.GroupId).ToListAsync(cancellationToken);
        var joining = actors.Except(existing.Select(x => x.ActorId)).ToArray();
        var leaving = existing.Where(x => !actors.Contains(x.ActorId)).ToArray();
        var renamed = group.Name != values.DisplayName;
        var detail = new GroupChangedDetail
        {
            Name = renamed && !created ? new() { From = group.Name, To = values.DisplayName } : null, MembersAdded = joining.Length, MembersRemoved = leaving.Length
        };
        var reference = await ReferenceAsync(directory, cancellationToken);
        List<AuditEntry> entries = [];
        if (target.Handover is { } handover)
        {
            db.ScimGroupHandovers.Remove(handover);
            group.Name = values.DisplayName;
            entries.Add(await GroupSources.SetAsync(db, group, new()
            {
                Kind = GroupSourceKind.Directory, DirectoryId = directory.DirectoryId, ExternalId = values.ExternalId
            }, await db.GroupClaimValues.Where(x => x.GroupId == group.GroupId).ToListAsync(cancellationToken), detail, cancellationToken));
        }
        else if (created)
        {
            entries.Add(AuditActions.GroupCreated.For(Subject(group)).With(AuditReferenceRole.Directory, reference));
            entries.Add(AuditActions.GroupChanged.For(Subject(group), detail with
            {
                Source = new() { From = AuditNames.Of(GroupSourceKind.Manual), To = AuditNames.Of(GroupSourceKind.Directory) }
            }).With(AuditReferenceRole.Directory, reference));
        }
        else
        {
            // The externalId identifies the group to the directory; changing it alone has no access effect and is not audited.
            if (renamed || group.ExternalId != values.ExternalId || joining.Length + leaving.Length > 0) group.Revision = checked(group.Revision + 1);
            (group.Name, group.ExternalId) = (values.DisplayName, values.ExternalId);
            if (renamed || joining.Length + leaving.Length > 0)
                entries.Add(AuditActions.GroupChanged.For(Subject(group), detail).With(AuditReferenceRole.Directory, reference));
        }
        if (entries.Count > 0)
        {
            db.GroupMembers.RemoveRange(leaving);
            db.GroupMembers.AddRange(joining.Select(actor => new GroupMember { TenantId = group.TenantId, GroupId = group.GroupId, ActorId = actor }));
            var access = change.Access;
            await revisions.AdvanceAsync(access, source, ChangeKind.GroupAccess, group.GroupId, entries);
            GroupAdministration.AnnounceMembers(db, access, joining.Concat(leaving.Select(x => x.ActorId)));
        }
        await ScimRequestProblems.ResolveAsync(db, directory.DirectoryId, ScimResourceKind.Group, group.GroupId, cancellationToken);
        if (request is CreateScimGroup) await ScimRequestProblems.ResolveCreatedAsync(db, directory.DirectoryId, ScimResourceKind.Group, values.DisplayName, cancellationToken);
        await changes.CompleteAsync(change, cancellationToken);
        return new() { Group = new() { GroupId = group.GroupId, DisplayName = group.Name, ExternalId = group.ExternalId, Members = wanted } };
    }

    private static readonly ScimProblem NameTaken = ScimProblem.Uniqueness("Another group of the workspace has this displayName.", ScimProblemCause.GroupNameTaken);

    private Task<bool> NameTakenAsync(string name, Guid? except, CancellationToken cancellationToken) =>
        db.Groups.AnyAsync(x => !x.IsDeleted && x.NameKey == Group.KeyOf(name) && x.GroupId != except, cancellationToken);

    /// <summary>
    /// Whether a create whose name is taken is the create repeated after its response was lost: the name belongs to the directory's
    /// group with the same externalId. It gets the same <c>409</c>, without a cause.
    /// </summary>
    private Task<bool> RepeatedAsync(Guid directoryId, ScimGroupValues values, CancellationToken cancellationToken) =>
        values.ExternalId is null ? Task.FromResult(false) : db.Groups.AnyAsync(x => !x.IsDeleted && x.NameKey == Group.KeyOf(values.DisplayName)
            && x.SourceDirectoryId == directoryId && x.ExternalId == values.ExternalId, cancellationToken);

    private Task<bool> IsDraftAsync(Guid directoryId, CancellationToken cancellationToken) =>
        db.ScimDirectories.AnyAsync(x => x.DirectoryId == directoryId && x.State == ScimDirectoryState.Draft, cancellationToken);

    /// <summary>A group the directory may see.</summary>
    private sealed record Candidate
    {
        public required Group Group { get; init; }
        public ScimGroupHandover? Handover { get; init; }
    }

    /// <summary>
    /// The directory's live groups and the groups offered to it; <paramref name="all"/> includes object-ID handovers, which only a request
    /// naming the group's externalId or id may see.
    /// </summary>
    private IQueryable<Candidate> Visible(Guid directoryId, bool all) =>
        from offered in db.Groups
        join row in db.ScimGroupHandovers.Where(x => x.DirectoryId == directoryId) on offered.GroupId equals row.GroupId into rows
        from handover in rows.DefaultIfEmpty()
        where !offered.IsDeleted && (offered.SourceKind == GroupSourceKind.Directory && offered.SourceDirectoryId == directoryId
            || handover != null && (all || handover.Match == ScimHandoverMatch.Name))
        select new Candidate { Group = offered, Handover = handover };

    /// <summary>The members of each group that are live users of the directory, by directory user ID.</summary>
    private async Task<Dictionary<Guid, IReadOnlyList<Guid>>> MembersAsync(Guid directoryId, IReadOnlyCollection<Guid> groups,
        CancellationToken cancellationToken)
    {
        var rows = await (from member in db.GroupMembers
                          join user in db.ScimDirectoryUsers on member.ActorId equals user.ActorId
                          where groups.Contains(member.GroupId) && user.DirectoryId == directoryId && user.DeletedAt == null
                          orderby user.UserId
                          select new { member.GroupId, user.UserId }).ToListAsync(cancellationToken);
        return groups.ToDictionary(x => x, x => (IReadOnlyList<Guid>)[.. rows.Where(row => row.GroupId == x).Select(row => row.UserId)]);
    }

    private static ScimGroupResource Resource(Candidate found, Dictionary<Guid, IReadOnlyList<Guid>>? members) => new()
    {
        GroupId = found.Group.GroupId, DisplayName = found.Group.Name, ExternalId = ExternalId(found), Members = members?[found.Group.GroupId] ?? []
    };

    // A directory group's externalId, or the object ID an object-ID handover expects.
    private static string? ExternalId(Candidate found) => found.Handover is { } handover ? handover.ExternalId : found.Group.ExternalId;

    // An Entra ID object ID in the form handovers store it; null for any other value.
    private static string? ObjectId(string? value) => Guid.TryParse(value, out var id) ? id.ToString("D") : null;

    private static AuditRef Subject(Group group) => AuditRef.Group(group.GroupId, group.Name);

    private async Task<AuditRef> ReferenceAsync(ScimDirectory directory, CancellationToken cancellationToken) =>
        ScimDirectoryHandlers.Subject(directory, await db.SignInConnections.Where(x => x.ConnectionId == directory.ConnectionId).Select(x => x.Name)
            .SingleAsync(cancellationToken));
}
