using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Evidence = Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Intelligence.Dependencies;

/// <summary>A permitted repository with the dependency coverage of its serving build.</summary>
internal sealed record ScopedRepository
{
    public required long RepositoryId { get; init; }
    public required string Name { get; init; }
    public required RepositoryPermissions Permissions { get; init; }
    public Guid? ServingBuildId { get; init; }
    // An applied projection is Scanned here; DependencyScope.UnparsedFilesAsync tells Partial apart.
    public required DependencyCoverageState State { get; init; }
    // The repository's ordinal in the package directory's sets while the directory includes one of its builds.
    public int? Ordinal { get; init; }

    public bool Applied => State is DependencyCoverageState.Scanned or DependencyCoverageState.Partial;
}

/// <summary>
/// The repositories a cross-repository dependency read may use: the permitted repositories and their serving builds'
/// coverage. Every count, page and traversal is restricted to the applied serving builds, so hidden repositories never
/// contribute. The revision digests the (repository, serving build, state) triples; a cursor from another revision is
/// stale.
/// </summary>
internal sealed class DependencyScope
{
    public required Guid TenantId { get; init; }
    public required IReadOnlyDictionary<long, ScopedRepository> Repositories { get; init; }
    // Applied serving builds in ascending order.
    public required Guid[] Builds { get; init; }
    public required IReadOnlyDictionary<Guid, ScopedRepository> ByBuild { get; init; }
    public required string Revision { get; init; }

    /// <summary>Repositories without an applied projection, per coverage state in state order.</summary>
    public IReadOnlyList<DependencyStateCount> NotAnalysed =>
        [.. Repositories.Values.Where(x => !x.Applied).GroupBy(x => x.State).OrderBy(g => g.Key)
            .Select(g => new DependencyStateCount { State = g.Key, Repositories = g.LongCount() })];

    private sealed record StateRow
    {
        public long RepositoryId { get; init; }
        public Guid? ServingBuildId { get; init; }
        public int State { get; init; }
        public bool Gone { get; init; }
        public int? Ordinal { get; init; }
    }

    private sealed record UnparsedRow
    {
        public long RepositoryId { get; init; }
        public long Files { get; init; }
    }

    /// <summary>
    /// The permitted repositories with <paramref name="required"/>, optionally only <paramref name="only"/>, without those gone from their
    /// forge unless <paramref name="only"/> names one, and their coverage
    /// states (<see cref="DependencyStates"/>: not indexed, disabled, pending, failed, scanned), except that an applied
    /// projection with unparsed files is Scanned here: files are counted only for the repositories a response shows.
    /// </summary>
    public static async Task<DependencyScope> LoadAsync(CorfedoDbContext db, IApplicationAccess access, Guid tenantId, RepositoryPermissions required,
        CancellationToken cancellationToken, long? only = null)
    {
        var permitted = access.Repositories(required);
        if (only is { } id) permitted = permitted.Where(x => x.RepositoryId == id);
        var visible = await permitted.Select(x => new { x.RepositoryId, x.Name, x.Permissions }).ToArrayAsync(cancellationToken);
        long[] ids = [.. visible.Select(x => x.RepositoryId)];
        var rows = ids.Length == 0 ? [] : await db.Database.SqlQueryRaw<StateRow>(StatesSql,
            new NpgsqlParameter<Guid>("tenant", tenantId), new NpgsqlParameter<long[]>("ids", ids)).ToArrayAsync(cancellationToken);
        var states = rows.ToDictionary(x => x.RepositoryId);
        // A repository gone from its forge takes part only when it is the one requested.
        var repositories = visible.Where(x => only is not null || !states[x.RepositoryId].Gone).ToDictionary(x => x.RepositoryId, x => new ScopedRepository
        {
            RepositoryId = x.RepositoryId, Name = x.Name, Permissions = x.Permissions, ServingBuildId = states[x.RepositoryId].ServingBuildId,
            State = (DependencyCoverageState)states[x.RepositoryId].State, Ordinal = states[x.RepositoryId].Ordinal
        });
        var applied = repositories.Values.Where(x => x.Applied).ToDictionary(x => x.ServingBuildId!.Value);
        return new()
        {
            TenantId = tenantId, Repositories = repositories, Builds = [.. applied.Keys.Order()], ByBuild = applied,
            Revision = Digest(repositories.Values.OrderBy(x => x.RepositoryId).Select(x =>
                $"{x.RepositoryId.ToString(CultureInfo.InvariantCulture)}:{x.ServingBuildId}:{(int)x.State}"))
        };
    }

    private static readonly string StatesSql = $"""
        SELECT u."RepositoryId", p."ServingBuildId", {DependencyStates.State} AS "State",
            COALESCE(r."GoneSince" IS NOT NULL, false) AS "Gone", d."Ordinal"
        FROM unnest(@ids) AS u("RepositoryId")
        LEFT JOIN catalog.repositories r ON r."TenantId" = @tenant AND r."RepositoryId" = u."RepositoryId"
        {DependencyStates.Joins}
        LEFT JOIN intelligence.dependency_directory_repositories d ON d."TenantId" = @tenant AND d."RepositoryId" = u."RepositoryId"
        """;

    /// <summary>
    /// The files of the repositories' applied serving builds that were not parsed; a repository with any is Partial.
    /// Repositories without unparsed files are absent.
    /// </summary>
    public async Task<Dictionary<long, long>> UnparsedFilesAsync(CorfedoDbContext db, IEnumerable<long> repositories, CancellationToken cancellationToken)
    {
        Guid[] builds = [.. repositories.Distinct().Select(x => Repositories[x]).Where(x => x.Applied).Select(x => x.ServingBuildId!.Value)];
        if (builds.Length == 0) return [];
        return (await db.Database.SqlQuery<UnparsedRow>($"""
            SELECT f."RepositoryId", count(*) AS "Files" FROM intelligence.dependency_files f
            WHERE f."TenantId" = {TenantId} AND f."BuildId" = ANY({builds}) AND f."Outcome" <> {(int)Evidence.DependencyFileOutcome.Parsed}
            GROUP BY f."RepositoryId"
            """).ToArrayAsync(cancellationToken)).ToDictionary(x => x.RepositoryId, x => x.Files);
    }

    /// <summary>Fails with Conflict when a cursor carries another revision.</summary>
    public static void Check(string? expected, string current, string message)
    {
        if (expected is not null && expected != current) throw new OperationFailure(FailureCode.Conflict, message);
    }

    private static string Digest(IEnumerable<string> lines)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines)));
        return Base64Url.EncodeToString(hash.AsSpan(0, 16));
    }
}

/// <summary>
/// The whole-request deadline of the cross-repository dependency reads: every query and the in-memory traversal run
/// under one linked token, and expiry fails the request instead of returning partial results.
/// </summary>
internal static class DependencyDeadline
{
    public static readonly TimeSpan Read = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan Completion = TimeSpan.FromSeconds(1);

    public static async ValueTask<T> RunAsync<T>(TimeSpan limit, CancellationToken cancellationToken, Func<CancellationToken, Task<T>> work)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(limit);
        try
        {
            return await work(deadline.Token);
        }
        catch (Exception exception) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested
            && exception is OperationCanceledException or Npgsql.NpgsqlException or InvalidOperationException)
        {
            throw new OperationFailure(FailureCode.DeadlineExceeded, "The read did not finish within its deadline. Narrow the request and retry.");
        }
    }
}
