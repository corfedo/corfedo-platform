using Corfedo.Data.Context;
using Corfedo.Data.Entities.Intelligence;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Intelligence.Vulnerabilities.Reads;

/// <summary>
/// Reads of declared ranges' partial overlaps (<see cref="VulnerabilityRangeOverlap"/>): the number of advisory groups that
/// affect some but not every version a range admits, per range subject. A range subject with no finding and no overlap is
/// clear of every active group.
/// </summary>
internal static class RangeOverlaps
{
    /// <summary>The overlapping groups of a repository's range subjects, by (ecosystem, canonical name, file, range); only the names given.</summary>
    public static async Task<Dictionary<(DependencyEcosystem, string, string, string), long>> OfRepositoryAsync(CorfedoDbContext db, long repositoryId,
        IReadOnlyCollection<string>? names, CancellationToken cancellationToken)
    {
        var rows = db.VulnerabilityRangeOverlaps.AsNoTracking().Where(x => x.RepositoryId == repositoryId);
        if (names is not null)
        {
            string[] selected = [.. names];
            rows = rows.Where(x => selected.Contains(x.CanonicalName));
        }
        return (await rows.Select(x => new { x.Ecosystem, x.CanonicalName, x.ManifestPath, x.Subject }).ToArrayAsync(cancellationToken))
            .GroupBy(x => (x.Ecosystem, x.CanonicalName, x.ManifestPath, x.Subject)).ToDictionary(x => x.Key, x => x.LongCount());
    }

    /// <summary>The overlapping groups of one package's range subjects in the repositories, by (repository, file, range).</summary>
    public static async Task<Dictionary<(long, string, string), long>> OfPackageAsync(CorfedoDbContext db, IReadOnlyCollection<long> repositories,
        DependencyEcosystem ecosystem, string canonicalName, CancellationToken cancellationToken)
    {
        long[] ids = [.. repositories];
        if (ids.Length == 0) return [];
        return (await db.VulnerabilityRangeOverlaps.AsNoTracking()
                .Where(x => ids.Contains(x.RepositoryId) && x.Ecosystem == ecosystem && x.CanonicalName == canonicalName)
                .Select(x => new { x.RepositoryId, x.ManifestPath, x.Subject }).ToArrayAsync(cancellationToken))
            .GroupBy(x => (x.RepositoryId, x.ManifestPath, x.Subject)).ToDictionary(x => x.Key, x => x.LongCount());
    }

    /// <summary>The range subjects of a repository with an overlapping group, per ecosystem.</summary>
    public static async Task<Dictionary<DependencyEcosystem, long>> CountAsync(CorfedoDbContext db, long repositoryId, CancellationToken cancellationToken) =>
        (await db.VulnerabilityRangeOverlaps.AsNoTracking().Where(x => x.RepositoryId == repositoryId)
            .Select(x => new { x.Ecosystem, x.IdentityHash }).Distinct().ToArrayAsync(cancellationToken))
        .GroupBy(x => x.Ecosystem).ToDictionary(x => x.Key, x => x.LongCount());
}
