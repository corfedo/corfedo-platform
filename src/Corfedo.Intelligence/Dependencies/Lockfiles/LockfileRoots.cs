using Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Intelligence.Dependencies.Lockfiles;

/// <summary>
/// The roots of a lockfile: instances a resolved root requirement (one without a requiring package) points to, and
/// instances the lockfile marks direct. Both are the lockfile's own statements. Finding paths, dependency trees and
/// package uses follow this one rule.
/// </summary>
internal static class LockfileRoots
{
    public static bool IsRoot(bool? isDirect, bool targetOfRootRequirement) => isDirect == true || targetOfRootRequirement;

    /// <summary>The root ordinals of one lockfile from its packages and requirements.</summary>
    public static HashSet<int> Of(IEnumerable<(int Ordinal, bool? IsDirect)> packages, IEnumerable<(int? From, int? Resolved)> requirements)
    {
        var roots = requirements.Where(x => x.From is null && x.Resolved is not null).Select(x => x.Resolved!.Value).ToHashSet();
        roots.UnionWith(packages.Where(x => x.IsDirect == true).Select(x => x.Ordinal));
        return roots;
    }

    /// <summary>
    /// The directness of each package of a build, by package ordinal: Direct for a root of its lockfile, Transitive for a
    /// package the lockfile or its manifest states is not direct or that a root reaches through the lockfile's resolved
    /// requirements (within one context, as <see cref="LockfileGraph.Reach"/> walks), Unknown otherwise.
    /// </summary>
    public static Dictionary<int, DependencyDirectness> Directness(IEnumerable<DependencyFile> files, IEnumerable<DependencyContext> contexts,
        IEnumerable<DependencyPackage> packages, IEnumerable<DependencyRequirement> requirements)
    {
        var byFile = packages.ToLookup(x => x.FileOrdinal);
        var edges = requirements.Where(x => x.ResolvedPackageOrdinal is not null).ToLookup(x => x.FileOrdinal, x => new LockfileEdge
        {
            From = x.FromPackageOrdinal, To = x.ResolvedPackageOrdinal!.Value, Requirement = x.RequirementOrdinal, Context = x.ContextOrdinal
        });
        var fileContexts = contexts.ToLookup(x => x.FileOrdinal);
        var directness = new Dictionary<int, DependencyDirectness>();
        foreach (var file in files.Where(x => byFile.Contains(x.FileOrdinal)))
        {
            var graph = LockfileGraph.Of(file, new FileContexts(fileContexts[file.FileOrdinal]), byFile[file.FileOrdinal], edges[file.FileOrdinal]);
            HashSet<int> roots = [.. graph.Roots];
            var reached = graph.Reach(roots);
            foreach (var package in graph.Packages.Values)
                directness[package.PackageOrdinal] = roots.Contains(package.PackageOrdinal) ? DependencyDirectness.Direct
                    : package.IsDirect == false || reached.Contains(package.PackageOrdinal) ? DependencyDirectness.Transitive
                    : DependencyDirectness.Unknown;
        }
        return directness;
    }
}
