using Corfedo.Contracts.Dependencies;
using Corfedo.Data.Context;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Evidence = Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Intelligence.Dependencies.Packages;

/// <summary>
/// The coverage a cross-repository dependency answer states (<see cref="DependencyCoverage"/>): the repositories analysed, the
/// others by state (<see cref="DependencyStates"/>), and the gaps the directory stores for the analysed repositories
/// (<see cref="DependencyGaps"/>), of one ecosystem or of all.
/// </summary>
internal static class DependencyCoverageRead
{
    private sealed record StateCount
    {
        public int State { get; init; }
        public long Repositories { get; init; }
    }

    private sealed record GapTotal
    {
        public Evidence.DependencyEcosystem Ecosystem { get; init; }
        public Evidence.DependencyCoverageGap Kind { get; init; }
        public long Files { get; init; }
        public long Repositories { get; init; }
    }

    /// <summary>The coverage over the scope's repositories.</summary>
    public static async Task<DependencyCoverage> OfScopeAsync(CorfedoDbContext db, DependencyScope scope, DependencyEcosystem? ecosystem,
        CancellationToken cancellationToken)
    {
        long[] analysed = [.. scope.Repositories.Values.Where(x => x.Applied).Select(x => x.RepositoryId)];
        var gaps = analysed.Length == 0 ? [] : await db.Database.SqlQueryRaw<GapTotal>(ScopeGapsSql, new NpgsqlParameter<Guid>("tenant", scope.TenantId),
            new NpgsqlParameter<long[]>("ids", analysed), Ecosystem(ecosystem)).ToArrayAsync(cancellationToken);
        return Coverage(analysed.Length, scope.NotAnalysed, gaps, ecosystem);
    }

    /// <summary>The coverage over every active repository of the tenant, for a caller who may read them all.</summary>
    public static async Task<DependencyCoverage> OfTenantAsync(CorfedoDbContext db, Guid tenantId, DependencyEcosystem? ecosystem,
        CancellationToken cancellationToken)
    {
        var states = await db.Database.SqlQueryRaw<StateCount>(TenantStatesSql, new NpgsqlParameter<Guid>("tenant", tenantId)).ToArrayAsync(cancellationToken);
        var gaps = await db.Database.SqlQueryRaw<GapTotal>(TenantGapsSql, new NpgsqlParameter<Guid>("tenant", tenantId), Ecosystem(ecosystem))
            .ToArrayAsync(cancellationToken);
        var applied = (int)DependencyCoverageState.Scanned;
        return Coverage(states.Where(x => x.State == applied).Sum(x => x.Repositories),
            [.. states.Where(x => x.State != applied).OrderBy(x => x.State)
                .Select(x => new DependencyStateCount { State = (DependencyCoverageState)x.State, Repositories = x.Repositories })], gaps, ecosystem);
    }

    private static DependencyCoverage Coverage(long analysed, IReadOnlyList<DependencyStateCount> notAnalysed, GapTotal[] gaps, DependencyEcosystem? ecosystem) => new()
    {
        Analysed = analysed, NotAnalysed = notAnalysed,
        Gaps = [.. gaps.OrderBy(x => x.Ecosystem).ThenBy(x => x.Kind).Select(x => new DependencyCoverageGapCount
        {
            Ecosystem = (DependencyEcosystem)x.Ecosystem, Kind = (DependencyCoverageGap)x.Kind, Files = x.Files, Repositories = x.Repositories
        })],
        TransitiveNotRecorded = ecosystem is { } value && PackageEcosystems.Of((Evidence.DependencyEcosystem)value).TransitiveNotRecorded ? [value] : []
    };

    private static NpgsqlParameter Ecosystem(DependencyEcosystem? ecosystem) =>
        new("ecosystem", NpgsqlTypes.NpgsqlDbType.Integer) { Value = ecosystem is { } value ? (int)value : DBNull.Value };

    private const string GapColumns = """g."Ecosystem", g."Kind", sum(g."Files")::bigint AS "Files", count(*)::bigint AS "Repositories" """;

    private const string ScopeGapsSql = $"""
        SELECT {GapColumns}
        FROM intelligence.dependency_directory_gaps g
        WHERE g."TenantId" = @tenant AND g."RepositoryId" = ANY(@ids) AND (@ecosystem::integer IS NULL OR g."Ecosystem" = @ecosystem)
        GROUP BY g."Ecosystem", g."Kind"
        """;

    private const string TenantGapsSql = $"""
        SELECT {GapColumns}
        FROM intelligence.dependency_directory_gaps g
        WHERE g."TenantId" = @tenant AND (@ecosystem::integer IS NULL OR g."Ecosystem" = @ecosystem)
        GROUP BY g."Ecosystem", g."Kind"
        """;

    // Active repositories not gone from their forge, as the scope counts them.
    private static readonly string TenantStatesSql = $"""
        SELECT {DependencyStates.State} AS "State", count(*)::bigint AS "Repositories"
        FROM catalog.repositories r
        {DependencyStates.Joins}
        WHERE r."TenantId" = @tenant AND r."Lifecycle" = {(int)Corfedo.Data.Entities.Catalog.RepositoryLifecycle.Active} AND r."GoneSince" IS NULL
        GROUP BY 1
        """;
}
