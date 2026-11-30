using Corfedo.Contracts.Dependencies;
using Corfedo.Data.Context;
using Corfedo.Intelligence.Vulnerabilities;
using Microsoft.EntityFrameworkCore;
using Evidence = Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Intelligence.Dependencies;

/// <summary>An installed instance with its stored directness.</summary>
internal sealed record PackageRow
{
    public Guid BuildId { get; init; }
    public int PackageOrdinal { get; init; }
    public int FileOrdinal { get; init; }
    public int Ecosystem { get; init; }
    public string Name { get; init; } = "";
    public string CanonicalName { get; init; } = "";
    public string Version { get; init; } = "";
    public string? Location { get; init; }
    public int? Kind { get; init; }
    public short Directness { get; init; }
    public short? SourceKind { get; init; }
    public string? Source { get; init; }
    public short? ReferenceKind { get; init; }

    public (Guid, int) Instance => (BuildId, PackageOrdinal);
}

/// <summary>
/// Reads of dependency evidence across the serving builds of a <see cref="DependencyScope"/>. Name lookups use the folded
/// name indexes as the search key and compare the exact (ecosystem, canonical name) identity. The indexes end with the build,
/// so the scope's builds are an index condition the scan meets in order rather than a filter tested per row.
/// </summary>
internal static class DependencyRows
{
    /// <summary>
    /// The installed inventory instances (<see cref="Inventory"/>) of a package, optionally of one recorded version.
    /// </summary>
    public static Task<PackageRow[]> InstalledAsync(CorfedoDbContext db, DependencyScope scope, DependencyEcosystem ecosystem, string canonical,
        string? version, CancellationToken cancellationToken) =>
        scope.Builds.Length == 0 ? Task.FromResult<PackageRow[]>([]) : db.Database.SqlQuery<PackageRow>($"""
            SELECT p."BuildId", p."PackageOrdinal", p."FileOrdinal", p."Ecosystem", p."Name", p."CanonicalName", p."Version", p."Location", p."Kind",
                p."Directness", p."SourceKind", p."Source", p."ReferenceKind"
            FROM intelligence.dependency_packages p
            WHERE (lower(p."CanonicalName") COLLATE "C") = (lower({canonical}) COLLATE "C") AND p."Ecosystem" = {(int)ecosystem}
                AND p."CanonicalName" = {canonical} AND p."TenantId" = {scope.TenantId} AND p."BuildId" = ANY({scope.Builds})
                AND ({version}::text IS NULL OR p."Version" = {version}) AND p."SourceKind" IS DISTINCT FROM {(short)Evidence.DependencySourceKind.Local}
            """).ToArrayAsync(cancellationToken);

    /// <summary>
    /// The inventory root requirements (no requiring package, <see cref="Inventory"/>) of a package name, optionally with one
    /// effective constraint.
    /// </summary>
    public static Task<Evidence.DependencyRequirement[]> RootRequirementsAsync(CorfedoDbContext db, DependencyScope scope, DependencyEcosystem ecosystem,
        string canonical, string? constraint, CancellationToken cancellationToken) =>
        scope.Builds.Length == 0 ? Task.FromResult<Evidence.DependencyRequirement[]>([]) : db.DependencyRequirements.FromSql($"""
            SELECT r.* FROM intelligence.dependency_requirements r
            WHERE (lower(r."CanonicalName") COLLATE "C") = (lower({canonical}) COLLATE "C") AND r."FromPackageOrdinal" IS NULL
                AND r."Ecosystem" = {(int)ecosystem} AND r."CanonicalName" = {canonical} AND r."TenantId" = {scope.TenantId}
                AND r."BuildId" = ANY({scope.Builds}) AND ({constraint}::text IS NULL OR COALESCE(r."SuppliedValue", r."Constraint") = {constraint})
                AND r."SourceKind" IS DISTINCT FROM {(short)Evidence.DependencySourceKind.Local}
            """).AsNoTracking().ToArrayAsync(cancellationToken);

    /// <summary>The files with the given (build, file ordinal) keys.</summary>
    public static async Task<Dictionary<(Guid Build, int File), Evidence.DependencyFile>> FilesAsync(CorfedoDbContext db,
        IEnumerable<(Guid Build, int File)> keys, CancellationToken cancellationToken)
    {
        (Guid Build, int File)[] distinct = [.. keys.Distinct()];
        if (distinct.Length == 0) return [];
        Guid[] builds = [.. distinct.Select(x => x.Build)];
        int[] ordinals = [.. distinct.Select(x => x.File)];
        return await db.DependencyFiles.FromSql($"""
            SELECT f.* FROM unnest({builds}, {ordinals}) AS k("BuildId", "FileOrdinal")
            JOIN intelligence.dependency_files f ON f."BuildId" = k."BuildId" AND f."FileOrdinal" = k."FileOrdinal"
            """).AsNoTracking().ToDictionaryAsync(x => (x.BuildId, x.FileOrdinal), cancellationToken);
    }

    /// <summary>The context ordinals of the installed instances with the given (build, package ordinal) keys.</summary>
    public static async Task<Dictionary<(Guid Build, int Package), int[]>> PackageContextsAsync(CorfedoDbContext db,
        IEnumerable<(Guid Build, int Package)> keys, CancellationToken cancellationToken)
    {
        (Guid Build, int Package)[] distinct = [.. keys.Distinct()];
        if (distinct.Length == 0) return [];
        Guid[] builds = [.. distinct.Select(x => x.Build)];
        int[] ordinals = [.. distinct.Select(x => x.Package)];
        return await db.DependencyPackages.FromSql($"""
            SELECT p.* FROM unnest({builds}, {ordinals}) AS k("BuildId", "PackageOrdinal")
            JOIN intelligence.dependency_packages p ON p."BuildId" = k."BuildId" AND p."PackageOrdinal" = k."PackageOrdinal"
            """).AsNoTracking().Select(x => new { x.BuildId, x.PackageOrdinal, x.ContextOrdinals })
            .ToDictionaryAsync(x => (x.BuildId, x.PackageOrdinal), x => x.ContextOrdinals, cancellationToken);
    }

    /// <summary>The requirements with the given (build, requirement ordinal) keys.</summary>
    public static async Task<Dictionary<(Guid Build, int Requirement), Evidence.DependencyRequirement>> RequirementsAsync(CorfedoDbContext db,
        IEnumerable<(Guid Build, int Requirement)> keys, CancellationToken cancellationToken)
    {
        (Guid Build, int Requirement)[] distinct = [.. keys.Distinct()];
        if (distinct.Length == 0) return [];
        Guid[] builds = [.. distinct.Select(x => x.Build)];
        int[] ordinals = [.. distinct.Select(x => x.Requirement)];
        return await db.DependencyRequirements.FromSql($"""
            SELECT r.* FROM unnest({builds}, {ordinals}) AS k("BuildId", "RequirementOrdinal")
            JOIN intelligence.dependency_requirements r ON r."BuildId" = k."BuildId" AND r."RequirementOrdinal" = k."RequirementOrdinal"
            """).AsNoTracking().ToDictionaryAsync(x => (x.BuildId, x.RequirementOrdinal), cancellationToken);
    }

    /// <summary>Every file of the builds.</summary>
    public static async Task<Dictionary<(Guid Build, int File), Evidence.DependencyFile>> BuildFilesAsync(CorfedoDbContext db, IEnumerable<Guid> builds,
        CancellationToken cancellationToken)
    {
        Guid[] ids = [.. builds.Distinct()];
        return ids.Length == 0 ? [] : await db.DependencyFiles.AsNoTracking().Where(x => ids.Contains(x.BuildId))
            .ToDictionaryAsync(x => (x.BuildId, x.FileOrdinal), cancellationToken);
    }

    /// <summary>
    /// Whether an occurrence is dependency inventory. A local source (a workspace member, a local action, a path
    /// dependency) is the repository's own structure: it stays in the evidence and the lockfile graph but is never shown
    /// as a package, counted as one or given a security status.
    /// </summary>
    public static bool Inventory(Evidence.DependencySourceKind? sourceKind) => sourceKind != Evidence.DependencySourceKind.Local;

    /// <summary>
    /// How a root requirement is shown: a GitHub Actions reference is an action; a manifest requirement or an unresolved lockfile
    /// root requirement is declared unless a lockfile covering its file records its name (<see cref="LockfileCoverage"/>), whose
    /// packages then stand for it; a resolved one is shown through its installed instance, and a local one is not shown (both
    /// null). A manifest requirement is never resolved.
    /// </summary>
    public static PackageOrigin? Origin(Evidence.DependencyRequirement requirement) =>
        !Inventory(requirement.SourceKind) ? null
        : requirement.Ecosystem == Evidence.DependencyEcosystem.GithubActions ? PackageOrigin.Action
        : requirement.ResolvedPackageOrdinal is null && !requirement.RecordedByLockfile ? PackageOrigin.Declared : null;

    /// <summary>
    /// Why the uses of a file shown as declared (<see cref="Origin"/>) have no installed version. It depends on the file alone: a
    /// lockfile, or a manifest a lockfile owns, resolves no version for them; an unowned manifest has a lockfile above it it is
    /// not matched to, none at all, or belongs to an ecosystem without a lockfile format.
    /// </summary>
    public static DeclaredReason Reason(Evidence.DependencyFile file) =>
        file.Kind == Evidence.DependencyFileKind.Lockfile || file.Ownership == Evidence.ManifestOwnership.Owned ? DeclaredReason.NotResolved
        : !PackageEcosystems.Of(file.Ecosystem).Lockfile ? DeclaredReason.NoLockfileFormat
        : file.Ownership == Evidence.ManifestOwnership.NotEstablished ? DeclaredReason.NotMatchedToLockfile
        : DeclaredReason.NoLockfile;

    /// <summary>The root requirements shown as declared or action rows, with their origin.</summary>
    public static (Evidence.DependencyRequirement Row, PackageOrigin Origin)[] Declared(IEnumerable<Evidence.DependencyRequirement> rows) =>
        [.. rows.Select(x => (Row: x, Origin: Origin(x))).Where(x => x.Origin is not null).Select(x => (x.Row, x.Origin!.Value))];

    /// <summary>
    /// The finding origin and subject a root requirement joins on, as <see cref="VulnerabilitySubjects"/> names them: an action ref,
    /// the version a declaration names, or an npm or PyPI range. Another range names none and joins no finding (null).
    /// </summary>
    public static (Evidence.VulnerabilityOrigin Origin, string Subject)? Declared(Evidence.DependencyRequirement row) =>
        row.Ecosystem == Evidence.DependencyEcosystem.GithubActions ? (Evidence.VulnerabilityOrigin.ActionTag, row.Constraint)
        : row.ReferenceKind is Evidence.DependencyReferenceKind.Version or Evidence.DependencyReferenceKind.Range && row.Version is { } version
            ? (Evidence.VulnerabilityOrigin.Declared, version)
        : row.ReferenceKind == Evidence.DependencyReferenceKind.Range && VulnerabilitySubjects.Range(row.Ecosystem, row.EffectiveConstraint) is not null
            ? (Evidence.VulnerabilityOrigin.DeclaredRange, row.EffectiveConstraint)
        : null;

}
