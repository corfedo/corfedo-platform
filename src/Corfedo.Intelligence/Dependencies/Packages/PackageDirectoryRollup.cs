using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Features.Repositories;
using Corfedo.Runtime.Scheduling;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Contract = Corfedo.Contracts.Dependencies;

namespace Corfedo.Intelligence.Dependencies.Packages;

/// <summary>
/// Maintenance of the workspace package directory. A repository's uses (<c>dependency_directory_uses</c>) are the grouped
/// evidence of the build it includes; the workspace rows (packages with their repository sets, versions) and the findings
/// rows are sums over the including repositories, moved by one repository's difference at a time. The update of a
/// repository runs in one transaction under the repository lock and the tenant's directory row lock, so updates of one
/// tenant are serial and every read sees whole repositories. A rebuild recomputes the workspace rows from the uses and
/// findings rows, then regroups every repository's uses in batches of the same updates.
/// </summary>
public static class PackageDirectoryRollup
{
    public static readonly JobDefinition<UpdatePackageDirectory> Definition = JobDefinition.Create<UpdatePackageDirectory>(
        "intelligence.dependency-directory", policy: new() { Attempts = 5 }, subject: PlatformJobs.RepositorySubject);
    public static readonly JobDefinition<ReconcilePackageDirectory> ReconciliationDefinition =
        JobDefinition.Create<ReconcilePackageDirectory>("intelligence.dependency-directory-reconciliation");
    public static readonly JobDefinition<RebuildPackageDirectory> RebuildDefinition = JobDefinition.Create<RebuildPackageDirectory>(
        "intelligence.dependency-directory-rebuild", policy: new() { Attempts = 5 }, subject: PlatformJobs.TenantSubject);

    /// <summary>
    /// The version of the grouping of uses (<see cref="GroupSql"/>) and gaps (<see cref="DependencyGaps"/>). Increase it with every change
    /// of either: the reconciliation then requests the rebuild of every directory grouped with an older version.
    /// </summary>
    public const int GroupingVersion = 3;

    // The included build and findings are derived from durable rows; the request only schedules the update, 30 seconds after the latest
    // request and at most 5 minutes after the first outstanding one.
    internal static async Task RequestAsync(CorfedoDbContext db, JobOperations jobs, Guid tenantId, long repositoryId, CancellationToken cancellationToken) =>
        await jobs.RequestAsync(db.Database.WorkTransaction(), Definition, new() { RepositoryId = repositoryId },
            Schedule.Debounce(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5)), PlatformJobs.ForRepository(tenantId, repositoryId), cancellationToken);

    /// <summary>
    /// The build each repository includes: the serving build of an active repository not gone from its forge, when its
    /// dependency state is applied (<see cref="DependencyStates"/>). Parameters: <c>@tenant</c> and <c>@repository</c>, each
    /// null for every value.
    /// </summary>
    internal static readonly string TargetSql = $"""
        SELECT r."TenantId", r."RepositoryId", p."ServingBuildId" AS "BuildId"
        FROM catalog.repositories r
        {DependencyStates.Joins}
        WHERE {DependencyStates.Applied} AND r."Lifecycle" = {(int)RepositoryLifecycle.Active} AND r."GoneSince" IS NULL
            AND (@tenant::uuid IS NULL OR r."TenantId" = @tenant) AND (@repository::bigint IS NULL OR r."RepositoryId" = @repository)
        """;

    /// <summary>
    /// The uses of the builds <paramref name="builds"/> (an SQL array expression) of <c>@tenant</c>, grouped as
    /// <see cref="DependencyRows"/> shows them: installed instances by version with their directness, and the root
    /// requirements shown as declared or action uses (<see cref="DependencyRows.Origin"/>) by their effective constraint, which are direct;
    /// local sources are not uses. An instance's directness is the one stored with the evidence.
    /// </summary>
    internal static string GroupSql(string builds) => $"""
        SELECT u."RepositoryId", u."Ecosystem", u."CanonicalName", u."Origin", u."Text", min(u."Name") AS "Name", min(u."Directness") AS "Directness",
            count(*)::integer AS "Instances"
        FROM (
            SELECT p."RepositoryId", p."Ecosystem", p."CanonicalName" COLLATE "C" AS "CanonicalName", {(short)PackageOrigin.Installed}::smallint AS "Origin",
                p."Version" COLLATE "C" AS "Text", p."Name" COLLATE "C" AS "Name",
                p."Directness"
            FROM intelligence.dependency_packages p
            WHERE p."TenantId" = @tenant AND p."BuildId" = ANY({builds}) AND p."SourceKind" IS DISTINCT FROM {(short)DependencySourceKind.Local}
            UNION ALL
            SELECT r."RepositoryId", r."Ecosystem", r."CanonicalName" COLLATE "C",
                CASE WHEN r."Ecosystem" = {(int)DependencyEcosystem.GithubActions} THEN {(short)PackageOrigin.Action}
                    ELSE {(short)PackageOrigin.Declared} END::smallint,
                COALESCE(r."SuppliedValue", r."Constraint") COLLATE "C", r."Name" COLLATE "C", {(short)DependencyDirectness.Direct}::smallint
            FROM intelligence.dependency_requirements r
            WHERE r."TenantId" = @tenant AND r."BuildId" = ANY({builds}) AND r."FromPackageOrdinal" IS NULL
                AND r."SourceKind" IS DISTINCT FROM {(short)DependencySourceKind.Local}
                AND (r."Ecosystem" = {(int)DependencyEcosystem.GithubActions} OR r."ResolvedPackageOrdinal" IS NULL AND NOT r."RecordedByLockfile")) u
        GROUP BY u."RepositoryId", u."Ecosystem", u."CanonicalName", u."Origin", u."Text"
        """;

    // The difference between a repository's stored uses and the grouping of its target build: added (1), removed (-1) and
    // changed (0) uses, with whether the repository uses the use's package before and after.
    private static readonly string DiffSql = $"""
        WITH n AS ({GroupSql("@builds")}),
        o AS (SELECT * FROM intelligence.dependency_directory_uses WHERE "TenantId" = @tenant AND "RepositoryId" = @repository),
        np AS (SELECT DISTINCT "Ecosystem", "CanonicalName" FROM n),
        op AS (SELECT DISTINCT "Ecosystem", "CanonicalName" FROM o),
        d AS (
            SELECT coalesce(n."Ecosystem", o."Ecosystem") AS "Ecosystem", coalesce(n."CanonicalName", o."CanonicalName") AS "CanonicalName",
                coalesce(n."Origin", o."Origin") AS "Origin", coalesce(n."Text", o."Text") AS "Text", n."Name" AS "NewName", n."Directness",
                n."Instances", o."Name" AS "OldName", CASE WHEN o."RepositoryId" IS NULL THEN 1 WHEN n."RepositoryId" IS NULL THEN -1 ELSE 0 END AS "Change"
            FROM o FULL JOIN n ON n."Ecosystem" = o."Ecosystem" AND n."CanonicalName" = o."CanonicalName" AND n."Origin" = o."Origin" AND n."Text" = o."Text"
            WHERE o."RepositoryId" IS NULL OR n."RepositoryId" IS NULL OR n."Name" <> o."Name" OR n."Directness" <> o."Directness"
                OR n."Instances" <> o."Instances")
        SELECT d.*, op."Ecosystem" IS NOT NULL AS "Before", np."Ecosystem" IS NOT NULL AS "After"
        FROM d
        LEFT JOIN op ON op."Ecosystem" = d."Ecosystem" AND op."CanonicalName" = d."CanonicalName"
        LEFT JOIN np ON np."Ecosystem" = d."Ecosystem" AND np."CanonicalName" = d."CanonicalName"
        """;

    private sealed record DirectoryState
    {
        public int Grouping { get; init; }
        public long RebuildRequestedRevision { get; init; }
        public long RebuildConvergedRevision { get; init; }
        public long? RebuildClaimedRevision { get; init; }
        public int? RebuildGrouping { get; init; }
        public long? RebuildAfter { get; init; }

        // A rebuild is due when an operator requested one since the last finished rebuild or the grouping changed.
        public bool Due => RebuildRequestedRevision > RebuildConvergedRevision || Grouping < GroupingVersion;
    }

    private sealed record Slots
    {
        public int NextOrdinal { get; init; }
        public int SetLength { get; init; }
    }

    private sealed record IncludedRepository
    {
        public int Ordinal { get; init; }
        public Guid? IncludedBuildId { get; init; }
        public DateTimeOffset? FindingsIncludedAt { get; init; }
    }

    private sealed record Target
    {
        public Guid TenantId { get; init; }
        public long RepositoryId { get; init; }
        public Guid BuildId { get; init; }
    }

    private sealed record UseChange
    {
        public int Ecosystem { get; init; }
        public string CanonicalName { get; init; } = "";
        public short Origin { get; init; }
        public string Text { get; init; } = "";
        public string? NewName { get; init; }
        public short? Directness { get; init; }
        public int? Instances { get; init; }
        public string? OldName { get; init; }
        public int Change { get; init; }
        public bool Before { get; init; }
        public bool After { get; init; }
    }

    private sealed record VersionChange
    {
        public int Ecosystem { get; init; }
        public string CanonicalName { get; init; } = "";
        public short Origin { get; init; }
        public string Text { get; init; } = "";
        public int Repositories { get; init; }
        public int NameUses { get; init; }
    }

    private sealed record PackageKey
    {
        public int Ecosystem { get; init; }
        public string CanonicalName { get; init; } = "";
    }

    private sealed record VersionText
    {
        public int Ecosystem { get; init; }
        public string CanonicalName { get; init; } = "";
        public short Origin { get; init; }
        public string Text { get; init; } = "";
    }

    private sealed record FindingCounts
    {
        public int Ecosystem { get; init; }
        public string CanonicalName { get; init; } = "";
        public int Open { get; init; }
        public int Uncertain { get; init; }
        public int[] RankCounts { get; init; } = [];
    }

    /// <summary>
    /// Brings a repository's contribution to its target build and current findings in one transaction under the repository
    /// lock, the directory row lock and the job fence. Returns whether the directory changed. The update waits at most 5 s for
    /// the directory row, which other updates and rebuild batches hold for about a second at most and a rebuild's recompute
    /// for longer, and then fails with <see cref="PostgresErrorCodes.LockNotAvailable"/>.
    /// </summary>
    internal static async Task<bool> UpdateAsync(CorfedoDbContext db, JobRun job, Guid tenantId, long repositoryId,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await RepositoryLock.AcquireAsync(db, tenantId, repositoryId, cancellationToken);
        await LockDirectoryWaitingAsync(db, tenantId, cancellationToken);
        var target = await db.Database.SqlQueryRaw<Target>(TargetSql, Parameters(tenantId, repositoryId)).SingleOrDefaultAsync(cancellationToken);
        var changed = await ApplyAsync(db, tenantId, repositoryId, target?.BuildId, false, cancellationToken);
        if (changed) await AdvanceAsync(db, tenantId, cancellationToken);
        await job.GuardAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return changed;
    }

    /// <summary>Whether the repository's included build differs from its target build (<see cref="TargetSql"/>), none counting as a build.</summary>
    internal static async Task<bool> IncludesOtherBuildAsync(CorfedoDbContext db, Guid tenantId, long repositoryId, CancellationToken cancellationToken)
    {
        var target = await db.Database.SqlQueryRaw<Target>(TargetSql, Parameters(tenantId, repositoryId)).SingleOrDefaultAsync(cancellationToken);
        var included = await db.DependencyDirectoryRepositories.Where(x => x.TenantId == tenantId && x.RepositoryId == repositoryId)
            .Select(x => x.IncludedBuildId).SingleOrDefaultAsync(cancellationToken);
        return target?.BuildId != included;
    }

    /// <summary>
    /// Subtracts a removed repository's contribution and deletes its directory rows, inside the caller's transaction, which
    /// holds the repository lock. Its ordinal becomes free.
    /// </summary>
    internal static async Task RemoveAsync(CorfedoDbContext db, Guid tenantId, long repositoryId, CancellationToken cancellationToken)
    {
        if (!await db.DependencyDirectoryRepositories.AnyAsync(x => x.TenantId == tenantId && x.RepositoryId == repositoryId, cancellationToken)) return;
        await LockDirectoryAsync(db, tenantId, cancellationToken);
        await ApplyAsync(db, tenantId, repositoryId, null, false, cancellationToken);
        await AdvanceAsync(db, tenantId, cancellationToken);
    }

    private static async Task<DirectoryState> LockDirectoryAsync(CorfedoDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO intelligence.dependency_directories ("TenantId", "Revision", "NextOrdinal", "SetLength", "Grouping", "RebuildRequestedRevision",
                "RebuildConvergedRevision")
            VALUES ({tenantId}, 0, 0, {DirectorySets.Growth}, {GroupingVersion}, 0, 0) ON CONFLICT DO NOTHING
            """, cancellationToken);
        return await db.Database.SqlQuery<DirectoryState>($"""
            SELECT "Grouping", "RebuildRequestedRevision", "RebuildConvergedRevision", "RebuildClaimedRevision", "RebuildGrouping", "RebuildAfter"
            FROM intelligence.dependency_directories WHERE "TenantId" = {tenantId} FOR UPDATE
            """).SingleAsync(cancellationToken);
    }

    // Locks the directory row waiting at most 5 s.
    private static async Task<DirectoryState> LockDirectoryWaitingAsync(CorfedoDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '5s'", cancellationToken);
        var directory = await LockDirectoryAsync(db, tenantId, cancellationToken);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = DEFAULT", cancellationToken);
        return directory;
    }

    /// <summary>
    /// The lowest ordinal from <paramref name="from"/> on that no included repository of the tenant holds: <paramref name="from"/>
    /// itself or the first gap above it.
    /// </summary>
    private static Task<int> FreeOrdinalAsync(CorfedoDbContext db, Guid tenantId, int from, CancellationToken cancellationToken) =>
        db.Database.SqlQuery<int>($"""
            SELECT CASE WHEN NOT EXISTS (SELECT 1 FROM intelligence.dependency_directory_repositories WHERE "TenantId" = {tenantId} AND "Ordinal" = {from})
                THEN {from}
                ELSE (SELECT d."Ordinal" + 1 FROM intelligence.dependency_directory_repositories d
                    WHERE d."TenantId" = {tenantId} AND d."Ordinal" >= {from} AND NOT EXISTS (SELECT 1 FROM intelligence.dependency_directory_repositories e
                        WHERE e."TenantId" = d."TenantId" AND e."Ordinal" = d."Ordinal" + 1)
                    ORDER BY d."Ordinal" LIMIT 1) END AS "Value"
            """).SingleAsync(cancellationToken);

    private static Task AdvanceAsync(CorfedoDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlAsync($"""UPDATE intelligence.dependency_directories SET "Revision" = "Revision" + 1 WHERE "TenantId" = {tenantId}""",
            cancellationToken);

    /// <summary>
    /// Moves the repository's uses and workspace contribution to the target build, then its findings, under the directory row
    /// lock. The uses move when the included build differs from the target or, with <paramref name="regroup"/>, by the
    /// difference between the stored uses and the target's grouping. A repository entering the directory takes the lowest free
    /// ordinal; one without a target leaves it and frees its row and ordinal. Returns whether the directory changed.
    /// </summary>
    private static async Task<bool> ApplyAsync(CorfedoDbContext db, Guid tenantId, long repositoryId, Guid? target, bool regroup,
        CancellationToken cancellationToken)
    {
        var current = await db.Database.SqlQuery<IncludedRepository>($"""
            SELECT "Ordinal", "IncludedBuildId", "FindingsIncludedAt" FROM intelligence.dependency_directory_repositories
            WHERE "TenantId" = {tenantId} AND "RepositoryId" = {repositoryId}
            """).SingleOrDefaultAsync(cancellationToken);
        if (current is null && target is null) return false;
        var slots = await db.Database.SqlQuery<Slots>($"""
            SELECT "NextOrdinal", "SetLength" FROM intelligence.dependency_directories WHERE "TenantId" = {tenantId}
            """).SingleAsync(cancellationToken);
        var changed = false;
        if (current is null)
        {
            var ordinal = slots.NextOrdinal;
            if (ordinal >= slots.SetLength)
            {
                slots = slots with { SetLength = slots.SetLength + DirectorySets.Growth };
                await db.Database.ExecuteSqlRawAsync(DirectorySets.ExtendSql, [Tenant(tenantId)], cancellationToken);
            }
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO intelligence.dependency_directory_repositories ("TenantId", "RepositoryId", "Ordinal") VALUES ({tenantId}, {repositoryId}, {ordinal})
                """, cancellationToken);
            var next = await FreeOrdinalAsync(db, tenantId, ordinal, cancellationToken);
            await db.Database.ExecuteSqlAsync($"""
                UPDATE intelligence.dependency_directories SET "NextOrdinal" = {next}, "SetLength" = {slots.SetLength} WHERE "TenantId" = {tenantId}
                """, cancellationToken);
            current = new() { Ordinal = ordinal };
            changed = true;
        }
        if (regroup || current.IncludedBuildId != target)
        {
            changed |= await MoveUsesAsync(db, tenantId, repositoryId, current.Ordinal, slots.SetLength, target, cancellationToken);
            await ReplaceGapsAsync(db, tenantId, repositoryId, target, cancellationToken);
        }
        if (target is not null && current.IncludedBuildId != target)
        {
            await db.Database.ExecuteSqlAsync($"""
                UPDATE intelligence.dependency_directory_repositories SET "IncludedBuildId" = {target}
                WHERE "TenantId" = {tenantId} AND "RepositoryId" = {repositoryId}
                """, cancellationToken);
            changed = true;
        }
        changed |= await MoveFindingsAsync(db, tenantId, repositoryId, target is not null, current.FindingsIncludedAt, cancellationToken);
        if (target is null)
        {
            // Its uses and findings rows are gone; the row and its ordinal are freed.
            await db.Database.ExecuteSqlAsync($"""
                DELETE FROM intelligence.dependency_directory_repositories WHERE "TenantId" = {tenantId} AND "RepositoryId" = {repositoryId}
                """, cancellationToken);
            await db.Database.ExecuteSqlAsync($"""
                UPDATE intelligence.dependency_directories SET "NextOrdinal" = least("NextOrdinal", {current.Ordinal}) WHERE "TenantId" = {tenantId}
                """, cancellationToken);
            changed = true;
        }
        return changed;
    }

    // Returns whether any use changed.
    private static async Task<bool> MoveUsesAsync(CorfedoDbContext db, Guid tenantId, long repositoryId, int ordinal, int length, Guid? target,
        CancellationToken cancellationToken)
    {
        Guid[] builds = target is { } build ? [build] : [];
        var changes = await db.Database.SqlQueryRaw<UseChange>(DiffSql,
            [Tenant(tenantId), new NpgsqlParameter<long>("repository", repositoryId), new NpgsqlParameter<Guid[]>("builds", builds)]).ToArrayAsync(cancellationToken);
        if (changes.Length == 0) return false;
        var added = changes.Where(x => x.Change == 1).ToArray();
        var removed = changes.Where(x => x.Change == -1).ToArray();
        var renamed = changes.Where(x => x.Change == 0 && x.NewName != x.OldName).ToArray();
        var refresh = new HashSet<(int, string)>();

        // The package rows a version row belongs to exist before the version rows.
        var starts = changes.Where(x => x.After && !x.Before).Select(x => (x.Ecosystem, x.CanonicalName)).Distinct().ToArray();
        var stops = changes.Where(x => x.Before && !x.After).Select(x => (x.Ecosystem, x.CanonicalName)).Distinct().ToArray();
        if (starts.Length > 0)
            await db.Database.ExecuteSqlRawAsync(DirectorySets.AddSql, [.. SetParameters(tenantId, ordinal, starts), new NpgsqlParameter<int>("length", length)],
                cancellationToken);

        // A version row keeps the smallest name of its uses and the number of uses holding it. Versions a repository starts
        // having: a new row or a lower name changes its package's versions or name.
        if (added.Length > 0)
            refresh.UnionWith((await db.Database.SqlQuery<PackageKey>($"""
                WITH k AS (SELECT * FROM unnest({added.Select(x => x.Ecosystem).ToArray()}, {added.Select(x => x.CanonicalName).ToArray()},
                        {added.Select(x => x.Origin).ToArray()}, {added.Select(x => x.Text).ToArray()}, {added.Select(x => x.NewName!).ToArray()}) AS k(e, c, o, t, n)),
                stored AS (SELECT k.e, k.c, k.n, v."Name" FROM k LEFT JOIN intelligence.dependency_workspace_versions v
                    ON v."TenantId" = {tenantId} AND v."Ecosystem" = k.e AND v."CanonicalName" = k.c AND v."Origin" = k.o AND v."Text" = k.t),
                up AS (INSERT INTO intelligence.dependency_workspace_versions AS v ("TenantId", "Ecosystem", "CanonicalName", "Origin", "Text", "Name", "NameUses",
                        "Repositories")
                    SELECT {tenantId}, e, c, o, t, n, 1, 1 FROM k
                    ON CONFLICT ("TenantId", "Ecosystem", "CanonicalName", "Origin", "Text")
                    DO UPDATE SET "Repositories" = v."Repositories" + 1, "Name" = least(v."Name", excluded."Name"),
                        "NameUses" = CASE WHEN excluded."Name" < v."Name" THEN 1 WHEN excluded."Name" = v."Name" THEN v."NameUses" + 1 ELSE v."NameUses" END)
                SELECT DISTINCT e AS "Ecosystem", c AS "CanonicalName" FROM stored WHERE "Name" IS NULL OR n < "Name"
                """).ToArrayAsync(cancellationToken)).Select(x => (x.Ecosystem, x.CanonicalName)));
        // A use whose name changed leaves its old name and takes the new one on the same row.
        var named = renamed.Length == 0 ? [] : await db.Database.SqlQuery<VersionChange>($"""
            UPDATE intelligence.dependency_workspace_versions v SET "Name" = least(v."Name", k.n),
                "NameUses" = CASE WHEN k.n < v."Name" THEN 1 WHEN k.n = v."Name" THEN v."NameUses" + 1 WHEN k.old = v."Name" THEN v."NameUses" - 1
                    ELSE v."NameUses" END
            FROM unnest({renamed.Select(x => x.Ecosystem).ToArray()}, {renamed.Select(x => x.CanonicalName).ToArray()},
                {renamed.Select(x => x.Origin).ToArray()}, {renamed.Select(x => x.Text).ToArray()}, {renamed.Select(x => x.NewName!).ToArray()},
                {renamed.Select(x => x.OldName!).ToArray()}) AS k(e, c, o, t, n, old)
            WHERE v."TenantId" = {tenantId} AND v."Ecosystem" = k.e AND v."CanonicalName" = k.c AND v."Origin" = k.o AND v."Text" = k.t
            RETURNING v."Ecosystem", v."CanonicalName", v."Origin", v."Text", v."Repositories", v."NameUses"
            """).ToArrayAsync(cancellationToken);
        refresh.UnionWith(named.Select(x => (x.Ecosystem, x.CanonicalName)));

        // Versions a repository stops having; a row that reaches zero is deleted.
        var left = removed.Length == 0 ? [] : await db.Database.SqlQuery<VersionChange>($"""
            UPDATE intelligence.dependency_workspace_versions v SET "Repositories" = v."Repositories" - 1,
                "NameUses" = v."NameUses" - CASE WHEN k.n = v."Name" THEN 1 ELSE 0 END
            FROM unnest({removed.Select(x => x.Ecosystem).ToArray()}, {removed.Select(x => x.CanonicalName).ToArray()},
                {removed.Select(x => x.Origin).ToArray()}, {removed.Select(x => x.Text).ToArray()}, {removed.Select(x => x.OldName!).ToArray()}) AS k(e, c, o, t, n)
            WHERE v."TenantId" = {tenantId} AND v."Ecosystem" = k.e AND v."CanonicalName" = k.c AND v."Origin" = k.o AND v."Text" = k.t
            RETURNING v."Ecosystem", v."CanonicalName", v."Origin", v."Text", v."Repositories", v."NameUses"
            """).ToArrayAsync(cancellationToken);
        var gone = left.Where(x => x.Repositories == 0).ToArray();
        if (gone.Length > 0)
        {
            await db.Database.ExecuteSqlAsync($"""
                DELETE FROM intelligence.dependency_workspace_versions v
                USING unnest({gone.Select(x => x.Ecosystem).ToArray()}, {gone.Select(x => x.CanonicalName).ToArray()},
                    {gone.Select(x => x.Origin).ToArray()}, {gone.Select(x => x.Text).ToArray()}) AS k(e, c, o, t)
                WHERE v."TenantId" = {tenantId} AND v."Ecosystem" = k.e AND v."CanonicalName" = k.c AND v."Origin" = k.o AND v."Text" = k.t
                """, cancellationToken);
            refresh.UnionWith(gone.Select(x => (x.Ecosystem, x.CanonicalName)));
        }
        if (stops.Length > 0) await db.Database.ExecuteSqlRawAsync(DirectorySets.RemoveSql, SetParameters(tenantId, ordinal, stops), cancellationToken);

        await ReplaceUsesAsync(db, tenantId, repositoryId, added, removed, [.. changes.Where(x => x.Change == 0)], cancellationToken);

        // A version whose name no use holds any more takes the smallest name of its remaining uses, with their number.
        VersionChange[] reread = [.. left.Concat(named).Where(x => x.Repositories > 0 && x.NameUses == 0)];
        if (reread.Length > 0)
        {
            await db.Database.ExecuteSqlAsync($"""
                UPDATE intelligence.dependency_workspace_versions v SET "Name" = m.n, "NameUses" = m.uses
                FROM unnest({reread.Select(x => x.Ecosystem).ToArray()}, {reread.Select(x => x.CanonicalName).ToArray()},
                    {reread.Select(x => x.Origin).ToArray()}, {reread.Select(x => x.Text).ToArray()}) AS k(e, c, o, t)
                CROSS JOIN LATERAL (SELECT u."Name" AS n, count(*)::integer AS uses FROM intelligence.dependency_directory_uses u
                    WHERE u."TenantId" = {tenantId} AND u."Ecosystem" = k.e AND u."CanonicalName" = k.c AND u."Origin" = k.o AND u."Text" = k.t
                    GROUP BY u."Name" ORDER BY u."Name" LIMIT 1) m
                WHERE v."TenantId" = {tenantId} AND v."Ecosystem" = k.e AND v."CanonicalName" = k.c AND v."Origin" = k.o AND v."Text" = k.t
                """, cancellationToken);
            refresh.UnionWith(reread.Select(x => (x.Ecosystem, x.CanonicalName)));
        }

        if (refresh.Count > 0) await RefreshAsync(db, tenantId, [.. refresh], cancellationToken);
        if (stops.Length > 0) await DeleteEmptyAsync(db, tenantId, stops, cancellationToken);
        return true;
    }

    // The repository's gaps become those of the target build (DependencyGaps); without a target it has none.
    private static async Task ReplaceGapsAsync(CorfedoDbContext db, Guid tenantId, long repositoryId, Guid? target, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlAsync($"""
            DELETE FROM intelligence.dependency_directory_gaps WHERE "TenantId" = {tenantId} AND "RepositoryId" = {repositoryId}
            """, cancellationToken);
        if (target is not { } build) return;
        await db.Database.ExecuteSqlRawAsync(InsertGapsSql,
            [Tenant(tenantId), new NpgsqlParameter<long>("repository", repositoryId), new NpgsqlParameter<Guid>("build", build)], cancellationToken);
    }

    private static readonly string InsertGapsSql = $"""
        INSERT INTO intelligence.dependency_directory_gaps ("TenantId", "RepositoryId", "Ecosystem", "Kind", "Files")
        SELECT @tenant, @repository, g."Ecosystem", g."Kind", g."Files" FROM ({DependencyGaps.BuildSql}) g
        """;

    private static async Task ReplaceUsesAsync(CorfedoDbContext db, Guid tenantId, long repositoryId, UseChange[] added, UseChange[] removed,
        UseChange[] changed, CancellationToken cancellationToken)
    {
        if (removed.Length > 0)
            await db.Database.ExecuteSqlAsync($"""
                DELETE FROM intelligence.dependency_directory_uses u
                USING unnest({removed.Select(x => x.Ecosystem).ToArray()}, {removed.Select(x => x.CanonicalName).ToArray()},
                    {removed.Select(x => x.Origin).ToArray()}, {removed.Select(x => x.Text).ToArray()}) AS k(e, c, o, t)
                WHERE u."TenantId" = {tenantId} AND u."RepositoryId" = {repositoryId} AND u."Ecosystem" = k.e AND u."CanonicalName" = k.c
                    AND u."Origin" = k.o AND u."Text" = k.t
                """, cancellationToken);
        if (added.Length > 0)
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO intelligence.dependency_directory_uses ("TenantId", "RepositoryId", "Ecosystem", "CanonicalName", "Origin", "Text", "Name",
                    "Directness", "Instances")
                SELECT {tenantId}, {repositoryId}, k.* FROM unnest({added.Select(x => x.Ecosystem).ToArray()}, {added.Select(x => x.CanonicalName).ToArray()},
                    {added.Select(x => x.Origin).ToArray()}, {added.Select(x => x.Text).ToArray()}, {added.Select(x => x.NewName!).ToArray()},
                    {added.Select(x => x.Directness!.Value).ToArray()}, {added.Select(x => x.Instances!.Value).ToArray()}) AS k
                ORDER BY 3, 4, 5, 6
                """, cancellationToken);
        if (changed.Length > 0)
            await db.Database.ExecuteSqlAsync($"""
                UPDATE intelligence.dependency_directory_uses u SET "Name" = k.n, "Directness" = k.d, "Instances" = k.i
                FROM unnest({changed.Select(x => x.Ecosystem).ToArray()}, {changed.Select(x => x.CanonicalName).ToArray()},
                    {changed.Select(x => x.Origin).ToArray()}, {changed.Select(x => x.Text).ToArray()}, {changed.Select(x => x.NewName!).ToArray()},
                    {changed.Select(x => x.Directness!.Value).ToArray()}, {changed.Select(x => x.Instances!.Value).ToArray()}) AS k(e, c, o, t, n, d, i)
                WHERE u."TenantId" = {tenantId} AND u."RepositoryId" = {repositoryId} AND u."Ecosystem" = k.e AND u."CanonicalName" = k.c
                    AND u."Origin" = k.o AND u."Text" = k.t
                """, cancellationToken);
    }

    /// <summary>
    /// Recomputes the version count, name and newest versions of packages from their version rows. Newest is ordered by
    /// the ecosystem's version order (<see cref="Newest"/>).
    /// </summary>
    private static async Task RefreshAsync(CorfedoDbContext db, Guid tenantId, (int Ecosystem, string CanonicalName)[] packages, CancellationToken cancellationToken)
    {
        int[] ecosystems = [.. packages.Select(x => x.Ecosystem)];
        string[] names = [.. packages.Select(x => x.CanonicalName)];
        var versions = (await db.Database.SqlQuery<VersionText>($"""
            SELECT v."Ecosystem", v."CanonicalName", v."Origin", v."Text"
            FROM unnest({ecosystems}, {names}) AS k(e, c)
            JOIN intelligence.dependency_workspace_versions v ON v."TenantId" = {tenantId} AND v."Ecosystem" = k.e AND v."CanonicalName" = k.c
            """).ToArrayAsync(cancellationToken)).ToLookup(x => (x.Ecosystem, x.CanonicalName));
        var newest = packages.Select(x => Newest((Contract.DependencyEcosystem)x.Ecosystem, versions[x].Select(v => ((PackageOrigin)v.Origin, v.Text)))).ToArray();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE intelligence.dependency_workspace_packages w SET
                "Versions" = (SELECT count(*) FROM intelligence.dependency_workspace_versions v
                    WHERE v."TenantId" = w."TenantId" AND v."Ecosystem" = w."Ecosystem" AND v."CanonicalName" = w."CanonicalName"),
                "Name" = coalesce((SELECT min(v."Name") FROM intelligence.dependency_workspace_versions v
                    WHERE v."TenantId" = w."TenantId" AND v."Ecosystem" = w."Ecosystem" AND v."CanonicalName" = w."CanonicalName"), ''),
                "Newest" = array_remove(ARRAY[k.n1, k.n2, k.n3], NULL)
            FROM unnest({ecosystems}, {names}, {newest.Select(x => x.ElementAtOrDefault(0)).ToArray()}, {newest.Select(x => x.ElementAtOrDefault(1)).ToArray()},
                {newest.Select(x => x.ElementAtOrDefault(2)).ToArray()}) AS k(e, c, n1, n2, n3)
            WHERE w."TenantId" = {tenantId} AND w."Ecosystem" = k.e AND w."CanonicalName" = k.c
            """, cancellationToken);
    }

    /// <summary>
    /// At most three installed versions newest first by the ecosystem's order, or, for a package with none, the first
    /// texts in ordinal order.
    /// </summary>
    internal static string[] Newest(Contract.DependencyEcosystem ecosystem, IEnumerable<(PackageOrigin Origin, string Text)> versions)
    {
        var all = versions.ToArray();
        var installed = all.Where(x => x.Origin == PackageOrigin.Installed && x.Text.Length > 0).Select(x => x.Text).Distinct(StringComparer.Ordinal).ToArray();
        if (installed.Length == 0) return [.. all.Select(x => x.Text).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(3)];
        var order = VersionOrder.NewestFirst(ecosystem, installed);
        return [.. installed.OrderBy(x => order[x]).Take(3)];
    }

    // Package rows without using repositories or findings.
    private static Task DeleteEmptyAsync(CorfedoDbContext db, Guid tenantId, (int Ecosystem, string CanonicalName)[] packages, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlAsync($"""
            DELETE FROM intelligence.dependency_workspace_packages w
            USING unnest({packages.Select(x => x.Ecosystem).ToArray()}, {packages.Select(x => x.CanonicalName).ToArray()}) AS k(e, c)
            WHERE w."TenantId" = {tenantId} AND w."Ecosystem" = k.e AND w."CanonicalName" = k.c AND w."Repositories" = 0 AND w."Open" = 0
                AND w."Uncertain" = 0
            """, cancellationToken);

    /// <summary>
    /// Moves the repository's findings contribution to its unresolved, undismissed findings per package, or to none when it
    /// includes no build, and records the newest change of its findings it reflects. Returns whether any count changed.
    /// </summary>
    private static async Task<bool> MoveFindingsAsync(CorfedoDbContext db, Guid tenantId, long repositoryId, bool included,
        DateTimeOffset? includedAt, CancellationToken cancellationToken)
    {
        var latest = await db.VulnerabilityFindings.Where(x => x.TenantId == tenantId && x.RepositoryId == repositoryId)
            .MaxAsync(x => (DateTimeOffset?)x.ChangedAt, cancellationToken);
        var current = !included ? [] : await db.Database.SqlQuery<FindingCounts>($"""
            SELECT f."Ecosystem", f."CanonicalName" COLLATE "C" AS "CanonicalName",
                count(*) FILTER (WHERE f."Detection" = {(short)VulnerabilityDetection.Affected})::integer AS "Open",
                count(*) FILTER (WHERE f."Detection" = {(short)VulnerabilityDetection.Uncertain})::integer AS "Uncertain",
                ARRAY[count(*) FILTER (WHERE f."SeverityRank" = 0), count(*) FILTER (WHERE f."SeverityRank" = 1),
                    count(*) FILTER (WHERE f."SeverityRank" = 2), count(*) FILTER (WHERE f."SeverityRank" = 3),
                    count(*) FILTER (WHERE f."SeverityRank" = 4), count(*) FILTER (WHERE f."SeverityRank" = 5)]::integer[] AS "RankCounts"
            FROM intelligence.vulnerability_findings f
            WHERE f."TenantId" = {tenantId} AND f."RepositoryId" = {repositoryId}
                AND f."Detection" IN ({(short)VulnerabilityDetection.Affected}, {(short)VulnerabilityDetection.Uncertain}) AND f."DismissalReason" IS NULL
            GROUP BY f."Ecosystem", f."CanonicalName"
            """).ToArrayAsync(cancellationToken);
        var stored = await db.DependencyDirectoryFindings.AsNoTracking().Where(x => x.TenantId == tenantId && x.RepositoryId == repositoryId)
            .ToArrayAsync(cancellationToken);
        var before = stored.ToDictionary(x => ((int)x.Ecosystem, x.CanonicalName));
        var after = current.ToDictionary(x => (x.Ecosystem, x.CanonicalName));
        var deltas = before.Keys.Union(after.Keys).Select(key =>
        {
            var o = before.GetValueOrDefault(key);
            var n = after.GetValueOrDefault(key);
            return (Key: key, Open: (n?.Open ?? 0) - (o?.Open ?? 0), Uncertain: (n?.Uncertain ?? 0) - (o?.Uncertain ?? 0),
                Ranks: Enumerable.Range(0, 6).Select(i => (n?.RankCounts[i] ?? 0) - (o?.RankCounts[i] ?? 0)).ToArray());
        }).Where(x => x.Open != 0 || x.Uncertain != 0 || x.Ranks.Any(r => r != 0)).ToArray();
        if (latest != includedAt)
            await db.Database.ExecuteSqlAsync($"""
                UPDATE intelligence.dependency_directory_repositories SET "FindingsIncludedAt" = {latest}
                WHERE "TenantId" = {tenantId} AND "RepositoryId" = {repositoryId}
                """, cancellationToken);
        if (deltas.Length == 0) return false;

        int[] ecosystems = [.. deltas.Select(x => x.Key.Item1)];
        string[] names = [.. deltas.Select(x => x.Key.Item2)];
        int[] Rank(int i) => [.. deltas.Select(x => x.Ranks[i])];
        // Check constraints apply to a proposed insert row, so a package without a row gets one without findings first.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO intelligence.dependency_workspace_packages ("TenantId", "Ecosystem", "CanonicalName", "Name", "Repositories", "Versions", "Newest",
                "Open", "Uncertain", "RankCounts", "MaxRank")
            SELECT {tenantId}, k.e, k.c, '', 0, 0, ARRAY[]::character varying[], 0, 0, ARRAY[0, 0, 0, 0, 0, 0], -1 FROM unnest({ecosystems}, {names}) AS k(e, c)
            ON CONFLICT ("TenantId", "Ecosystem", "CanonicalName") DO NOTHING
            """, cancellationToken);
        await db.Database.ExecuteSqlAsync($"""
            UPDATE intelligence.dependency_workspace_packages w SET "Open" = w."Open" + k.o, "Uncertain" = w."Uncertain" + k.u,
                "RankCounts" = ARRAY[w."RankCounts"[1] + k.r0, w."RankCounts"[2] + k.r1, w."RankCounts"[3] + k.r2, w."RankCounts"[4] + k.r3,
                    w."RankCounts"[5] + k.r4, w."RankCounts"[6] + k.r5]
            FROM unnest({ecosystems}, {names}, {deltas.Select(x => x.Open).ToArray()}, {deltas.Select(x => x.Uncertain).ToArray()},
                {Rank(0)}, {Rank(1)}, {Rank(2)}, {Rank(3)}, {Rank(4)}, {Rank(5)}) AS k(e, c, o, u, r0, r1, r2, r3, r4, r5)
            WHERE w."TenantId" = {tenantId} AND w."Ecosystem" = k.e AND w."CanonicalName" = k.c
            """, cancellationToken);
        await db.Database.ExecuteSqlRawAsync($"""
            UPDATE intelligence.dependency_workspace_packages w SET "MaxRank" = {MaxRankSql}
            FROM unnest(@ecosystems, @names) AS k(e, c)
            WHERE w."TenantId" = @tenant AND w."Ecosystem" = k.e AND w."CanonicalName" = k.c
            """, [Tenant(tenantId), new NpgsqlParameter<int[]>("ecosystems", ecosystems), new NpgsqlParameter<string[]>("names", names)], cancellationToken);
        await DeleteEmptyAsync(db, tenantId, [.. deltas.Select(x => x.Key)], cancellationToken);

        await db.Database.ExecuteSqlAsync($"""
            DELETE FROM intelligence.dependency_directory_findings x USING unnest({ecosystems}, {names}) AS k(e, c)
            WHERE x."TenantId" = {tenantId} AND x."RepositoryId" = {repositoryId} AND x."Ecosystem" = k.e AND x."CanonicalName" = k.c
            """, cancellationToken);
        var rows = deltas.Where(x => after.ContainsKey(x.Key)).Select(x => after[x.Key]).ToArray();
        int[] Count(int i) => [.. rows.Select(x => x.RankCounts[i])];
        if (rows.Length > 0)
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO intelligence.dependency_directory_findings AS x ("TenantId", "RepositoryId", "Ecosystem", "CanonicalName", "Open", "Uncertain",
                    "RankCounts", "MaxRank")
                SELECT {tenantId}, {repositoryId}, k.e, k.c, k.o, k.u, ARRAY[k.r0, k.r1, k.r2, k.r3, k.r4, k.r5], k.m
                FROM unnest({rows.Select(x => x.Ecosystem).ToArray()}, {rows.Select(x => x.CanonicalName).ToArray()}, {rows.Select(x => x.Open).ToArray()},
                    {rows.Select(x => x.Uncertain).ToArray()}, {Count(0)}, {Count(1)}, {Count(2)}, {Count(3)}, {Count(4)}, {Count(5)},
                    {rows.Select(x => (short)Array.FindLastIndex(x.RankCounts, c => c > 0)).ToArray()}) AS k(e, c, o, u, r0, r1, r2, r3, r4, r5, m)
                """, cancellationToken);
        return true;
    }

    /// <summary>The time the recompute of a rebuild may take before it is given up.</summary>
    internal static readonly TimeSpan RecomputeDeadline = TimeSpan.FromMinutes(30);

    internal enum RebuildProgress { Regrouping, Walked, Superseded }

    /// <summary>
    /// Starts the tenant's rebuild when one is due and none runs, starts it over when it runs under another grouping version,
    /// and leaves a running one to continue. Returns whether this release continues with a rebuild; a directory a newer release
    /// grouped or rebuilds is left to it. A started rebuild has no <c>RebuildAfter</c> until its recompute ends.
    /// </summary>
    internal static async Task<bool> StartRebuildAsync(CorfedoDbContext db, JobRun job, Guid tenantId, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var directory = await LockDirectoryWaitingAsync(db, tenantId, cancellationToken);
        if (directory.Grouping > GroupingVersion || directory.RebuildGrouping > GroupingVersion) return false;
        if (directory.RebuildGrouping == GroupingVersion) return true;
        if (directory.RebuildGrouping is null && !directory.Due) return false;
        await db.Database.ExecuteSqlAsync($"""
            UPDATE intelligence.dependency_directories SET "RebuildClaimedRevision" = "RebuildRequestedRevision", "RebuildGrouping" = {GroupingVersion},
                "RebuildAfter" = NULL
            WHERE "TenantId" = {tenantId}
            """, cancellationToken);
        await job.GuardAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Regroups the next <paramref name="batchSize"/> repositories of the tenant after the rebuild's <c>RebuildAfter</c> in one
    /// transaction: their locks in ID order, the directory row waiting at most 5 s, the update of each repository with its uses
    /// regrouped, and the last ID as the new <c>RebuildAfter</c>. The recompute before the walk made the workspace rows the sums
    /// of the uses and findings rows, so each update moves them exactly. Walking <c>catalog.repositories</c> subtracts
    /// repositories without a target and includes those the directory has not seen.
    /// </summary>
    internal static async Task<RebuildProgress> RegroupBatchAsync(CorfedoDbContext db, JobRun job, Guid tenantId, int batchSize,
        CancellationToken cancellationToken)
    {
        var after = await db.DependencyDirectories.Where(x => x.TenantId == tenantId).Select(x => x.RebuildAfter).SingleAsync(cancellationToken);
        if (after is null) return RebuildProgress.Superseded;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var repositories = await RepositoryLock.AcquireNextAsync(db, tenantId, after.Value, batchSize, cancellationToken);
        var directory = await LockDirectoryWaitingAsync(db, tenantId, cancellationToken);
        if (directory.RebuildGrouping != GroupingVersion || directory.RebuildAfter != after) return RebuildProgress.Superseded;
        if (repositories.Count == 0) return RebuildProgress.Walked;
        var changed = false;
        foreach (var repositoryId in repositories)
        {
            var target = await db.Database.SqlQueryRaw<Target>(TargetSql, Parameters(tenantId, repositoryId)).SingleOrDefaultAsync(cancellationToken);
            changed |= await ApplyAsync(db, tenantId, repositoryId, target?.BuildId, true, cancellationToken);
        }
        await db.Database.ExecuteSqlAsync($"""
            UPDATE intelligence.dependency_directories SET "RebuildAfter" = {repositories[^1]}, "Revision" = "Revision" + {(changed ? 1 : 0)}
            WHERE "TenantId" = {tenantId}
            """, cancellationToken);
        await job.GuardAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return repositories.Count < batchSize ? RebuildProgress.Walked : RebuildProgress.Regrouping;
    }

    /// <summary>
    /// Finishes a rebuild that walked every repository: the grouping becomes the rebuild's, the claimed request converges, and a
    /// request that arrived during the rebuild requests it again.
    /// </summary>
    internal static async Task FinishRebuildAsync(CorfedoDbContext db, JobOperations jobs, JobRun job, Guid tenantId, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var directory = await LockDirectoryWaitingAsync(db, tenantId, cancellationToken);
        if (directory.RebuildGrouping != GroupingVersion || directory.RebuildAfter is null) return;
        await db.Database.ExecuteSqlAsync($"""
            UPDATE intelligence.dependency_directories SET "Grouping" = "RebuildGrouping", "RebuildConvergedRevision" = "RebuildClaimedRevision",
                "RebuildClaimedRevision" = NULL, "RebuildGrouping" = NULL, "RebuildAfter" = NULL
            WHERE "TenantId" = {tenantId}
            """, cancellationToken);
        if (directory.RebuildRequestedRevision > directory.RebuildClaimedRevision) await RequestRebuildAsync(db, jobs, tenantId, cancellationToken);
        await job.GuardAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Recomputes the tenant's workspace rows from the uses and findings rows in one transaction under the directory row lock,
    /// which repairs any drift of the sums, and opens the walk (<c>RebuildAfter</c> 0). Returns whether the rebuild continues
    /// with the walk; a rebuild started over under another grouping version does not. The recompute takes about 40 s at 10,000
    /// repositories, so it has a deadline of <paramref name="deadline"/> and no statement times out before it. A recompute that
    /// reaches it rolls back and records the failure on the directory row, and the walk still regroups the repositories; the
    /// caller's cancellation, which a lost lease triggers, ends it at once.
    /// </summary>
    internal static async Task<bool> RecomputeAsync(CorfedoDbContext db, JobRun job, Guid tenantId, TimeSpan deadline,
        CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(deadline);
        var timeout = db.Database.GetCommandTimeout();
        db.Database.SetCommandTimeout(TimeSpan.FromSeconds(Math.Ceiling(deadline.TotalSeconds)));
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(limit.Token);
            var directory = await LockDirectoryWaitingAsync(db, tenantId, limit.Token);
            if (directory.RebuildGrouping != GroupingVersion) return false;
            if (directory.RebuildAfter is not null) return true;
            var (next, length) = await RecomputeTenantAsync(db, tenantId, limit.Token);
            await db.Database.ExecuteSqlAsync($"""
                UPDATE intelligence.dependency_directories SET "Revision" = "Revision" + 1, "NextOrdinal" = {next}, "SetLength" = {length},
                    "RebuildAfter" = 0, "RebuildFailedAt" = NULL, "RebuildError" = NULL
                WHERE "TenantId" = {tenantId}
                """, limit.Token);
            await job.GuardAsync(db, limit.Token);
            await transaction.CommitAsync(limit.Token);
            return true;
        }
        catch (Exception) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // The deadline passed and the recompute rolled back; the failure is recorded below.
        }
        finally
        {
            db.Database.SetCommandTimeout(timeout);
        }

        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            var directory = await LockDirectoryWaitingAsync(db, tenantId, cancellationToken);
            if (directory.RebuildGrouping != GroupingVersion) return false;
            if (directory.RebuildAfter is not null) return true;
            await db.Database.ExecuteSqlAsync($"""
                UPDATE intelligence.dependency_directories SET "RebuildAfter" = 0, "RebuildFailedAt" = now(),
                    "RebuildError" = {$"The recompute passed its deadline of {deadline}."}
                WHERE "TenantId" = {tenantId}
                """, cancellationToken);
            await job.GuardAsync(db, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        return true;
    }

    // Npgsql's non-retrying EF execution strategy wraps the transient lock timeout of a query.
    internal static bool IsLockTimeout(Exception error) => error is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable }
        or InvalidOperationException { InnerException: PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable } };

    internal static async Task RequestRebuildAsync(CorfedoDbContext db, JobOperations jobs, Guid tenantId, CancellationToken cancellationToken) =>
        await jobs.RequestForTenantsAsync(db, RebuildDefinition, [tenantId], new(), null, cancellationToken);

    /// <summary>
    /// Replaces the tenant's workspace rows with sums over its uses and findings rows: packages with their sets, each in the
    /// form its size calls for, over the ordinals the repositories hold; versions with the smallest name and its uses; findings
    /// counts; and versions, names and newest versions as the update computes them. Returns the lowest free ordinal and the set
    /// length the ordinals need.
    /// </summary>
    private static async Task<(int Next, int Length)> RecomputeTenantAsync(CorfedoDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlAsync($"""DELETE FROM intelligence.dependency_workspace_versions WHERE "TenantId" = {tenantId}""", cancellationToken);
        await db.Database.ExecuteSqlAsync($"""DELETE FROM intelligence.dependency_workspace_packages WHERE "TenantId" = {tenantId}""", cancellationToken);
        var next = await FreeOrdinalAsync(db, tenantId, 0, cancellationToken);
        var highest = await db.Database.SqlQuery<int>($"""
            SELECT coalesce(max("Ordinal"), -1) AS "Value" FROM intelligence.dependency_directory_repositories WHERE "TenantId" = {tenantId}
            """).SingleAsync(cancellationToken);
        var length = DirectorySets.LengthFor(highest + 1);

        await db.Database.ExecuteSqlRawAsync($"""
            INSERT INTO intelligence.dependency_workspace_packages ("TenantId", "Ecosystem", "CanonicalName", "Name", "Members", "MemberBits",
                "Repositories", "Versions", "Newest", "Open", "Uncertain", "RankCounts", "MaxRank")
            SELECT @tenant, s."Ecosystem", s."CanonicalName", '', CASE WHEN s.n <= {DirectorySets.SparseLimit} THEN s.members END,
                CASE WHEN s.n > {DirectorySets.SparseLimit} THEN (SELECT bit_or(set_bit(repeat('0', @length)::varbit, m, 1)) FROM unnest(s.members) m) END,
                s.n, 0, ARRAY[]::character varying[], 0, 0, ARRAY[0, 0, 0, 0, 0, 0], -1
            FROM (SELECT u."Ecosystem", u."CanonicalName", array_agg(DISTINCT d."Ordinal" ORDER BY d."Ordinal") AS members, count(DISTINCT d."Ordinal")::integer AS n
                FROM intelligence.dependency_directory_uses u
                JOIN intelligence.dependency_directory_repositories d ON d."TenantId" = u."TenantId" AND d."RepositoryId" = u."RepositoryId"
                WHERE u."TenantId" = @tenant GROUP BY u."Ecosystem", u."CanonicalName") s
            """, [.. Parameters(tenantId, null), new NpgsqlParameter<int>("length", length)], cancellationToken);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO intelligence.dependency_workspace_versions ("TenantId", "Ecosystem", "CanonicalName", "Origin", "Text", "Name", "NameUses", "Repositories")
            SELECT "TenantId", "Ecosystem", "CanonicalName", "Origin", "Text", min("Name"), (array_agg(n ORDER BY "Name"))[1], sum(n)
            FROM (SELECT "TenantId", "Ecosystem", "CanonicalName", "Origin", "Text", "Name", count(*)::integer AS n
                FROM intelligence.dependency_directory_uses WHERE "TenantId" = {tenantId}
                GROUP BY "TenantId", "Ecosystem", "CanonicalName", "Origin", "Text", "Name") g
            GROUP BY "TenantId", "Ecosystem", "CanonicalName", "Origin", "Text"
            ORDER BY "Ecosystem", "CanonicalName", "Origin", "Text"
            """, cancellationToken);

        await db.Database.ExecuteSqlRawAsync($"""
            INSERT INTO intelligence.dependency_workspace_packages AS w ("TenantId", "Ecosystem", "CanonicalName", "Name", "Repositories", "Versions",
                "Newest", "Open", "Uncertain", "RankCounts", "MaxRank")
            SELECT x."TenantId", x."Ecosystem", x."CanonicalName", '', 0, 0, ARRAY[]::character varying[], x."Open", x."Uncertain", x."RankCounts", {MaxRankSql}
            FROM (SELECT "TenantId", "Ecosystem", "CanonicalName", sum("Open")::integer AS "Open", sum("Uncertain")::integer AS "Uncertain",
                    ARRAY[sum("RankCounts"[1]), sum("RankCounts"[2]), sum("RankCounts"[3]), sum("RankCounts"[4]), sum("RankCounts"[5]),
                        sum("RankCounts"[6])]::integer[] AS "RankCounts"
                FROM intelligence.dependency_directory_findings WHERE "TenantId" = @tenant GROUP BY "TenantId", "Ecosystem", "CanonicalName") x
            ON CONFLICT ("TenantId", "Ecosystem", "CanonicalName") DO UPDATE SET "Open" = excluded."Open", "Uncertain" = excluded."Uncertain",
                "RankCounts" = excluded."RankCounts", "MaxRank" = excluded."MaxRank"
            """, Parameters(tenantId, null), cancellationToken);

        // Versions, names and newest versions as the update computes them, a batch of packages at a time.
        (int Ecosystem, string CanonicalName) after = (-1, "");
        while (true)
        {
            var batch = await db.Database.SqlQuery<PackageKey>($"""
                SELECT "Ecosystem", "CanonicalName" FROM intelligence.dependency_workspace_packages
                WHERE "TenantId" = {tenantId} AND ("Ecosystem", "CanonicalName") > ({after.Ecosystem}, {after.CanonicalName})
                ORDER BY "Ecosystem", "CanonicalName" LIMIT {RefreshBatch}
                """).ToArrayAsync(cancellationToken);
            if (batch.Length == 0) return (next, length);
            await RefreshAsync(db, tenantId, [.. batch.Select(x => (x.Ecosystem, x.CanonicalName))], cancellationToken);
            after = (batch[^1].Ecosystem, batch[^1].CanonicalName);
        }
    }

    private const int RefreshBatch = 5000;

    // The highest severity rank with a count in "RankCounts", -1 without.
    private const string MaxRankSql = """
        CASE WHEN "RankCounts"[6] > 0 THEN 5 WHEN "RankCounts"[5] > 0 THEN 4 WHEN "RankCounts"[4] > 0 THEN 3 WHEN "RankCounts"[3] > 0 THEN 2
            WHEN "RankCounts"[2] > 0 THEN 1 WHEN "RankCounts"[1] > 0 THEN 0 ELSE -1 END
        """;

    private static NpgsqlParameter Tenant(Guid tenantId) => new NpgsqlParameter<Guid>("tenant", tenantId);

    private static NpgsqlParameter[] Parameters(Guid? tenantId, long? repositoryId) =>
    [
        new("tenant", NpgsqlDbType.Uuid) { Value = (object?)tenantId ?? DBNull.Value },
        new("repository", NpgsqlDbType.Bigint) { Value = (object?)repositoryId ?? DBNull.Value }
    ];

    private static NpgsqlParameter[] SetParameters(Guid tenantId, int ordinal, (int Ecosystem, string CanonicalName)[] packages) =>
    [
        Tenant(tenantId), new NpgsqlParameter<int>("ordinal", ordinal), new NpgsqlParameter<int[]>("ecosystems", [.. packages.Select(x => x.Ecosystem)]),
        new NpgsqlParameter<string[]>("names", [.. packages.Select(x => x.CanonicalName)])
    ];
}

/// <summary>
/// Updates one repository's contribution to its tenant's package directory. An update that cannot get the tenant's directory
/// row while a rebuild's recompute holds it requests itself again and completes: the request merges into the running job,
/// which runs once more after the debounce without counting a failed attempt.
/// </summary>
public sealed class PackageDirectoryExecutor(CorfedoDbContext db, JobOperations jobs) : IJobHandler<UpdatePackageDirectory>
{
    public async ValueTask<JobDisposition> RunAsync(UpdatePackageDirectory args, JobRun run, CancellationToken cancellationToken)
    {
        var tenantId = run.Tenant();
        try
        {
            await PackageDirectoryRollup.UpdateAsync(db, run, tenantId, args.RepositoryId, cancellationToken);
        }
        catch (Exception error) when (PackageDirectoryRollup.IsLockTimeout(error))
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await PackageDirectoryRollup.RequestAsync(db, jobs, tenantId, args.RepositoryId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        return JobResult.Completed;
    }
}

/// <summary>
/// Rebuilds a tenant's package directory when an operator requested it or its grouping version is older than this release's.
/// It recomputes the workspace rows in one transaction, then regroups every repository's uses in batches of
/// <see cref="BatchSize"/> repositories that commit separately and record how far they got, so a restart, a lost lease or a
/// lock timeout continues after the last committed step. Updates of single repositories run between the batches. A run that
/// cannot get the directory row within 5 s requests itself again and completes.
/// </summary>
public sealed class PackageDirectoryRebuildExecutor(CorfedoDbContext db, JobOperations jobs) : IJobHandler<RebuildPackageDirectory>
{
    public const int BatchSize = 50;

    public async ValueTask<JobDisposition> RunAsync(RebuildPackageDirectory args, JobRun run, CancellationToken cancellationToken)
    {
        var tenantId = run.Tenant();
        try
        {
            if (!await PackageDirectoryRollup.StartRebuildAsync(db, run, tenantId, cancellationToken)
                || !await PackageDirectoryRollup.RecomputeAsync(db, run, tenantId, PackageDirectoryRollup.RecomputeDeadline, cancellationToken))
                return JobResult.Completed;
            PackageDirectoryRollup.RebuildProgress progress;
            do progress = await PackageDirectoryRollup.RegroupBatchAsync(db, run, tenantId, BatchSize, cancellationToken);
            while (progress == PackageDirectoryRollup.RebuildProgress.Regrouping);
            if (progress == PackageDirectoryRollup.RebuildProgress.Walked) await PackageDirectoryRollup.FinishRebuildAsync(db, jobs, run, tenantId, cancellationToken);
        }
        catch (Exception error) when (PackageDirectoryRollup.IsLockTimeout(error))
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await PackageDirectoryRollup.RequestRebuildAsync(db, jobs, tenantId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        return JobResult.Completed;
    }
}

/// <summary>
/// Requests the directory update of repositories of active tenants whose included build differs from their target and whose
/// findings changed since they were included, and the rebuild of active tenants' directories that an operator requested,
/// that an older grouping version built, or whose rebuild has not finished. Selection crosses tenants explicitly and walks
/// the repositories in RepositoryId order, one bounded batch and one transaction at a time. Repositories gone from their
/// forge or restored are found here; nothing else requests them.
/// </summary>
public sealed class PackageDirectoryReconciliationExecutor(CorfedoDbContext db, JobOperations jobs) : IJobHandler<ReconcilePackageDirectory>
{
    public const int BatchSize = 1000;

    private sealed record StaleRepository
    {
        public Guid TenantId { get; init; }
        public long RepositoryId { get; init; }
    }

    private static readonly string StaleSql = $"""
        SELECT r."TenantId", r."RepositoryId"
        FROM catalog.repositories r
        JOIN identity.tenants n ON n."TenantId" = r."TenantId" AND n."State" = {(int)TenantState.Active}
        LEFT JOIN ({PackageDirectoryRollup.TargetSql}) t ON t."TenantId" = r."TenantId" AND t."RepositoryId" = r."RepositoryId"
        LEFT JOIN intelligence.dependency_directory_repositories d ON d."TenantId" = r."TenantId" AND d."RepositoryId" = r."RepositoryId"
        WHERE r."RepositoryId" > @after AND (t."BuildId" IS DISTINCT FROM d."IncludedBuildId"
            OR d."RepositoryId" IS NOT NULL AND d."FindingsIncludedAt" IS DISTINCT FROM (SELECT max(f."ChangedAt") FROM intelligence.vulnerability_findings f
                WHERE f."TenantId" = r."TenantId" AND f."RepositoryId" = r."RepositoryId"))
        ORDER BY r."RepositoryId"
        LIMIT {BatchSize}
        """;

    private static readonly string RebuildSql = $"""
        SELECT x."TenantId" AS "Value"
        FROM intelligence.dependency_directories x
        JOIN identity.tenants n ON n."TenantId" = x."TenantId" AND n."State" = {(int)TenantState.Active}
        WHERE x."RebuildRequestedRevision" > x."RebuildConvergedRevision" OR x."Grouping" < {PackageDirectoryRollup.GroupingVersion}
            OR x."RebuildGrouping" IS NOT NULL
        """;

    public async ValueTask<JobDisposition> RunAsync(ReconcilePackageDirectory args, JobRun run, CancellationToken cancellationToken)
    {
        var rebuilds = await db.Database.SqlQueryRaw<Guid>(RebuildSql).ToArrayAsync(cancellationToken);
        if (rebuilds.Length > 0)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await jobs.RequestForTenantsAsync(db, PackageDirectoryRollup.RebuildDefinition, rebuilds, new(), null, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        var after = 0L;
        while (true)
        {
            var repositories = await db.Database.SqlQueryRaw<StaleRepository>(StaleSql,
                new NpgsqlParameter("tenant", NpgsqlDbType.Uuid) { Value = DBNull.Value }, new NpgsqlParameter("repository", NpgsqlDbType.Bigint) { Value = DBNull.Value },
                new NpgsqlParameter<long>("after", after)).ToArrayAsync(cancellationToken);
            if (repositories.Length == 0) return JobResult.Completed;
            await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
            {
                foreach (var x in repositories) await PackageDirectoryRollup.RequestAsync(db, jobs, x.TenantId, x.RepositoryId, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            if (repositories.Length < BatchSize) return JobResult.Completed;
            after = repositories[^1].RepositoryId;
        }
    }
}
