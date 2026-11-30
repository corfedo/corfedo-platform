using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Intelligence.Dependencies;
using Corfedo.Intelligence.Tests.Vulnerabilities;
using Microsoft.EntityFrameworkCore;
using E = Corfedo.Data.Entities.Intelligence.DependencyEcosystem;

namespace Corfedo.Intelligence.Tests.Dependencies;

/// <summary>Evidence and calls shared by the package usage, explorer and completion tests.</summary>
internal static class DependencyReadEvidence
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // One npm lockfile with lodash at the given versions, directness and locations, each reached from a root requirement
    // when it is direct.
    public static DependencyProjectionOutput Lockfile(params (string Version, bool? IsDirect, string? Location)[] packages)
    {
        var evidence = new EvidenceBuilder();
        var file = evidence.File("package-lock.json", E.Npm, DependencyFileKind.Lockfile, "npm-lock-v3");
        foreach (var (version, isDirect, location) in packages)
        {
            var package = evidence.Package(file, "lodash", version, location: location, isDirect: isDirect);
            if (isDirect == true) evidence.Requirement(file, "lodash", "^" + version, DependencyReferenceKind.Range, resolved: package);
        }
        return evidence.Output();
    }

    /// <summary>
    /// Adds an npm lockfile from requirement edges written <c>from&gt;to</c>, where <c>root</c> as <c>from</c> is a root
    /// requirement. Every name is one instance at <c>node_modules/&lt;name&gt;</c>, version 1.0.0 unless written
    /// <c>name@version</c>; instances that a root requirement reaches are marked direct, others transitive.
    /// </summary>
    public static Dictionary<string, int> NpmLock(EvidenceBuilder evidence, string path, params string[] edges)
    {
        var file = evidence.File(path, E.Npm, DependencyFileKind.Lockfile, "npm-lock-v3");
        var parsed = edges.Select(x => x.Split('>')).Select(x => (From: x[0], To: x[1])).ToArray();
        var roots = parsed.Where(x => x.From == "root").Select(x => x.To).ToHashSet();
        var packages = new Dictionary<string, int>();
        foreach (var name in parsed.SelectMany(x => new[] { x.From, x.To }).Where(x => x != "root").Distinct())
        {
            var (package, version) = name.Split('@') is [var n, var v] ? (n, v) : (name, "1.0.0");
            packages[name] = evidence.Package(file, package, version, location: "node_modules/" + package, isDirect: roots.Contains(name));
        }
        foreach (var (from, to) in parsed)
            evidence.Requirement(file, to.Split('@')[0], "^1.0.0", DependencyReferenceKind.Range, from: from == "root" ? null : packages[from], resolved: packages[to]);
        return packages;
    }

    public static DependencyProjectionOutput NpmLock(params string[] edges)
    {
        var evidence = new EvidenceBuilder();
        NpmLock(evidence, "package-lock.json", edges);
        return evidence.Output();
    }

    public static DependencyProjectionOutput Manifest(string name, string constraint, DependencyReferenceKind kind = DependencyReferenceKind.Range)
    {
        var evidence = new EvidenceBuilder();
        var file = evidence.File("package.json", E.Npm, DependencyFileKind.Manifest, "package-json");
        evidence.Requirement(file, name, constraint, kind);
        return evidence.Output();
    }

    public static async Task DropVersionAsync(VulnerabilityHarness h, long repository)
    {
        await using var db = h.SystemDb();
        var build = (await db.RepositoryPublications.IgnoreQueryFilters().SingleAsync(x => x.RepositoryId == repository, Ct)).ServingBuildId!.Value;
        await db.DependencyProjectionVersions.IgnoreQueryFilters().Where(x => x.BuildId == build).ExecuteDeleteAsync(Ct);
    }

    public static InvocationAuthority Only(VulnerabilityHarness h, params long[] repositories)
    {
        var authority = h.Serving.Forge.Identity.Authority;
        return authority with { Selection = authority.Selection with { Repositories = new() { Mode = ResourceSelectionMode.Only, Ids = repositories } } };
    }

    public static async Task<T> ReadAsync<T>(VulnerabilityHarness h, IOperation<T> request, InvocationAuthority? authority = null) =>
        await h.Serving.Forge.Gateway(false).InvokeAsync(request, authority ?? h.Serving.Forge.Identity.Authority, Ct);
}
