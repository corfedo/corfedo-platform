using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Microsoft.EntityFrameworkCore;
using Evidence = Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Intelligence.Dependencies;

internal static class DependencyReads
{
    public static Task<Guid?> ServingBuildAsync(CorfedoDbContext db, long repositoryId, CancellationToken cancellationToken) =>
        db.RepositoryPublications.Where(x => x.RepositoryId == repositoryId).Select(x => x.ServingBuildId).SingleOrDefaultAsync(cancellationToken);

    /// <summary>
    /// The serving build whose applied projection a page reads. A cursor of another build is a conflict; without an applied
    /// projection there is no evidence, and coverage states why.
    /// </summary>
    public static async Task<Guid> AppliedServingBuildAsync(CorfedoDbContext db, DependencyEvidencePageRequest request, CancellationToken cancellationToken)
    {
        var serving = await ServingBuildAsync(db, request.RepositoryId, cancellationToken);
        if (request.BuildId is { } cursor && cursor != serving)
            throw new OperationFailure(FailureCode.Conflict, "Another build now serves the repository. Restart from the first page.");
        if (serving is not { } build || !await db.DependencyProjectionVersions.AnyAsync(x => x.BuildId == build
                && x.Outcome == Evidence.DependencyProjectionOutcome.Applied, cancellationToken))
            throw new OperationFailure(FailureCode.Conflict, "The serving build has no dependency evidence. Read the dependency coverage for its state.");
        return build;
    }

    /// <summary>Each go.mod file with the go.sum file in the same directory.</summary>
    public static (int ModFile, int SumFile)[] GoLinks(IReadOnlyCollection<Evidence.DependencyFile> files)
    {
        var sums = files.Where(x => x.Format == Evidence.DependencyFormats.GoSum).ToDictionary(x => Directory(x.Path), x => x.FileOrdinal, StringComparer.Ordinal);
        return [.. files.Where(x => x.Format == Evidence.DependencyFormats.GoMod && sums.ContainsKey(Directory(x.Path))).Select(x => (x.FileOrdinal, sums[Directory(x.Path)]))];
    }

    private static string Directory(string path) => path[..(path.LastIndexOf('/') + 1)];

    public static async Task<Dictionary<int, string>> PathsAsync(CorfedoDbContext db, Guid build, IEnumerable<int> ordinals, CancellationToken cancellationToken)
    {
        int[] wanted = [.. ordinals.Distinct()];
        return await db.DependencyFiles.Where(x => x.BuildId == build && wanted.Contains(x.FileOrdinal))
            .ToDictionaryAsync(x => x.FileOrdinal, x => x.Path, cancellationToken);
    }

    public static DependencyProvenance Provenance(Evidence.DependencySourceKind? sourceKind, string? source,
        Evidence.DependencyReferenceKind? referenceKind, string? reference) => new()
    {
        SourceKind = (DependencySourceKind?)sourceKind, Source = source, ReferenceKind = (DependencyReferenceKind?)referenceKind, Reference = reference
    };

    public static DependencySpecification Specification(Evidence.DependencyRequirement x) => new()
    {
        Strength = (DependencyStrength?)x.Strength, Version = x.Version,
        Supplied = x.SuppliedValue is { } value
            ? new() { Value = value, Path = x.SuppliedPath!, Property = x.SuppliedProperty } : null,
        Condition = x.Condition,
        Gap = x.GapKind is { } gap ? new() { Kind = (DependencyGapKind)gap, Detail = x.GapDetail } : null
    };

    public static DependencyRecordedHash Hash(Evidence.DependencyHash hash, string path) => new()
    {
        Path = path, Kind = (DependencyHashKind)hash.Kind, Algorithm = (DependencyHashAlgorithm?)hash.Algorithm, Value = hash.Value
    };
}
