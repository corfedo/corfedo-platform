using Corfedo.Contracts.Search;
using Corfedo.Data.Context;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Prompts;

/// <summary>Repositories' canonical names (forge host and path prefix, "/", current name), the form agent tools take and return.</summary>
internal static class CanonicalNames
{
    /// <summary>The canonical names of the tenant's repositories among <paramref name="repositories"/>; removed repositories are absent.</summary>
    public static async Task<Dictionary<long, string>> ReadAsync(CorfedoDbContext db, IEnumerable<long> repositories, CancellationToken cancellationToken)
    {
        long[] ids = [.. repositories.Distinct()];
        if (ids.Length == 0) return [];
        return (await db.Repositories.AsNoTracking().Where(x => ids.Contains(x.RepositoryId)).Select(x => new { x.RepositoryId, x.ForgeOrigin, x.CurrentName })
            .ToArrayAsync(cancellationToken)).ToDictionary(x => x.RepositoryId, x => CodeRepositoryName.Canonical(x.ForgeOrigin, x.CurrentName));
    }
}
