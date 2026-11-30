using System.Data;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Paging;
using Corfedo.Runtime.Execution;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Members;

/// <summary>
/// Member reads: the searchable member list, one member with its tenant roles, and a member's repository access. Email comes only from
/// identities under the working configuration of this workspace's connections, so an actor shared with another workspace shows nothing
/// from that workspace's issuers.
/// </summary>
public sealed class MemberReadHandlers(CorfedoDbContext db, IApplicationAccess authorization, OperationAccess access)
    : IOperationHandler<ListMembersRequest, ListMembersResponse>, IOperationHandler<GetMemberRequest, GetMemberResponse>,
        IOperationHandler<ListMemberRepositoryAccessRequest, ListMemberRepositoryAccessResponse>
{
    // Tenant roles that confer repository permissions on every repository.
    private static readonly TenantRole[] RepositoryTenantRoles = [TenantRole.RepositoryAdministrator, TenantRole.RepositoryReader, TenantRole.SecurityManager];

    public async ValueTask<ListMembersResponse> Handle(ListMembersRequest request, CancellationToken cancellationToken)
    {
        var query = request.Query?.Trim() ?? "";
        // Queries have no control characters, so the scope is unambiguous.
        var scope = string.Join(':', query, request.Role?.ToString() ?? "", request.Status?.ToString() ?? "", request.Kind?.ToString() ?? "",
            request.GroupId?.ToString("D") ?? "", request.Removed ? "removed" : "");
        var after = KeysetPosition<Guid>.Read(request.Cursor, "members", scope);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var members = Filtered(request, query);
        var take = request.Limit + 1;
        var rows = new List<(TenantMembership Member, string? Key)>(take);
        if (after is null || after.Key is not null)
        {
            var named = members.Where(x => x.DisplayName != null).Select(x => new { Member = x, Key = EF.Functions.Collate(x.DisplayName!.ToLower(), "C") });
            if (after is not null) named = named.Where(x => string.Compare(x.Key, after.Key) > 0 || x.Key == after.Key && x.Member.ActorId.CompareTo(after.Id) > 0);
            rows.AddRange((await named.OrderBy(x => x.Key).ThenBy(x => x.Member.ActorId).Take(take).ToListAsync(cancellationToken))
                .Select(x => (x.Member, (string?)x.Key)));
        }
        if (rows.Count < take)
        {
            var unnamed = members.Where(x => x.DisplayName == null);
            if (after is { Key: null }) unnamed = unnamed.Where(x => x.ActorId.CompareTo(after.Id) > 0);
            rows.AddRange((await unnamed.OrderBy(x => x.ActorId).Take(take - rows.Count).ToListAsync(cancellationToken)).Select(x => (x, (string?)null)));
        }
        var page = rows.Take(request.Limit).ToArray();
        var summaries = await SummariesAsync(page.Select(x => x.Member).ToArray(), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new()
        {
            Members = summaries, AccessRevision = access.Tenant.TenantAccessRevision,
            NextCursor = rows.Count > request.Limit ? new KeysetPosition<Guid> { Key = page[^1].Key, Id = page[^1].Member.ActorId }.Write("members", scope) : null
        };
    }

    public async ValueTask<GetMemberResponse> Handle(GetMemberRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var member = await db.Memberships.AsNoTracking().SingleOrDefaultAsync(x => x.ActorId == request.ActorId, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The tenant member does not exist.");
        var summary = (await SummariesAsync([member], cancellationToken))[0];
        var direct = await db.ActorGrants.AsNoTracking().Where(x => x.ActorId == member.ActorId).Select(x => x.Role).ToListAsync(cancellationToken);
        var throughGroups = await (from grant in db.GroupGrants.AsNoTracking()
            join groupMember in db.GroupMembers.AsNoTracking() on grant.GroupId equals groupMember.GroupId
            where groupMember.ActorId == member.ActorId
            select new { grant.Role, groupMember.GroupId, groupMember.Group.Name }).ToListAsync(cancellationToken);
        var revision = await db.TenantAccessStates.AsNoTracking().Select(x => x.Revision).SingleAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new()
        {
            Member = summary,
            TenantRoles = direct.Order().Select(role => new MemberTenantRole { Role = (AccessTenantRole)role })
                .Concat(throughGroups.OrderBy(x => x.Role).ThenBy(x => x.Name.ToLowerInvariant(), StringComparer.Ordinal).ThenBy(x => x.GroupId)
                    .Select(x => new MemberTenantRole { Role = (AccessTenantRole)x.Role, Group = new() { GroupId = x.GroupId, Name = x.Name } }))
                .ToArray(),
            AccessRevision = revision
        };
    }

    public async ValueTask<ListMemberRepositoryAccessResponse> Handle(ListMemberRepositoryAccessRequest request, CancellationToken cancellationToken)
    {
        var query = request.Query?.Trim() ?? "";
        var scope = request.ActorId.ToString("D") + ":" + query;
        var after = KeysetPosition<long>.ReadKeyed(request.Cursor, "member-repositories", scope);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var member = await (from membership in db.Memberships.AsNoTracking()
            where membership.ActorId == request.ActorId
            join actor in db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking() on membership.ActorId equals actor.ActorId
            select new { membership.Role, actor.Kind })
            .SingleOrDefaultAsync(cancellationToken) ?? throw new OperationFailure(FailureCode.NotFound, "The tenant member does not exist.");
        var user = member.Kind == ActorKind.User;
        var baseRole = await db.Tenants.AsNoTracking().Select(x => x.BaseRepositoryRole).SingleAsync(cancellationToken);
        var groups = db.GroupMembers.AsNoTracking().Where(x => x.ActorId == request.ActorId).Select(x => x.GroupId);

        var everywhere = new List<RepositoryAccessSource>();
        if (user && member.Role == MembershipRole.Administrator)
            everywhere.Add(new() { Kind = RepositoryAccessSourceKind.Administrator, RepositoryRole = AccessRepositoryRole.Admin });
        if (user && baseRole == BaseRepositoryRole.Reader)
            everywhere.Add(new() { Kind = RepositoryAccessSourceKind.BaseRole, RepositoryRole = AccessRepositoryRole.Reader });
        everywhere.AddRange((await db.ActorGrants.AsNoTracking().Where(x => x.ActorId == request.ActorId && RepositoryTenantRoles.Contains(x.Role))
                .Select(x => x.Role).OrderBy(x => x).ToListAsync(cancellationToken))
            .Select(role => new RepositoryAccessSource { Kind = RepositoryAccessSourceKind.TenantRole, TenantRole = (AccessTenantRole)role }));
        everywhere.AddRange((await (from grant in db.GroupGrants.AsNoTracking()
                where groups.Contains(grant.GroupId) && RepositoryTenantRoles.Contains(grant.Role)
                join @group in db.Groups.AsNoTracking() on grant.GroupId equals @group.GroupId
                select new { @group.GroupId, @group.Name, grant.Role }).ToListAsync(cancellationToken))
            .OrderBy(x => x.Name.ToLowerInvariant(), StringComparer.Ordinal).ThenBy(x => x.GroupId).ThenBy(x => x.Role)
            .Select(x => new RepositoryAccessSource { Kind = RepositoryAccessSourceKind.GroupTenantRole, TenantRole = (AccessTenantRole)x.Role,
                Group = new() { Kind = RepositoryBindingSubjectKind.Group, Id = x.GroupId, Name = x.Name } }));

        var granted = db.RepositoryActorGrants.AsNoTracking().Where(x => x.ActorId == request.ActorId).Select(x => x.RepositoryId)
            .Union(db.RepositoryGroupGrants.AsNoTracking().Where(x => groups.Contains(x.GroupId)).Select(x => x.RepositoryId));
        var readable = authorization.Repositories(RepositoryPermissions.AdministrationRead).Where(x => granted.Contains(x.RepositoryId));
        var hidden = await granted.CountAsync(cancellationToken) - await readable.CountAsync(cancellationToken);
        var listed = readable.Select(x => new { x.RepositoryId, x.Name, Key = EF.Functions.Collate(x.Name.ToLower(), "C") });
        if (query.Length > 0) listed = listed.Where(x => EF.Functions.Like(x.Key, LikePattern.Containing(query.ToLowerInvariant())));
        if (after is not null)
            listed = listed.Where(x => string.Compare(x.Key, after.Key) > 0 || x.Key == after.Key && x.RepositoryId > after.Id);
        var rows = await listed.OrderBy(x => x.Key).ThenBy(x => x.RepositoryId).Take(request.Limit + 1).ToListAsync(cancellationToken);
        var page = rows.Take(request.Limit).ToArray();
        var ids = page.Select(x => x.RepositoryId).ToArray();
        var direct = (await db.RepositoryActorGrants.AsNoTracking().Where(x => x.ActorId == request.ActorId && ids.Contains(x.RepositoryId))
            .Select(x => new { x.RepositoryId, x.Role }).ToListAsync(cancellationToken)).ToLookup(x => x.RepositoryId, x => x.Role);
        var throughGroups = (await (from grant in db.RepositoryGroupGrants.AsNoTracking()
                where groups.Contains(grant.GroupId) && ids.Contains(grant.RepositoryId)
                join @group in db.Groups.AsNoTracking() on grant.GroupId equals @group.GroupId
                select new { grant.RepositoryId, @group.GroupId, @group.Name, grant.Role }).ToListAsync(cancellationToken))
            .ToLookup(x => x.RepositoryId);
        var status = (await MemberStatuses.OfAsync(db, db.Memberships.AsNoTracking().Where(x => x.ActorId == request.ActorId), cancellationToken))
            [request.ActorId];
        var revision = await db.TenantAccessStates.AsNoTracking().Select(x => x.Revision).SingleAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new()
        {
            Status = status,
            Everywhere = everywhere,
            Repositories = page.Select(x => new MemberRepositoryAccess
            {
                RepositoryId = x.RepositoryId, Name = x.Name,
                Sources = direct[x.RepositoryId].Order()
                    .Select(role => new RepositoryAccessSource { Kind = RepositoryAccessSourceKind.Direct, RepositoryRole = (AccessRepositoryRole)role })
                    .Concat(throughGroups[x.RepositoryId].OrderBy(g => g.Name.ToLowerInvariant(), StringComparer.Ordinal).ThenBy(g => g.GroupId)
                        .ThenBy(g => g.Role)
                        .Select(g => new RepositoryAccessSource { Kind = RepositoryAccessSourceKind.Group, RepositoryRole = (AccessRepositoryRole)g.Role,
                            Group = new() { Kind = RepositoryBindingSubjectKind.Group, Id = g.GroupId, Name = g.Name } }))
                    .ToArray()
            }).ToArray(),
            HiddenRepositoryCount = hidden,
            NextCursor = rows.Count > request.Limit
                ? new KeysetPosition<long> { Key = page[^1].Key, Id = page[^1].RepositoryId }.Write("member-repositories", scope) : null,
            AccessRevision = revision
        };
    }

    private IQueryable<TenantMembership> Filtered(ListMembersRequest request, string query)
    {
        var members = request.Removed
            ? db.Memberships.IgnoreQueryFilters([CorfedoQueryFilters.SoftDeletion]).AsNoTracking().Where(x => x.RemovedAt != null && x.State == MembershipState.Suspended)
            : db.Memberships.AsNoTracking();
        if (request.Role is { } role)
            members = members.Where(x => x.Role == (role == AccessMemberRole.Administrator ? MembershipRole.Administrator : MembershipRole.Member));
        if (request.Status is { } status) members = MemberStatuses.Where(db, members, status);
        if (request.Kind is { } kind)
        {
            var actorKind = kind == AccessMemberKind.ServiceAccount ? ActorKind.ServiceAccount : ActorKind.User;
            var actors = db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]);
            members = members.Where(x => actors.Any(a => a.ActorId == x.ActorId && a.Kind == actorKind));
        }
        if (request.GroupId is { } groupId) members = members.Where(x => db.GroupMembers.Any(g => g.GroupId == groupId && g.ActorId == x.ActorId));
        if (query.Length > 0)
        {
            var pattern = LikePattern.Containing(query.ToLowerInvariant());
            var working = WorkingRevisions();
            var identities = db.ExternalIdentities.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]);
            members = members.Where(x => x.DisplayName != null && EF.Functions.Like(x.DisplayName.ToLower(), pattern)
                || identities.Any(i => i.ActorId == x.ActorId && i.Email != null
                    && EF.Functions.Like(i.Email.ToLower(), pattern) && working.Any(r => r.Issuer == i.Issuer && r.SubjectMapping == i.SubjectMapping)));
        }
        return members;
    }

    // Only working configurations: a draft could name another workspace's issuer without ever signing anyone in through it.
    private IQueryable<SignInConnectionRevision> WorkingRevisions() =>
        from connection in db.SignInConnections.AsNoTracking()
        where connection.WorkingRevision != null
        join revision in db.SignInConnectionRevisions.AsNoTracking()
            on new { connection.ConnectionId, Revision = connection.WorkingRevision!.Value } equals new { revision.ConnectionId, revision.Revision }
        select revision;

    private async Task<MemberSummary[]> SummariesAsync(IReadOnlyList<TenantMembership> page, CancellationToken cancellationToken)
    {
        var actorIds = page.Select(x => x.ActorId).ToArray();
        var actors = await db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking().Where(x => actorIds.Contains(x.ActorId))
            .ToDictionaryAsync(x => x.ActorId, cancellationToken);
        var connections = await (from connection in db.SignInConnections.AsNoTracking()
            where connection.WorkingRevision != null
            join revision in db.SignInConnectionRevisions.AsNoTracking()
                on new { connection.ConnectionId, Revision = connection.WorkingRevision!.Value } equals new { revision.ConnectionId, revision.Revision }
            select new { connection.ConnectionId, connection.Name, revision.Issuer, revision.SubjectMapping }).ToDictionaryAsync(x => x.ConnectionId, cancellationToken);
        var identities = (await db.ExternalIdentities.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking()
            .Where(x => actorIds.Contains(x.ActorId) && x.Email != null).OrderBy(x => x.Issuer).ThenBy(x => x.Subject)
            .Select(x => new { x.ActorId, x.Issuer, x.SubjectMapping, x.Email }).ToListAsync(cancellationToken))
            .Where(x => connections.Values.Any(c => c.Issuer == x.Issuer && c.SubjectMapping == x.SubjectMapping)).ToLookup(x => x.ActorId);
        var groups = (await (from member in db.GroupMembers.AsNoTracking()
            where actorIds.Contains(member.ActorId)
            orderby member.Group.Name
            select new { member.ActorId, member.GroupId, member.Group.Name, member.Group.SourceKind }).ToListAsync(cancellationToken)).ToLookup(x => x.ActorId);
        var directoryIds = page.Where(x => x.SourceDirectoryId != null).Select(x => x.SourceDirectoryId!.Value).Distinct().ToArray();
        var directories = directoryIds.Length == 0 ? [] : await (from directory in db.ScimDirectories.AsNoTracking()
            join connection in db.SignInConnections.AsNoTracking()
                on directory.ConnectionId equals connection.ConnectionId
            where directoryIds.Contains(directory.DirectoryId)
            select new ManagingDirectory
            {
                DirectoryId = directory.DirectoryId, ConnectionId = connection.ConnectionId, ConnectionName = connection.Name, Preset = (AccessSignInTemplate)directory.Preset
            })
            .ToDictionaryAsync(x => x.DirectoryId, cancellationToken);
        // Removed members of the removed listing too: their status has only the local and account conditions.
        var statuses = await MemberStatuses.OfAsync(db, db.Memberships.IgnoreQueryFilters([CorfedoQueryFilters.SoftDeletion]).AsNoTracking()
            .Where(x => actorIds.Contains(x.ActorId)), cancellationToken);
        return page.Select(member =>
        {
            var actor = actors[member.ActorId];
            var last = member.LastSignInConnectionId is { } id ? connections.GetValueOrDefault(id) : null;
            var mine = identities[member.ActorId];
            var email = (last is null ? null : mine.FirstOrDefault(x => x.Issuer == last.Issuer && x.SubjectMapping == last.SubjectMapping)) ?? mine.FirstOrDefault();
            return new MemberSummary
            {
                ActorId = member.ActorId,
                DisplayName = member.DisplayName ?? "Unnamed account",
                IsServiceAccount = actor.Kind == ActorKind.ServiceAccount, Status = statuses[member.ActorId],
                Role = member.Role == MembershipRole.Administrator ? AccessMemberRole.Administrator : AccessMemberRole.Member,
                PersonalApiKeys = (PersonalApiKeyOverride)member.PersonalApiKeys,
                Email = email?.Email, SignInConnectionName = last?.Name, LastSignInAt = member.LastSignInAt,
                Groups = groups[member.ActorId].Select(x => new MemberGroup { GroupId = x.GroupId, Name = x.Name, Source = (AccessGroupSource)x.SourceKind }).ToArray(),
                RemovedAt = member.RemovedAt,
                ManagingDirectory = member.SourceDirectoryId is { } managing ? directories.GetValueOrDefault(managing) : null
            };
        }).ToArray();
    }
}
