using System.Globalization;
using System.Text;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Runtime.Paging;
using Corfedo.Features.Search.Reads;
using Corfedo.Features.Search.Scope;
using Corfedo.Features.Search.State;
using Corfedo.Features.Repositories.Names;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Corfedo.Features.Repositories.Directory;

/// <summary>
/// The repository directory: name and source filters, status and build state, the forge's archived, fork and visibility flags, order and
/// keyset page over the tenant's active repositories, either those present on their forge or, on request, those gone from it, and the count
/// of every repository the filters match. The authorization snapshot decides which repositories the caller holds the requested permission
/// on; when that is every active repository of the tenant the query filters by tenant only, otherwise the permitted IDs are a parameter.
/// </summary>
public sealed class RepositoryDirectoryHandler(CorfedoDbContext db, ReadAuthority reader, ReadAdmission admission, ReadExecutionOptions limits,
    ICurrentActor caller) : IOperationHandler<ListRepositoryDirectoryRequest, ListRepositoryDirectoryResponse>
{
    private const string Listing = "repository-directory";

    // The canonical name as CodeRepositoryName.Canonical builds it: the origin without its scheme and trailing slashes, "/", the name.
    private const string CanonicalName = """rtrim(regexp_replace(r."ForgeOrigin", '^.*?://', ''), '/') || '/' || r."CurrentName" """;

    private sealed record Listed : RepositoryDirectoryStatus.Row
    {
        public ForgeProvider Provider { get; init; }
        public string ForgeOrigin { get; init; } = "";
        public string CurrentName { get; init; } = "";
        public bool Archived { get; init; }
        public bool Fork { get; init; }
        public bool Public { get; init; }
    }

    public async ValueTask<ListRepositoryDirectoryResponse> Handle(ListRepositoryDirectoryRequest request, CancellationToken ct)
    {
        var query = request.Query ?? "";
        var source = request.Source?.ToString("N") ?? "";
        var status = request.Status?.ToString() ?? "";
        var sort = request.Sort.ToString();
        var gone = request.Gone ? "gone" : "";
        var build = request.Build?.ToString() ?? "";
        var permission = ((ulong)request.Permission).ToString(CultureInfo.InvariantCulture);
        var flags = string.Concat(Flag(request.Archived), Flag(request.Fork), Flag(request.Public), Flag(request.IndexingEnabled));
        string[]? after = null;
        if (request.Cursor is not null)
        {
            // The cursor holds the filters and the order, then the last ID and its sort values.
            var fields = PageCursor.Decode(request.Cursor, Listing, 12);
            if (fields[1] != query || fields[2] != source || fields[3] != status || fields[4] != sort || fields[5] != gone || fields[6] != build
                || fields[7] != permission || fields[8] != flags)
                throw new OperationFailure(FailureCode.InvalidArgument, "The cursor does not belong to this listing.");
            after = fields;
        }

        using var budget = new ReadBudget(limits, null, null, ct);
        using var place = await admission.EnterAsync(caller.TenantId, caller.ActorId, budget);
        try
        {
            var (_, identifiable) = await reader.ReadPermittedAsync(budget.Token, RepositoryPermissions.MetadataRead);
            var (_, readable) = await reader.ReadPermittedAsync(budget.Token, RepositoryPermissions.CodeRead);
            var (_, indexing) = await reader.ReadPermittedAsync(budget.Token, RepositoryPermissions.IndexingRead);
            var listed = request.Permission switch
            {
                RepositoryPermissions.MetadataRead => identifiable,
                RepositoryPermissions.CodeRead => readable,
                var other => (await reader.ReadPermittedAsync(budget.Token, other)).Item2
            };
            if (listed.RepositoryIds.Count == 0) return new() { Repositories = [], Total = 0 };
            var (sql, parameters) = Statement(request, listed, after);
            var rows = await db.Database.SqlQueryRaw<Listed>(sql, parameters).ToArrayAsync(budget.Token);
            budget.Check();
            var (filter, filterParameters) = Filter(request, listed);
            var count = $"""SELECT count(*) AS "Value" {RepositoryDirectoryStatus.From} WHERE {filter}""";
            var total = await db.Database.SqlQueryRaw<long>(count, filterParameters.ToArray()).SingleAsync(budget.Token);
            budget.Check();
            var shown = rows.Take(request.Limit).ToArray();
            return new()
            {
                Repositories = shown.Select(x => Entry(x, readable.RepositoryIds, indexing.RepositoryIds)).ToArray(),
                NextCursor = rows.Length > request.Limit ? Cursor([query, source, status, sort, gone, build, permission, flags], request.Sort, shown[^1]) : null,
                Total = total
            };
        }
        catch (OperationCanceledException)
        {
            budget.Check();
            throw;
        }
    }

    // The filters of the listing without its page, as a condition on the repository (r) and its parameters.
    private (string Filter, List<object> Parameters) Filter(ListRepositoryDirectoryRequest request, RepositoryEntitlements listed)
    {
        var parameters = new List<object> { new NpgsqlParameter("tenant", caller.TenantId) };
        var filter = new StringBuilder(RepositoryDirectoryStatus.Active);
        filter.Append(request.Gone ? """ AND r."GoneSince" IS NOT NULL""" : """ AND r."GoneSince" IS NULL""");
        if (!listed.Whole)
        {
            filter.Append(""" AND r."RepositoryId" = ANY(@repositories)""");
            parameters.Add(new NpgsqlParameter("repositories", listed.RepositoryIds.ToArray()));
        }

        if (request.Query is { Length: > 0 } query)
        {
            filter.Append($""" AND ({CanonicalName}) ILIKE @pattern ESCAPE '\'""");
            parameters.Add(new NpgsqlParameter("pattern", "%" + query.Replace(@"\", @"\\", StringComparison.Ordinal)
                .Replace("%", @"\%", StringComparison.Ordinal).Replace("_", @"\_", StringComparison.Ordinal) + "%"));
        }

        if (request.Source is { } connection)
        {
            filter.Append("""
                 AND EXISTS (SELECT 1 FROM catalog.repository_connections k WHERE k."TenantId" = r."TenantId" AND k."RepositoryId" = r."RepositoryId"
                    AND k."ForgeConnectionId" = @source)
                """);
            parameters.Add(new NpgsqlParameter("source", connection));
        }

        if (request.Status is { } status)
        {
            filter.Append($" AND {RepositoryDirectoryStatus.Status} = @status");
            parameters.Add(new NpgsqlParameter("status", (int)status));
        }

        if (request.Build is { } state)
        {
            filter.Append($" AND {RepositoryDirectoryStatus.Build} = @build");
            parameters.Add(new NpgsqlParameter("build", (int)state));
        }

        if (request.IndexingEnabled is { } enabled)
        {
            filter.Append(""" AND r."IndexingEnabled" = @indexing""");
            parameters.Add(new NpgsqlParameter("indexing", enabled));
        }

        if (request.Archived is { } archived)
        {
            filter.Append(""" AND r."Archived" = @archived""");
            parameters.Add(new NpgsqlParameter("archived", archived));
        }

        if (request.Fork is { } fork)
        {
            filter.Append(""" AND r."Fork" = @fork""");
            parameters.Add(new NpgsqlParameter("fork", fork));
        }

        if (request.Public is { } visible)
        {
            filter.Append(""" AND r."Visibility" = @visibility""");
            parameters.Add(new NpgsqlParameter("visibility", (int)(visible ? RepositoryVisibility.Public : RepositoryVisibility.Private)));
        }

        return (filter.ToString(), parameters);
    }

    private (string Sql, object[] Parameters) Statement(ListRepositoryDirectoryRequest request, RepositoryEntitlements listed, string[]? after)
    {
        var (filter, parameters) = Filter(request, listed);
        parameters.Add(new NpgsqlParameter("limit", request.Limit + 1));
        var select = $"""
            {RepositoryDirectoryStatus.Select}, r."Provider", r."ForgeOrigin", r."CurrentName", r."Archived", r."Fork",
                r."Visibility" = {(int)RepositoryVisibility.Public} AS "Public"
            {RepositoryDirectoryStatus.From} WHERE {filter}
            """;
        if (after is not null) parameters.Add(new NpgsqlParameter("after", PageCursor.Id(after[9])));
        if (request.Sort == RepositoryDirectorySort.Name)
        {
            var keyset = "";
            if (after is not null)
            {
                keyset = """
                     AND (r."ForgeOrigin" COLLATE "C", lower(r."CurrentName") COLLATE "C", r."RepositoryId")
                        > (@origin COLLATE "C", lower(@name) COLLATE "C", @after)
                    """;
                parameters.Add(new NpgsqlParameter("origin", after[10]));
                parameters.Add(new NpgsqlParameter("name", after[11]));
            }

            return ($"""{select}{keyset} ORDER BY r."ForgeOrigin" COLLATE "C", lower(r."CurrentName") COLLATE "C", r."RepositoryId" LIMIT @limit""",
                parameters.ToArray());
        }

        // Published repositories come first, newest publication or newest commit date first, read in the order of the publication's index
        // on that time; the others follow by descending ID. The keyset uses the publication's columns so the index applies. A cursor without
        // a time is past every published repository.
        var time = request.Sort == RepositoryDirectorySort.LastCommit ? "p.\"ServingCommittedAt\"" : "p.\"PublishedAt\"";
        if (after is not null && after[10].Length == 0)
            return ($"""{select} AND {time} IS NULL AND r."RepositoryId" < @after ORDER BY r."RepositoryId" DESC LIMIT @limit""", parameters.ToArray());
        var unpublished = $"""{select} AND {time} IS NULL ORDER BY r."RepositoryId" DESC LIMIT @limit""";
        var keysetPublished = "";
        if (after is not null)
        {
            keysetPublished = $""" AND ({time}, p."RepositoryId") < (@time, @after)""";
            parameters.Add(new NpgsqlParameter("time", NpgsqlDbType.TimestampTz) { Value = Time(after[10]) });
        }

        return ($"""
            SELECT * FROM (({select} AND {time} IS NOT NULL{keysetPublished}
                ORDER BY {time} DESC NULLS LAST, p."RepositoryId" DESC LIMIT @limit)
            UNION ALL ({unpublished})) page LIMIT @limit
            """, parameters.ToArray());
    }

    // The listing's filters, then the last row's ID and sort values.
    private static string Cursor(string[] filters, RepositoryDirectorySort order, Listed last) =>
        order == RepositoryDirectorySort.Name
            ? PageCursor.Encode([Listing, .. filters, PageCursor.Text(last.RepositoryId), last.ForgeOrigin, last.CurrentName])
            : PageCursor.Encode([Listing, .. filters, PageCursor.Text(last.RepositoryId),
                (order == RepositoryDirectorySort.LastCommit ? last.PublishedCommitDate : last.PublishedAt)?.UtcTicks.ToString(CultureInfo.InvariantCulture) ?? "", ""]);

    // A flag filter as one cursor character: any, yes or no.
    private static char Flag(bool? value) => value switch { null => '-', true => 'y', false => 'n' };

    private static DateTimeOffset Time(string field) =>
        long.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) && ticks <= DateTimeOffset.MaxValue.UtcTicks
            ? new DateTimeOffset(ticks, TimeSpan.Zero)
            : throw new OperationFailure(FailureCode.InvalidArgument, "The cursor does not belong to this listing.");

    private static RepositoryDirectoryEntry Entry(Listed row, IReadOnlyList<long> codeReadable, IReadOnlyList<long> indexingReadable)
    {
        // The latest change check is indexing data, filled only where the caller has the repository's IndexingRead.
        var checks = RepositoryNamePage.Permitted(indexingReadable, row.RepositoryId);
        return new()
        {
            RepositoryId = row.RepositoryId, Name = RepositoryScopeResolution.CanonicalName(row.ForgeOrigin, row.CurrentName),
            Provider = row.Provider.ToString(), ForgeHost = RepositoryNamePage.ForgeHost(row.ForgeOrigin),
            CodeReadable = RepositoryNamePage.Permitted(codeReadable, row.RepositoryId), Status = (RepositoryStatus)row.Status,
            Build = RepositoryDirectoryStatus.CurrentBuild(row), PublishedBuildId = row.ServingBuildId, PublishedCommit = row.PublishedCommit,
            PublishedCommitDate = row.PublishedCommitDate,
            PublishedAt = row.PublishedAt,
            Archived = row.Archived,
            Fork = row.Fork,
            Public = row.Public,
            IndexingEnabled = row.IndexingEnabled,
            LastCheckedAt = checks ? row.LastCheckedAt : null, LastSeenCommit = checks ? row.LastSeenCommit : null, GoneSince = row.GoneSince,
            LastCheckFailure = checks && row.LastCheckFailure is { } failure
                ? Sources.Connections.SourceValues.Category((ForgeErrorCategory)failure) : null,
            LastCheckFailedAt = checks ? row.LastCheckFailedAt : null, FailedAtLatestCommit = checks && row.FailedAtLatestCommit
        };
    }
}
