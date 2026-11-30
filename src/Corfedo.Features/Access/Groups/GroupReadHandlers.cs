using System.Data;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Paging;
using Corfedo.Features.Access.Members;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Features.Access.Groups;

/// <summary>
/// Group reads. Lists page in directory order (lowercased name, then ID) with keyset scans over the name indexes; a group's members
/// include suspended ones, with unnamed members last.
/// </summary>
public sealed class GroupReadHandlers(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller)
    : IOperationHandler<ListGroupsRequest, ListGroupsResponse>, IOperationHandler<GetGroupRequest, GetGroupResponse>,
        IOperationHandler<ListGroupMembersRequest, ListGroupMembersResponse>
{
    public async ValueTask<ListGroupsResponse> Handle(ListGroupsRequest request, CancellationToken cancellationToken)
    {
        var query = request.Query?.Trim() ?? "";
        var after = KeysetPosition<Guid>.Read(request.Cursor, "groups", query);
        var sql = $"""
            SELECT g."GroupId", g."Name", g."Description", g."Revision", g."SourceKind", g."SourceConnectionId", c."Name" AS "SourceConnectionName",
                g."SourceDirectoryId", d."Preset" AS "SourceDirectoryPreset", d."ConnectionId" AS "SourceDirectoryConnectionId", dc."Name" AS "SourceDirectoryName",
                lower(g."Name") COLLATE "C" AS "Key",
                (SELECT count(*)::int FROM identity.group_members m WHERE m."TenantId" = g."TenantId" AND m."GroupId" = g."GroupId") AS "MemberCount",
                (SELECT count(DISTINCT r."RepositoryId")::int FROM identity.repository_group_grants r
                    WHERE r."TenantId" = g."TenantId" AND r."GroupId" = g."GroupId") AS "RepositoryCount"
            FROM identity.groups g LEFT JOIN identity.sign_in_connections c ON c."ConnectionId" = g."SourceConnectionId"
                LEFT JOIN identity.scim_directories d ON d."DirectoryId" = g."SourceDirectoryId"
                LEFT JOIN identity.sign_in_connections dc ON dc."ConnectionId" = d."ConnectionId"
            WHERE g."TenantId" = @tenant AND NOT g."IsDeleted"
            {(after is null ? "" : """AND (lower(g."Name") COLLATE "C", g."GroupId") > (@afterKey COLLATE "C", @afterId)""")}
            {(query.Length == 0 ? "" : """AND lower(g."Name") COLLATE "C" LIKE lower(@pattern) COLLATE "C" """)}
            ORDER BY lower(g."Name") COLLATE "C", g."GroupId" LIMIT @take
            """;
        var rows = await db.Database.SqlQueryRaw<GroupRow>(sql, Parameters(request.Limit, query, after)).ToListAsync(cancellationToken);
        var shown = rows.Take(request.Limit).ToArray();
        var ids = shown.Select(x => x.GroupId).ToArray();
        var roles = (await db.GroupGrants.AsNoTracking().Where(x => ids.Contains(x.GroupId)).Select(x => new { x.GroupId, x.Role }).ToListAsync(cancellationToken))
            .ToLookup(x => x.GroupId, x => (AccessTenantRole)x.Role);
        return new()
        {
            Groups = shown.Select(x => new GroupSummary { GroupId = x.GroupId, Name = x.Name, Description = x.Description, MemberCount = x.MemberCount,
                Revision = x.Revision, TenantRoles = roles[x.GroupId].Order().ToArray(), RepositoryCount = x.RepositoryCount,
                Source = (AccessGroupSource)x.SourceKind, SourceConnectionId = x.SourceConnectionId, SourceConnectionName = x.SourceConnectionName,
                SourceDirectory = x.SourceDirectoryId is { } directory
                    ? new()
                    {
                        DirectoryId = directory, ConnectionId = x.SourceDirectoryConnectionId!.Value, ConnectionName = x.SourceDirectoryName!,
                        Preset = (AccessSignInTemplate)x.SourceDirectoryPreset!.Value
                    } : null })
                .ToArray(),
            NextCursor = rows.Count > request.Limit ? new KeysetPosition<Guid> { Key = shown[^1].Key, Id = shown[^1].GroupId }.Write("groups", query) : null
        };
    }

    public async ValueTask<GetGroupResponse> Handle(GetGroupRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var group = await db.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.GroupId == request.GroupId, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The group does not exist.");
        var members = await db.GroupMembers.CountAsync(x => x.GroupId == group.GroupId, cancellationToken);
        var bindings = await GroupAdministration.BindingsAsync(db, group.GroupId, cancellationToken);
        var repositoryIds = bindings.Repositories.Select(x => x.Id).ToArray();
        var repositories = await authorization.Repositories(RepositoryPermissions.MetadataRead).Where(x => repositoryIds.Contains(x.RepositoryId))
            .Select(x => new { x.RepositoryId, x.Name }).ToDictionaryAsync(x => x.RepositoryId, x => x.Name, cancellationToken);
        var accessRevision = await db.TenantAccessStates.AsNoTracking().Select(x => x.Revision).SingleAsync(cancellationToken);
        var connectionName = group.SourceConnectionId is { } connection
            ? await db.SignInConnections.AsNoTracking().Where(x => x.ConnectionId == connection).Select(x => x.Name).SingleAsync(cancellationToken) : null;
        var claimValues = await db.GroupClaimValues.AsNoTracking().Where(x => x.GroupId == group.GroupId).Select(x => x.ClaimValue).ToListAsync(cancellationToken);
        var directories = from directory in db.ScimDirectories.AsNoTracking()
                          join linked in db.SignInConnections.AsNoTracking() on directory.ConnectionId equals linked.ConnectionId
                          select new { directory.DirectoryId, Directory = new ManagingDirectory
                              {
                                  DirectoryId = directory.DirectoryId, ConnectionId = linked.ConnectionId, ConnectionName = linked.Name,
                                  Preset = (AccessSignInTemplate)directory.Preset
                              } };
        var sourceDirectory = group.SourceDirectoryId is { } managing
            ? await directories.Where(x => x.DirectoryId == managing).Select(x => x.Directory).SingleAsync(cancellationToken) : null;
        var groupId = group.GroupId;
        var handover = await (from offered in db.ScimGroupHandovers.AsNoTracking()
                              join directory in directories on offered.DirectoryId equals directory.DirectoryId
                              where offered.GroupId == groupId
                              select new GroupHandover { Directory = directory.Directory, Match = (AccessScimHandoverMatch)offered.Match, CreatedAt = offered.CreatedAt })
            .SingleOrDefaultAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var visibleRepositories = bindings.Repositories.Where(x => repositories.ContainsKey(x.Id))
            .Select(x => new GroupRepositoryBinding { RepositoryId = x.Id, Name = repositories[x.Id], Role = (AccessRepositoryRole)x.Role })
            .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.RepositoryId).ToArray();
        return new()
        {
            Group = new() { GroupId = group.GroupId, Name = group.Name, Description = group.Description, MemberCount = members, Revision = group.Revision,
                TenantRoles = bindings.TenantRoles.Select(x => (AccessTenantRole)x).ToArray(),
                RepositoryCount = bindings.Repositories.Select(x => x.Id).Distinct().Count(), Source = (AccessGroupSource)group.SourceKind,
                SourceConnectionId = group.SourceConnectionId, SourceConnectionName = connectionName, SourceDirectory = sourceDirectory },
            TenantRoles = bindings.TenantRoles.Select(x => (AccessTenantRole)x).ToArray(),
            RepositoryBindings = visibleRepositories, HiddenRepositoryBindingCount = bindings.Repositories.Count - visibleRepositories.Length,
            AccessRevision = accessRevision, ClaimValues = claimValues.Order(StringComparer.Ordinal).ToArray(), Handover = handover
        };
    }

    public async ValueTask<ListGroupMembersResponse> Handle(ListGroupMembersRequest request, CancellationToken cancellationToken)
    {
        // One snapshot for the page and its members' statuses.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        if (!await db.Groups.AnyAsync(x => x.GroupId == request.GroupId, cancellationToken))
            throw new OperationFailure(FailureCode.NotFound, "The group does not exist.");
        var query = request.Query?.Trim() ?? "";
        // Queries have no control characters, so the scope is unambiguous.
        var scope = request.GroupId.ToString("D") + ":" + query;
        var after = KeysetPosition<Guid>.Read(request.Cursor, "group-members", scope);
        const string Members = """
            SELECT a."Kind", m."ActorId", m."DisplayName" AS "Name" FROM identity.group_members gm
                JOIN identity.memberships m ON m."TenantId" = gm."TenantId" AND m."ActorId" = gm."ActorId"
                JOIN identity.actors a ON a."ActorId" = m."ActorId"
                WHERE gm."TenantId" = @tenant AND gm."GroupId" = @group
            """;
        var branches = new List<string>(2);
        if (after is null || after.Key is not null)
            branches.Add($"""
                SELECT x.* FROM ({Members} AND m."DisplayName" IS NOT NULL) x WHERE true
                {(after is null ? "" : """AND (lower(x."Name") COLLATE "C", x."ActorId") > (@afterKey COLLATE "C", @afterId)""")}
                {(query.Length == 0 ? "" : """AND lower(x."Name") COLLATE "C" LIKE lower(@pattern) COLLATE "C" """)}
                ORDER BY lower(x."Name") COLLATE "C", x."ActorId" LIMIT @take
                """);
        if (query.Length == 0)
            branches.Add($"""
                {Members} AND m."DisplayName" IS NULL{(after is { Key: null } ? """ AND m."ActorId" > @afterId""" : "")} ORDER BY m."ActorId" LIMIT @take
                """);
        var sql = "SELECT d.\"Kind\", d.\"ActorId\", d.\"Name\", lower(d.\"Name\") COLLATE \"C\" AS \"Key\" FROM ("
            + string.Join(" UNION ALL ", branches.Select(x => "(" + x + ")"))
            + ") d ORDER BY lower(d.\"Name\") COLLATE \"C\" NULLS LAST, d.\"ActorId\" LIMIT @take";
        var parameters = Parameters(request.Limit, query, after).Append(new NpgsqlParameter("group", request.GroupId)).ToArray();
        var rows = await db.Database.SqlQueryRaw<MemberRow>(sql, parameters).ToListAsync(cancellationToken);
        var shown = rows.Take(request.Limit).ToArray();
        var ids = shown.Select(x => x.ActorId).ToArray();
        var statuses = await MemberStatuses.OfAsync(db, db.Memberships.IgnoreQueryFilters([CorfedoQueryFilters.SoftDeletion]).AsNoTracking()
            .Where(x => ids.Contains(x.ActorId)), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new()
        {
            Members = shown.Select(x => new GroupMemberEntry { ActorId = x.ActorId, Name = x.Name, Status = statuses[x.ActorId],
                Kind = x.Kind == (int)ActorKind.ServiceAccount ? DirectoryEntryKind.ServiceAccount : DirectoryEntryKind.User }).ToArray(),
            NextCursor = rows.Count > request.Limit ? new KeysetPosition<Guid> { Key = shown[^1].Key, Id = shown[^1].ActorId }.Write("group-members", scope) : null
        };
    }

    private object[] Parameters(int limit, string query, KeysetPosition<Guid>? after) =>
    [
        new NpgsqlParameter("tenant", caller.TenantId), new NpgsqlParameter("take", limit + 1), new NpgsqlParameter("pattern", LikePattern.Containing(query)),
        new NpgsqlParameter("afterKey", (object?)after?.Key ?? DBNull.Value), new NpgsqlParameter("afterId", after?.Id ?? Guid.Empty)
    ];

    private sealed class GroupRow
    {
        public Guid GroupId { get; init; }
        public string Name { get; init; } = "";
        public string? Description { get; init; }
        public long Revision { get; init; }
        public int SourceKind { get; init; }
        public Guid? SourceConnectionId { get; init; }
        public string? SourceConnectionName { get; init; }
        public Guid? SourceDirectoryId { get; init; }
        public int? SourceDirectoryPreset { get; init; }
        public Guid? SourceDirectoryConnectionId { get; init; }
        public string? SourceDirectoryName { get; init; }
        public string Key { get; init; } = "";
        public int MemberCount { get; init; }
        public int RepositoryCount { get; init; }
    }

    private sealed class MemberRow
    {
        public int Kind { get; init; }
        public Guid ActorId { get; init; }
        public string? Name { get; init; }
        public string? Key { get; init; }
    }
}
