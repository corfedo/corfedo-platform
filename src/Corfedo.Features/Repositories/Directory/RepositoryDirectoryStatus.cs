using Corfedo.Contracts.Repositories;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Features.Repositories.Directory;

/// <summary>
/// Repository status from the publication's serving build, whether search nodes serve it, and the current build (the build of the desired
/// generation); the state of the current build while it is not the serving one, with the phase of its current attempt. The rules are listed
/// in the repositories and code flow. Both are computed in SQL so the repository directory filters by them in the same query that pages.
/// </summary>
internal static class RepositoryDirectoryStatus
{
    public record Row
    {
        public long RepositoryId { get; init; }
        public int Status { get; init; }
        public int? Build { get; init; }
        public int? Phase { get; init; }
        public Guid? ServingBuildId { get; init; }
        public string? PublishedCommit { get; init; }
        public DateTimeOffset? PublishedCommitDate { get; init; }
        public string? PublishedRef { get; init; }
        public DateTimeOffset? PublishedAt { get; init; }
        public DateTimeOffset? LastCheckedAt { get; init; }
        public string? LastSeenCommit { get; init; }
        public int? LastCheckFailure { get; init; }
        public DateTimeOffset? LastCheckFailedAt { get; init; }
        public bool FailedAtLatestCommit { get; init; }
        public DateTimeOffset? GoneSince { get; init; }
        public bool IndexingEnabled { get; init; }
    }

    // A current build is preparing while it is pending, running, or accepted but not yet serving.
    private static readonly string Preparing = $"""
        (c."State" IN ({(int)IndexBuildState.Pending}, {(int)IndexBuildState.Running})
            OR (c."State" = {(int)IndexBuildState.Accepted} AND p."ServingBuildId" IS DISTINCT FROM c."BuildId"))
        """;
    // The status of the repository (r) from its publication (p), its reconciliation (q) and its current build (c), whether indexing is on or
    // off. A published repository is unavailable while reconciliation finds no search node ready to serve its serving build; without a
    // publication, a build preparing or failed counts only while indexing is on.
    internal static readonly string Status = $"""
        CASE WHEN p."ServingBuildId" IS NOT NULL THEN CASE WHEN q."Outcome" = {(int)ReconciliationOutcome.Unavailable}
                THEN {(int)RepositoryStatus.Unavailable} ELSE {(int)RepositoryStatus.Searchable} END
            WHEN NOT r."IndexingEnabled" THEN {(int)RepositoryStatus.NotIndexed}
            WHEN {Preparing} THEN {(int)RepositoryStatus.Indexing}
            WHEN c."State" = {(int)IndexBuildState.Failed} THEN {(int)RepositoryStatus.Failed}
            ELSE {(int)RepositoryStatus.NotIndexed} END
        """;
    // The state of the current build while it is not the serving one; none while indexing is turned off.
    internal static readonly string Build = $"""
        CASE WHEN NOT r."IndexingEnabled" THEN NULL
            WHEN {Preparing} THEN {(int)RepositoryBuildState.InProgress}
            WHEN c."State" = {(int)IndexBuildState.Failed} THEN {(int)RepositoryBuildState.Failed} END
        """;
    private static readonly string Phase = $"""
        CASE WHEN NOT r."IndexingEnabled" OR NOT COALESCE({Preparing}, false) THEN NULL
            WHEN c."State" = {(int)IndexBuildState.Accepted} THEN {(int)RepositoryIndexingPhase.Publishing}
            WHEN c."State" = {(int)IndexBuildState.Running} THEN CASE a."Phase"
                WHEN {(int)BuildPhase.Fetching} THEN {(int)RepositoryIndexingPhase.Fetching}
                WHEN {(int)BuildPhase.Extracting} THEN {(int)RepositoryIndexingPhase.Extracting}
                WHEN {(int)BuildPhase.Indexing} THEN {(int)RepositoryIndexingPhase.Indexing}
                WHEN {(int)BuildPhase.Uploading} THEN {(int)RepositoryIndexingPhase.Uploading}
                WHEN {(int)BuildPhase.Reporting} THEN {(int)RepositoryIndexingPhase.Reporting}
                ELSE {(int)RepositoryIndexingPhase.Queued} END
            ELSE {(int)RepositoryIndexingPhase.Queued} END
        """;
    private static readonly string Source = $"""
        FROM catalog.repositories r
        LEFT JOIN indexing.builds c ON c."RepositoryId" = r."RepositoryId" AND c."Generation" = r."DesiredGeneration"
        LEFT JOIN indexing.build_attempts a ON a."BuildId" = c."BuildId" AND a."AttemptNumber" = c."CurrentAttemptNumber"
            AND c."State" = {(int)IndexBuildState.Running}
        LEFT JOIN serving.repository_publications p ON p."TenantId" = r."TenantId" AND p."RepositoryId" = r."RepositoryId"
        LEFT JOIN serving.repository_reconciliation q ON q."TenantId" = r."TenantId" AND q."RepositoryId" = r."RepositoryId"
        """;
    /// <summary>The condition selecting the tenant's active repositories (<c>r</c>), with the tenant as <c>@tenant</c>.</summary>
    internal static readonly string Active = $"""r."TenantId" = @tenant AND r."Lifecycle" = {(int)RepositoryLifecycle.Active}""";

    /// <summary>
    /// The columns of <see cref="Row"/> and the joins they read: the repository is <c>r</c> and its publication <c>p</c>. Statements hold
    /// enum constants only; values are parameters.
    /// </summary>
    internal static readonly string Select = $"""
        SELECT r."RepositoryId", {Status} AS "Status", {Build} AS "Build", {Phase} AS "Phase", p."ServingBuildId", s."PinnedCommit" AS "PublishedCommit",
            p."ServingCommittedAt" AS "PublishedCommitDate", s."RefSelector" AS "PublishedRef", p."PublishedAt", r."LastCheckedAt", r."LastSeenCommit",
            r."LastCheckFailure", r."LastCheckFailedAt",
            COALESCE(c."State" = {(int)IndexBuildState.Failed} AND c."PinnedCommit" = r."LastSeenCommit", false) AS "FailedAtLatestCommit",
            r."GoneSince", r."IndexingEnabled"
        """;
    internal static readonly string From = $"""
        {Source}
        LEFT JOIN indexing.builds s ON s."BuildId" = p."ServingBuildId"
        """;
    private static readonly string Rows = $"""{Select} {From} WHERE {Active} AND r."RepositoryId" = ANY(@repositories)""";
    // Gone repositories are counted apart, under GoneStatus without a build state.
    private static readonly string Counts = $"""
        SELECT CASE WHEN r."GoneSince" IS NOT NULL THEN {GoneStatus} ELSE {Status} END AS "Status",
            CASE WHEN r."GoneSince" IS NULL THEN {Build} END AS "Build", r."IndexingEnabled", count(*) AS "Repositories" {Source}
        WHERE {Active} AND r."RepositoryId" = ANY(@repositories) GROUP BY 1, 2, 3
        """;
    public const int GoneStatus = -1;

    /// <summary>The current build of a status row while it is not the serving one.</summary>
    public static RepositoryBuild? CurrentBuild(Row row) => row.Build is { } state
        ? new() { State = (RepositoryBuildState)state, Phase = (RepositoryIndexingPhase?)row.Phase } : null;

    /// <summary>Status rows of the active repositories among <paramref name="repositories"/>.</summary>
    public static async Task<Dictionary<long, Row>> ReadAsync(CorfedoDbContext db, Guid tenantId, long[] repositories, CancellationToken cancellationToken)
    {
        if (repositories.Length == 0) return [];
        var rows = await db.Database.SqlQueryRaw<Row>(Rows, new NpgsqlParameter("tenant", tenantId), new NpgsqlParameter("repositories", repositories))
            .ToArrayAsync(cancellationToken);
        return rows.ToDictionary(x => x.RepositoryId);
    }

    public sealed record Count
    {
        public int Status { get; init; }
        public int? Build { get; init; }
        public bool IndexingEnabled { get; init; }
        public long Repositories { get; init; }
    }

    /// <summary>
    /// How many of the active repositories among <paramref name="repositories"/> are in each status and build state, gone ones under
    /// <see cref="GoneStatus"/>.
    /// </summary>
    public static async Task<Count[]> CountAsync(CorfedoDbContext db, Guid tenantId, long[] repositories, CancellationToken cancellationToken) =>
        repositories.Length == 0 ? [] : await db.Database.SqlQueryRaw<Count>(Counts, new NpgsqlParameter("tenant", tenantId),
            new NpgsqlParameter("repositories", repositories)).ToArrayAsync(cancellationToken);
}
