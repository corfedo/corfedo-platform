using Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Intelligence.Dependencies;

/// <summary>
/// What in an analysed build can hide a package use (<see cref="DependencyCoverageGap"/>), defined once in SQL over the build's
/// dependency files: a file not parsed, and a parsed manifest of an ecosystem with a lockfile format
/// (<see cref="PackageEcosystem.Lockfile"/>) that no lockfile owns. The directory job stores the gaps of each included build;
/// reads of one build count them from its evidence.
/// </summary>
internal static class DependencyGaps
{
    private static readonly string LockfileEcosystems =
        string.Join(", ", Enum.GetValues<DependencyEcosystem>().Where(x => PackageEcosystems.Of(x).Lockfile)
            .Select(x => ((int)x).ToString(System.Globalization.CultureInfo.InvariantCulture)));

    /// <summary>The gap of the dependency file <c>f</c> as a <see cref="DependencyCoverageGap"/> value, or null.</summary>
    public static readonly string KindSql = $"""
        CASE WHEN f."Outcome" <> {(int)DependencyFileOutcome.Parsed} THEN {(int)DependencyCoverageGap.FilesNotParsed}
            WHEN f."Ecosystem" IN ({LockfileEcosystems}) AND f."Ownership" = {(int)ManifestOwnership.NoLockfile} THEN {(int)DependencyCoverageGap.ManifestsWithoutLockfile}
            WHEN f."Ecosystem" IN ({LockfileEcosystems}) AND f."Ownership" = {(int)ManifestOwnership.NotEstablished}
                THEN {(int)DependencyCoverageGap.OwnershipNotEstablished} END
        """;

    /// <summary>The gaps of the build <c>@build</c> of <c>@tenant</c>, per ecosystem and kind with their file count.</summary>
    public static readonly string BuildSql = $"""
        SELECT f."Ecosystem", k."Kind", count(*)::integer AS "Files"
        FROM intelligence.dependency_files f
        CROSS JOIN LATERAL (SELECT {KindSql}::smallint AS "Kind") k
        WHERE f."TenantId" = @tenant AND f."BuildId" = @build AND k."Kind" IS NOT NULL
        GROUP BY f."Ecosystem", k."Kind"
        """;
}

/// <summary>One gap kind of one ecosystem in a build, with its file count.</summary>
internal sealed record DependencyGapCount
{
    public DependencyEcosystem Ecosystem { get; init; }
    public DependencyCoverageGap Kind { get; init; }
    public int Files { get; init; }
}
