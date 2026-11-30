using System.Globalization;
using System.Text;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Paging;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Features.Access.WorkspaceDirectory;

/// <summary>
/// Directory search over stored member names and live group names. Each branch is a keyset scan in (lowercased name, ID) order over its
/// name index, limited to one more than the page; the outer query merges them. Unnamed members follow every named entry and match only
/// an empty query.
/// </summary>
public sealed class SearchDirectoryHandler(CorfedoDbContext db, ICurrentActor caller) : IOperationHandler<SearchDirectoryRequest, SearchDirectoryResponse>
{
    private const string Listing = "directory";

    public async ValueTask<SearchDirectoryResponse> Handle(SearchDirectoryRequest request, CancellationToken cancellationToken)
    {
        var query = request.Query?.Trim() ?? "";
        // Queries have no control characters, so the scope is unambiguous.
        var scope = ((int)request.Kinds).ToString(CultureInfo.InvariantCulture) + ":" + query;
        var after = KeysetPosition<Guid>.Read(request.Cursor, Listing, scope);
        var actorKinds = new List<int>(2);
        if (request.Kinds.HasFlag(DirectoryKinds.Users)) actorKinds.Add((int)ActorKind.User);
        if (request.Kinds.HasFlag(DirectoryKinds.ServiceAccounts)) actorKinds.Add((int)ActorKind.ServiceAccount);
        var parameters = new List<NpgsqlParameter>
        {
            new("tenant", caller.TenantId), new("take", request.Limit + 1), new("actorKinds", actorKinds.ToArray()),
            new("pattern", LikePattern.Containing(query)),
            new("afterKey", (object?)after?.Key ?? DBNull.Value), new("afterId", after?.Id ?? Guid.Empty)
        };
        var branches = new List<string>(3);
        // Named entries come first: a cursor in the unnamed tail skips them.
        if (after is null || after.Key is not null)
        {
            var named = after is null ? "" : """ AND (lower(x."Name") COLLATE "C", x."Id") > (@afterKey COLLATE "C", @afterId)""";
            var match = query.Length == 0 ? "" : """ AND lower(x."Name") COLLATE "C" LIKE lower(@pattern) COLLATE "C" """;
            if (actorKinds.Count > 0)
                branches.Add($"""
                    SELECT x.* FROM (SELECT a."Kind", m."ActorId" AS "Id", m."DisplayName" AS "Name" FROM identity.memberships m
                        JOIN identity.actors a ON a."ActorId" = m."ActorId"
                        WHERE m."TenantId" = @tenant AND m."State" = 0 AND m."RemovedAt" IS NULL AND a."Kind" = ANY(@actorKinds) AND m."DisplayName" IS NOT NULL) x
                    WHERE true{named}{match} ORDER BY lower(x."Name") COLLATE "C", x."Id" LIMIT @take
                    """);
            if (request.Kinds.HasFlag(DirectoryKinds.Groups))
                branches.Add($"""
                    SELECT x.* FROM (SELECT {(int)DirectoryEntryKind.Group} AS "Kind", g."GroupId" AS "Id", g."Name" FROM identity.groups g
                        WHERE g."TenantId" = @tenant AND NOT g."IsDeleted") x
                    WHERE true{named}{match} ORDER BY lower(x."Name") COLLATE "C", x."Id" LIMIT @take
                    """);
        }

        if (query.Length == 0 && actorKinds.Count > 0)
        {
            var unnamed = after?.Key is null && after is not null ? """ AND m."ActorId" > @afterId""" : "";
            branches.Add($"""
                SELECT a."Kind", m."ActorId" AS "Id", m."DisplayName" AS "Name" FROM identity.memberships m
                    JOIN identity.actors a ON a."ActorId" = m."ActorId"
                    WHERE m."TenantId" = @tenant AND m."State" = 0 AND m."RemovedAt" IS NULL AND a."Kind" = ANY(@actorKinds) AND m."DisplayName" IS NULL{unnamed}
                    ORDER BY m."ActorId" LIMIT @take
                """);
        }

        if (branches.Count == 0) return new() { Entries = [] };
        var sql = new StringBuilder("SELECT d.\"Kind\", d.\"Id\", d.\"Name\", lower(d.\"Name\") COLLATE \"C\" AS \"Key\" FROM (")
            .AppendJoin(" UNION ALL ", branches.Select(x => "(" + x + ")"))
            .Append(") d ORDER BY lower(d.\"Name\") COLLATE \"C\" NULLS LAST, d.\"Id\" LIMIT @take").ToString();
        var rows = await db.Database.SqlQueryRaw<Row>(sql, parameters.ToArray<object>()).ToListAsync(cancellationToken);
        var shown = rows.Take(request.Limit).ToArray();
        return new()
        {
            Entries = shown.Select(x => new DirectoryEntry { Kind = (DirectoryEntryKind)x.Kind, Id = x.Id, Name = x.Name }).ToArray(),
            NextCursor = rows.Count > request.Limit ? new KeysetPosition<Guid> { Key = shown[^1].Key, Id = shown[^1].Id }.Write(Listing, scope) : null
        };
    }

    private sealed class Row
    {
        public int Kind { get; init; }
        public Guid Id { get; init; }
        public string? Name { get; init; }
        public string? Key { get; init; }
    }
}
