using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Execution;
using Corfedo.Intelligence.Tests.Vulnerabilities;
using Microsoft.EntityFrameworkCore;
using static Corfedo.Intelligence.Tests.Dependencies.DependencyReadEvidence;
using CE = Corfedo.Contracts.Dependencies.DependencyEcosystem;
using DependencyFileKind = Corfedo.Data.Entities.Intelligence.DependencyFileKind;
using DependencyProjectionOutput = Corfedo.Intelligence.Dependencies.DependencyProjectionOutput;
using DependencySourceKind = Corfedo.Data.Entities.Intelligence.DependencySourceKind;
using DependencyReferenceKind = Corfedo.Data.Entities.Intelligence.DependencyReferenceKind;
using E = Corfedo.Data.Entities.Intelligence.DependencyEcosystem;

namespace Corfedo.Intelligence.Tests.Dependencies.Packages;

[Trait("Category", "Integration")]
public sealed class PackageCompletionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A typed number also completes versions recorded with a leading v, such as Go module versions.
    [Fact]
    public async Task Versions_recorded_with_a_v_complete_from_the_number()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        var evidence = new EvidenceBuilder();
        var go = evidence.File("go.mod", E.Go, DependencyFileKind.Lockfile, "go-mod");
        foreach (var version in new[] { "v0.9.1", "v0.10.0", "v1.0.0" }) evidence.Package(go, "golang.org/x/net", version, isDirect: true);
        await h.ServeAsync(evidence.Output());
        foreach (var (typed, expected) in new[] { ("0.", "v0.10.0,v0.9.1"), ("v0.9", "v0.9.1"), ("1", "v1.0.0") })
            Assert.Equal(expected, string.Join(',', (await ReadAsync(h, new CompletePackagesRequest
                { Ecosystem = CE.Go, Name = "golang.org/x/net", VersionPrefix = typed })).Suggestions.Select(x => x.Version)));
    }

    // Repository 0 installs react (four versions, one unparsable) and react-dom and declares reactive-x; repository 1
    // installs rea0–rea29, which precede react in name order. A retired package is only in repository 0's previous build.
    [Fact]
    public async Task Names_skip_hidden_and_non_serving_builds_and_other_tenants_and_versions_are_newest_first()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        await h.ServeAsync(NpmLock("root>retired"));
        var visible = new EvidenceBuilder();
        NpmLock(visible, "package-lock.json", "root>react@18.2.0", "root>react-dom@18.2.0");
        NpmLock(visible, "a/package-lock.json", "root>react@18.10.0");
        NpmLock(visible, "b/package-lock.json", "root>react@9.0.0");
        NpmLock(visible, "c/package-lock.json", "root>react@not-a-version");
        var manifest = visible.File("site/package.json", E.Npm, DependencyFileKind.Manifest, "package-json");
        visible.Requirement(manifest, "reactive-x", "^1.0.0", DependencyReferenceKind.Range);
        var r = await h.ServeRepositoriesAsync(visible.Output(), NpmLock([.. Enumerable.Range(0, 30).Select(i => $"root>rea{i}")]));
        await using (var db = h.SystemDb())
            Assert.True(await db.DependencyPackages.IgnoreQueryFilters().AnyAsync(x => x.Name == "retired", Ct));

        var only = Only(h, r[0]);
        Assert.Equal(("react,react-dom,reactive-x", false), await NamesAsync(h, new() { Prefix = "rea" }, only));
        Assert.Equal(("react,react-dom", true), await NamesAsync(h, new() { Prefix = "REA", Limit = 2 }, only));
        Assert.Equal(("rea0,rea1", true), await NamesAsync(h, new() { Prefix = "rea", Limit = 2 }));
        Assert.Equal(("", false), await NamesAsync(h, new() { Prefix = "retired" }));
        Assert.Equal(("", false), await NamesAsync(h, new() { Prefix = "rea" },
            h.Serving.Forge.Identity.Authority with { TenantId = h.Serving.Forge.Identity.OtherTenant }));
        var suggestion = (await ReadAsync(h, new CompletePackagesRequest { Prefix = "reactive" })).Suggestions.Single();
        Assert.Equal((CE.Npm, "reactive-x", "npm/reactive-x"), (suggestion.Ecosystem, suggestion.DisplayName, suggestion.Insertion));

        var versions = await ReadAsync(h, new CompletePackagesRequest { Ecosystem = CE.Npm, Name = "react", VersionPrefix = "" });
        Assert.Equal(["18.10.0", "18.2.0", "9.0.0", "not-a-version"], versions.Suggestions.Select(x => x.Version!));
        Assert.Equal("npm/react@18.10.0", versions.Suggestions[0].Insertion);
        var prefixed = await ReadAsync(h, new CompletePackagesRequest { Ecosystem = CE.Npm, Name = "react", VersionPrefix = "18.", Limit = 1 });
        Assert.Equal(("18.10.0", true), (Assert.Single(prefixed.Suggestions).Version!, prefixed.HasMore));

        // The search-scope purpose also needs CodeRead.
        var withoutCode = h.Serving.Forge.Identity.Authority with { Permissions = new() { Repository = RepositoryPermissions.ActiveAll & ~RepositoryPermissions.CodeRead } };
        Assert.Equal(("", false), await NamesAsync(h, new() { Purpose = CompletionPurpose.SearchScope, Prefix = "react" }, withoutCode));
        Assert.Equal("react", (await NamesAsync(h, new() { Purpose = CompletionPurpose.Explore, Prefix = "react" }, withoutCode)).Names.Split(',')[0]);
    }

    // Go module paths keep case: a lower-case exact match is listed before the folded-equal path that sorts first.
    [Fact]
    public async Task An_exact_name_is_listed_first_and_names_differing_by_meaningful_case_stay_apart()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        var evidence = new EvidenceBuilder();
        var mod = evidence.File("go.mod", E.Go, DependencyFileKind.Manifest, "go-mod");
        evidence.Requirement(mod, "github.com/Foo/bar", "v1.0.0", DependencyReferenceKind.Version, null);
        evidence.Requirement(mod, "github.com/foo/bar", "v1.0.0", DependencyReferenceKind.Version, null);
        await h.ServeAsync(evidence.Output());

        Assert.Equal(("github.com/Foo/bar,github.com/foo/bar", false), await NamesAsync(h, new() { Prefix = "github.com/f" }));
        Assert.Equal(("github.com/foo/bar,github.com/Foo/bar", false), await NamesAsync(h, new() { Prefix = "github.com/foo/bar" }));
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() =>
            ReadAsync(h, new CompletePackagesRequest { Prefix = new string('a', 121) }))).Code);
    }

    // Repositories 0 and 1 declare lodash, repository 2 declares react, and all three declare actions/checkout, which is a
    // workflow step and not counted. Hidden repositories and repositories without CodeRead do not count.
    [Fact]
    public async Task The_most_used_package_counts_permitted_repositories_declaring_it()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        DependencyProjectionOutput Declares(string package)
        {
            var evidence = new EvidenceBuilder();
            var manifest = evidence.File("package.json", E.Npm, DependencyFileKind.Manifest, "package-json");
            evidence.Requirement(manifest, package, "^1.0.0", DependencyReferenceKind.Range);
            var workflow = evidence.File(".github/workflows/ci.yml", E.GithubActions, DependencyFileKind.Manifest, "github-workflow");
            evidence.Requirement(workflow, "actions/checkout", "v4", DependencyReferenceKind.Symbolic, DependencySourceKind.Git, "actions/checkout");
            return evidence.Output();
        }
        var r = await h.ServeRepositoriesAsync(Declares("lodash"), Declares("lodash"), Declares("react"));

        var all = await ReadAsync(h, new GetMostUsedPackageRequest());
        Assert.Equal(("npm/lodash", "lodash", 2L), (all.Package!.Insertion, all.Package.DisplayName, all.Repositories));
        var one = await ReadAsync(h, new GetMostUsedPackageRequest(), Only(h, r[1], r[2]));
        Assert.Equal(("npm/lodash", 1L), (one.Package!.Insertion, one.Repositories));
        Assert.Equal("npm/react", (await ReadAsync(h, new GetMostUsedPackageRequest(), Only(h, r[2]))).Package!.Insertion);
        var withoutCode = h.Serving.Forge.Identity.Authority with { Permissions = new() { Repository = RepositoryPermissions.ActiveAll & ~RepositoryPermissions.CodeRead } };
        Assert.Null((await ReadAsync(h, new GetMostUsedPackageRequest(), withoutCode)).Package);
    }

    // Repository 0 declares npm lodash and react and pypi requests, repository 1 npm lodash and repository 2 npm zod. An
    // ecosystem alone lists its root requirements by declaring repositories, then by name.
    [Fact]
    public async Task An_ecosystem_alone_lists_its_most_used_packages_in_permitted_repositories()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        static DependencyProjectionOutput Declares(string[] npm, string[] pypi)
        {
            var evidence = new EvidenceBuilder();
            var manifest = evidence.File("package.json", E.Npm, DependencyFileKind.Manifest, "package-json");
            foreach (var package in npm) evidence.Requirement(manifest, package, "^1.0.0", DependencyReferenceKind.Range);
            if (pypi.Length > 0)
            {
                var project = evidence.File("pyproject.toml", E.Pypi, DependencyFileKind.Manifest, "pyproject");
                foreach (var package in pypi) evidence.Requirement(project, package, ">=1.0", DependencyReferenceKind.Range);
            }
            return evidence.Output();
        }
        var r = await h.ServeRepositoriesAsync(Declares(["lodash", "react"], ["requests"]), Declares(["lodash"], []), Declares(["zod"], []));

        var npm = await ReadAsync(h, new CompletePackagesRequest { Ecosystem = CE.Npm });
        Assert.Equal([("npm/lodash", "lodash", 2L), ("npm/react", "react", 1L), ("npm/zod", "zod", 1L)],
            npm.Suggestions.Select(x => (x.Insertion, x.DisplayName, x.Repositories!.Value)));
        Assert.False(npm.HasMore);
        Assert.Equal(("lodash,react", true), await NamesAsync(h, new() { Ecosystem = CE.Npm, Limit = 2 }));
        Assert.Equal(("requests", false), await NamesAsync(h, new() { Ecosystem = CE.Pypi }));
        Assert.Equal(("", false), await NamesAsync(h, new() { Ecosystem = CE.Cargo }));
        Assert.Equal(("lodash,zod", false), await NamesAsync(h, new() { Ecosystem = CE.Npm }, Only(h, r[1], r[2])));
        Assert.Equal(("", false), await NamesAsync(h, new() { Ecosystem = CE.Pypi }, Only(h, r[1], r[2])));
    }

    // Local rows are repository structure: a pnpm importer named by its directory, a workspace package and a workspace
    // requirement are not suggested, by prefix, exact name or as the ecosystem's most used package, and a workspace package's
    // version is not suggested for the registry package of the same name.
    [Fact]
    public async Task Local_packages_and_requirements_are_not_suggested()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        var evidence = new EvidenceBuilder();
        var lockfile = evidence.File("pnpm-lock.yaml", E.Npm, DependencyFileKind.Lockfile, "pnpm-lock-v9");
        evidence.Package(lockfile, "packages/cli", "", DependencySourceKind.Local, "packages/cli", DependencyReferenceKind.Location, "packages/cli");
        evidence.Package(lockfile, "@x/ui", "", DependencySourceKind.Local, "packages/ui", DependencyReferenceKind.Location, "packages/ui");
        evidence.Package(lockfile, "packages-lib", "1.0.0", isDirect: true);
        evidence.Package(lockfile, "packages-lib", "2.0.0", DependencySourceKind.Local, "packages/lib", DependencyReferenceKind.Location, "packages/lib");
        var manifest = evidence.File("package.json", E.Npm, DependencyFileKind.Manifest, "package-json");
        evidence.Requirement(manifest, "@x/core", "workspace:*", DependencyReferenceKind.Location, DependencySourceKind.Local, source: "workspace:*");
        evidence.Requirement(manifest, "packages-lib", "^1.0.0", DependencyReferenceKind.Range);
        await h.ServeAsync(evidence.Output());

        Assert.Equal(("packages-lib", false), await NamesAsync(h, new() { Prefix = "packages" }));
        Assert.Equal(("", false), await NamesAsync(h, new() { Prefix = "packages/cli" }));
        Assert.Equal(("", false), await NamesAsync(h, new() { Prefix = "@x/" }));
        Assert.Equal(("packages-lib", false), await NamesAsync(h, new() { Ecosystem = CE.Npm }));
        Assert.Equal(["1.0.0"], (await ReadAsync(h, new CompletePackagesRequest { Ecosystem = CE.Npm, Name = "packages-lib", VersionPrefix = "" }))
            .Suggestions.Select(x => x.Version!));
    }

    // The suggested canonical names joined by commas, and whether more exist.
    private static async Task<(string Names, bool HasMore)> NamesAsync(VulnerabilityHarness h, CompletePackagesRequest request, InvocationAuthority? authority = null)
    {
        var response = await ReadAsync(h, request, authority);
        return (string.Join(',', response.Suggestions.Select(x => x.CanonicalName)), response.HasMore);
    }
}
