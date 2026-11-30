using Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Intelligence.Dependencies.Lockfiles;

/// <summary>
/// Which parsed lockfiles cover each parsed manifest, and which root requirements a covering lockfile records, decided once
/// when a build's evidence is written. A lockfile of the manifest's ecosystem in or above the manifest's directory claims it
/// when it lies in the manifest's directory or has a local package whose directory (as the engine states it) is the
/// manifest's directory. The covering lockfile is the nearest claimant with such a package, else the claimant in the
/// manifest's directory, in path order. Directory ancestry alone claims nothing: an unclaimed manifest below a lockfile is
/// <see cref="ManifestOwnership.NotEstablished"/>, one without any lockfile above it <see cref="ManifestOwnership.NoLockfile"/>.
/// </summary>
public static class LockfileCoverage
{
    /// <summary>The coverage of one build's evidence.</summary>
    public sealed record Result
    {
        public required IReadOnlyDictionary<int, ManifestOwnership> Ownership { get; init; }
        public required IReadOnlyDictionary<int, int> Covering { get; init; }
        /// <summary>
        /// Root requirements a lockfile records by name: a manifest's requirement whose (ecosystem, canonical name) a claiming
        /// lockfile has as a package, as a root requirement, or as a requirement of its root or a local package that resolves;
        /// and an unresolved lockfile root requirement whose name the lockfile has as a package.
        /// </summary>
        public required IReadOnlySet<int> Recorded { get; init; }
    }

    /// <param name="directories">The repository directory of each local package that states one, by package ordinal.</param>
    public static Result Of(IReadOnlyCollection<DependencyFile> files, IReadOnlyCollection<DependencyPackage> packages,
        IReadOnlyDictionary<int, string> directories, IReadOnlyCollection<DependencyRequirement> requirements)
    {
        var lockfiles = files.Where(x => x.Kind == DependencyFileKind.Lockfile && x.Outcome == DependencyFileOutcome.Parsed)
            .Select(x => (File: x, Directory: Directory(x.Path))).ToArray();
        var kinds = files.ToDictionary(x => x.FileOrdinal, x => x.Kind);
        var members = directories.Select(x => (Package: x.Key, Directory: x.Value)).Join(packages, x => x.Package, x => x.PackageOrdinal,
            (x, p) => (p.FileOrdinal, x.Directory)).ToHashSet();
        var packageNames = packages.Select(x => (x.FileOrdinal, x.Ecosystem, x.CanonicalName)).ToHashSet();
        var local = packages.Where(x => x.SourceKind == DependencySourceKind.Local).Select(x => x.PackageOrdinal).ToHashSet();
        // Names a lockfile records: its packages, its root requirements, and what its root and local packages resolve.
        var recordedNames = packageNames.Concat(requirements
            .Where(x => x.FromPackageOrdinal is null || x.ResolvedPackageOrdinal is not null && local.Contains(x.FromPackageOrdinal.Value))
            .Where(x => kinds[x.FileOrdinal] == DependencyFileKind.Lockfile)
            .Select(x => (x.FileOrdinal, x.Ecosystem, x.CanonicalName))).ToHashSet();

        var ownership = new Dictionary<int, ManifestOwnership>();
        var covering = new Dictionary<int, int>();
        var claimants = new Dictionary<int, int[]>();
        foreach (var manifest in files.Where(x => x.Kind == DependencyFileKind.Manifest && x.Outcome == DependencyFileOutcome.Parsed))
        {
            var directory = Directory(manifest.Path);
            var above = lockfiles.Where(x => x.File.Ecosystem == manifest.Ecosystem && IsWithin(directory, x.Directory)).ToArray();
            var claiming = above.Select(x => (x.File, x.Directory, Member: members.Contains((x.File.FileOrdinal, directory))))
                .Where(x => x.Member || x.Directory == directory)
                .OrderByDescending(x => x.Member).ThenByDescending(x => x.Directory.Length).ThenBy(x => x.File.Path, StringComparer.Ordinal)
                .Select(x => x.File.FileOrdinal).ToArray();
            ownership[manifest.FileOrdinal] = claiming.Length > 0 ? ManifestOwnership.Owned
                : above.Length > 0 ? ManifestOwnership.NotEstablished : ManifestOwnership.NoLockfile;
            if (claiming.Length == 0) continue;
            covering[manifest.FileOrdinal] = claiming[0];
            claimants[manifest.FileOrdinal] = claiming;
        }

        var recorded = new HashSet<int>();
        foreach (var r in requirements.Where(x => x.FromPackageOrdinal is null))
        {
            var isRecorded = kinds[r.FileOrdinal] == DependencyFileKind.Lockfile
                ? r.ResolvedPackageOrdinal is null && packageNames.Contains((r.FileOrdinal, r.Ecosystem, r.CanonicalName))
                : claimants.TryGetValue(r.FileOrdinal, out var claiming) && claiming.Any(x => recordedNames.Contains((x, r.Ecosystem, r.CanonicalName)));
            if (isRecorded) recorded.Add(r.RequirementOrdinal);
        }
        return new() { Ownership = ownership, Covering = covering, Recorded = recorded };
    }

    // The directory part of a repository path, without a trailing '/'; empty for the root.
    internal static string Directory(string path) => path.LastIndexOf('/') is var i and >= 0 ? path[..i] : "";

    internal static bool IsWithin(string directory, string ancestor) =>
        ancestor.Length == 0 || directory == ancestor || directory.StartsWith(ancestor + "/", StringComparison.Ordinal);
}
