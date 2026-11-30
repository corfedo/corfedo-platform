using System.Text.Json.Nodes;
using Corfedo.Intelligence.Tests.Advisories;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Execution;
using Corfedo.Intelligence.Tests.Vulnerabilities;
using static Corfedo.Intelligence.Tests.Dependencies.DependencyReadEvidence;
using Microsoft.EntityFrameworkCore;
using CE = Corfedo.Contracts.Dependencies.DependencyEcosystem;
using DependencyFileKind = Corfedo.Data.Entities.Intelligence.DependencyFileKind;
using DependencyReferenceKind = Corfedo.Data.Entities.Intelligence.DependencyReferenceKind;
using DependencySourceKind = Corfedo.Contracts.Dependencies.DependencySourceKind;
using E = Corfedo.Data.Entities.Intelligence.DependencyEcosystem;

namespace Corfedo.Intelligence.Tests.Dependencies.Packages;

[Trait("Category", "Integration")]
public sealed class PackageUsageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Repository 0 has two lodash versions in one lockfile, one a root; repository 1 has two null-location copies of
    // 4.17.21, one transitive and one direct; repository 2 states no directness; repository 3 declares lodash in a manifest
    // without a lockfile; repository 4's serving build is pending. A repository counts once per version by its strongest
    // evidence, and the pending one is not analysed.
    [Fact]
    public async Task Usage_counts_each_repository_once_per_version_by_strongest_directness_and_reports_unanalysed_repositories()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        var r = await h.ServeRepositoriesAsync(Lockfile(("4.17.21", true, "node_modules/lodash"), ("4.17.20", false, "node_modules/a/node_modules/lodash")),
            Lockfile(("4.17.21", false, null), ("4.17.21", true, null)), Lockfile(("4.17.21", null, "node_modules/lodash")), Manifest("lodash", "^4.17.0"),
            Lockfile(("4.17.21", true, "node_modules/lodash")));
        await DropVersionAsync(h, r[4]);
        await h.DirectoryAsync();

        var usage = await ReadAsync(h, new GetPackageUsageRequest { Ecosystem = CE.Npm, Name = "lodash" });
        Assert.Equal([(PackageOrigin.Installed, "4.17.21", 3L, 2L, 0L, 1L, 4L), (PackageOrigin.Installed, "4.17.20", 1L, 0L, 1L, 0L, 1L),
            (PackageOrigin.Declared, "^4.17.0", 1L, 1L, 0L, 0L, 1L)],
            usage.Versions.Select(x => (x.Origin, x.Text, x.Repositories, x.Direct, x.Transitive, x.Unknown, x.Instances)));
        Assert.Equal([(DependencyCoverageState.Pending, 1L)], usage.Coverage.NotAnalysed.Select(x => (x.State, x.Repositories)));
        Assert.Equal((4L, 4L, 4L, 1L), (usage.UsingRepositories, usage.Coverage.Analysed, usage.SecurityReadableRepositories, usage.DeclaredOnlyRepositories));
        Assert.Equal([(CE.Npm, DependencyCoverageGap.ManifestsWithoutLockfile, 1L, 1L)], usage.Coverage.Gaps.Select(x => (x.Ecosystem, x.Kind, x.Files, x.Repositories)));
        Assert.True(usage.AdvisoriesSupported);
        Assert.Equal([(DependencySourceKind?)DependencySourceKind.Registry], usage.Versions[0].SourceKinds);

        // A repository's uses of one version are a row per directness; rows page without skips or repeats.
        var rows = new List<PackageRepositoryRow>();
        ListPackageRepositoriesResponse? page = null;
        do
        {
            page = await ReadAsync(h, new ListPackageRepositoriesRequest
            {
                Ecosystem = CE.Npm, Name = "lodash", Origin = PackageOrigin.Installed, Text = "4.17.21", Limit = 1, Revision = page?.Revision ?? usage.Revision,
                Cursor = page?.NextCursor
            });
            rows.AddRange(page.Rows);
        } while (page.NextCursor is not null);
        Assert.Equal(4, page.Total);
        Assert.Equal([(r[0], 0, DependencyDirectness.Direct), (r[1], 1, DependencyDirectness.Direct), (r[1], 0, DependencyDirectness.Transitive),
            (r[2], 0, DependencyDirectness.Unknown)], rows.Select(x => (x.RepositoryId, Assert.Single(Assert.Single(x.Files).Uses).Ordinal, x.Directness)));

        var declared = await ReadAsync(h, new ListPackageRepositoriesRequest { Ecosystem = CE.Npm, Name = "lodash", Origin = PackageOrigin.Declared, Text = "^4.17.0" });
        Assert.Equal(("package.json", DependencyDirectness.Direct, (DeclaredReason?)DeclaredReason.NoLockfile),
            Assert.Single(Assert.Single(declared.Rows).Files) is var declaredFile ? (declaredFile.Path, declared.Rows[0].Directness, declaredFile.DeclaredReason) : default);
        Assert.All(rows.SelectMany(x => x.Files), x => Assert.Null(x.DeclaredReason));

        // Without an origin and text, every version's rows page together.
        var every = await ReadAsync(h, new ListPackageRepositoriesRequest { Ecosystem = CE.Npm, Name = "lodash" });
        Assert.Equal([(r[0], "4.17.20"), (r[0], "4.17.21"), (r[1], "4.17.21"), (r[1], "4.17.21"), (r[2], "4.17.21"), (r[3], "^4.17.0")],
            every.Rows.Select(x => (x.RepositoryId, x.Text)));
        Assert.Equal(6, every.Total);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => ReadAsync(h,
            new ListPackageRepositoriesRequest { Ecosystem = CE.Npm, Name = "lodash", Origin = PackageOrigin.Installed }))).Code);

        // A new serving build changes usage without a write by these reads and makes the old cursor stale, with or without the revision.
        var cursor = (await ReadAsync(h, new ListPackageRepositoriesRequest
            { Ecosystem = CE.Npm, Name = "lodash", Origin = PackageOrigin.Installed, Text = "4.17.21", Limit = 1 })).NextCursor;
        await h.ServeAsync(Lockfile(("4.18.0", true, "node_modules/lodash")));
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() => ReadAsync(h, new ListPackageRepositoriesRequest
            { Ecosystem = CE.Npm, Name = "lodash", Origin = PackageOrigin.Installed, Text = "4.17.21", Limit = 1, Revision = usage.Revision, Cursor = cursor }))).Code);
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() => ReadAsync(h, new ListPackageRepositoriesRequest
            { Ecosystem = CE.Npm, Name = "lodash", Origin = PackageOrigin.Installed, Text = "4.17.21", Limit = 1, Cursor = cursor }))).Code);
        var moved = await ReadAsync(h, new GetPackageUsageRequest { Ecosystem = CE.Npm, Name = "lodash" });
        Assert.Equal([("4.18.0", 1L), ("4.17.21", 2L)], moved.Versions.Where(x => x.Origin == PackageOrigin.Installed).Select(x => (x.Text, x.Repositories)));

        // A deleted repository no longer contributes.
        long revision;
        await using (var db = h.TenantDb()) revision = (await db.Repositories.SingleAsync(x => x.RepositoryId == r[2], Ct)).Revision;
        await h.Serving.Forge.Gateway(false).InvokeAsync(new DeleteRepositoryRequest { RepositoryId = r[2], ExpectedRevision = revision },
            h.Serving.Forge.Identity.Authority, Ct);
        var deleted = await ReadAsync(h, new GetPackageUsageRequest { Ecosystem = CE.Npm, Name = "lodash" });
        Assert.Equal([("4.18.0", 1L), ("4.17.21", 1L)], deleted.Versions.Where(x => x.Origin == PackageOrigin.Installed).Select(x => (x.Text, x.Repositories)));
    }

    // Repository 0 uses actions/checkout v4 in two jobs of one workflow and one job of another, and Newtonsoft.Json in two lockfiles,
    // limited to one of the two target frameworks of the first; repository 1 uses checkout v4 in one job. A repository's uses of one
    // version are one row with its files in path order and each use's contexts, and a page holds rows.
    [Fact]
    public async Task Rows_hold_a_repository_version_uses_by_file_with_their_contexts()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        static void Checkout(EvidenceBuilder evidence, int workflow, string job)
        {
            evidence.Requirement(workflow, "actions/checkout", "v4", DependencyReferenceKind.Symbolic);
            evidence.Requirements[^1].ContextOrdinal = evidence.Context(workflow, job);
        }
        var first = new EvidenceBuilder();
        var ci = first.File(".github/workflows/ci.yml", E.GithubActions, DependencyFileKind.Manifest, "github-workflow");
        var release = first.File(".github/workflows/release.yml", E.GithubActions, DependencyFileKind.Manifest, "github-workflow");
        Checkout(first, release, "publish");
        Checkout(first, ci, "test");
        Checkout(first, ci, "build");
        foreach (var (path, frameworks) in new[] { ("src/b/packages.lock.json", new[] { "net8.0" }), ("packages.lock.json", ["net8.0", "net9.0"]) })
        {
            var lockfile = first.File(path, E.Nuget, DependencyFileKind.Lockfile, "nuget-lock");
            foreach (var framework in frameworks) first.Context(lockfile, framework);
            var package = first.Package(lockfile, "Newtonsoft.Json", "13.0.3", isDirect: true);
            first.Packages[package].ContextOrdinals = [first.Context(lockfile, "net8.0")];
        }
        var second = new EvidenceBuilder();
        Checkout(second, second.File(".github/workflows/ci.yml", E.GithubActions, DependencyFileKind.Manifest, "github-workflow"), "lint");
        var r = await h.ServeRepositoriesAsync(first.Output(), second.Output());

        static string Files(PackageRepositoryRow row) => string.Join("; ", row.Files.Select(f =>
            $"{f.Path} {f.Kind}: {string.Join(", ", f.Uses.Select(u => $"{u.Location}[{string.Join(',', u.Contexts)}]"))}"));
        var page = await ReadAsync(h, new ListPackageRepositoriesRequest { Ecosystem = CE.GithubActions, Name = "actions/checkout", Limit = 1 });
        Assert.Equal(2, page.Total);
        Assert.Equal((r[0], PackageOrigin.Action, "v4", DependencyDirectness.Direct,
            ".github/workflows/ci.yml Manifest: [test], [build]; .github/workflows/release.yml Manifest: [publish]"),
            Assert.Single(page.Rows) is var row ? (row.RepositoryId, row.Origin, row.Text, row.Directness, Files(row)) : default);
        var next = await ReadAsync(h, new ListPackageRepositoriesRequest
            { Ecosystem = CE.GithubActions, Name = "actions/checkout", Limit = 1, Revision = page.Revision, Cursor = page.NextCursor });
        Assert.Equal((r[1], ".github/workflows/ci.yml Manifest: [lint]"), (Assert.Single(next.Rows).RepositoryId, Files(next.Rows[0])));
        Assert.Null(next.NextCursor);

        var nuget = await ReadAsync(h, new ListPackageRepositoriesRequest { Ecosystem = CE.Nuget, Name = "Newtonsoft.Json" });
        Assert.Equal("packages.lock.json Lockfile: [net8.0]; src/b/packages.lock.json Lockfile: []", Files(Assert.Single(nuget.Rows)));
    }

    // Repository 0 has lodash 4.17.20 below left, with an open finding; repository 1 has lodash 4.17.21 as a root and a local
    // package; repository 2 declares lodash 4.17.19 without a lockfile, an open finding. The directory puts the package with findings
    // first, and the uses group by repository, those with findings first, with the chain above each instance. Local packages are not
    // packages.
    [Fact]
    public async Task Directory_and_uses_group_packages_and_repositories_and_leave_out_local_sources()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        await h.AdvisoriesAsync("lodash", OsvFixtures.Record("GHSA-lodash-lodash-xx", "2026-02-01T00:00:00Z", affected: new JsonArray(
            new JsonObject
            {
                ["package"] = new JsonObject { ["ecosystem"] = "npm", ["name"] = "lodash" },
                ["ranges"] = new JsonArray(new JsonObject { ["type"] = "SEMVER", ["events"] = new JsonArray(
                    new JsonObject { ["introduced"] = "0" }, new JsonObject { ["fixed"] = "4.17.21" }) })
            })));
        var local = new EvidenceBuilder();
        var file = local.File("package-lock.json", E.Npm, DependencyFileKind.Lockfile, "npm-lock-v3");
        var lodash = local.Package(file, "lodash", "4.17.21", isDirect: true);
        local.Requirement(file, "lodash", "^4.17.0", DependencyReferenceKind.Range, resolved: lodash);
        local.Package(file, "mine", "0.1.0", Corfedo.Data.Entities.Intelligence.DependencySourceKind.Local, location: "packages/mine", isDirect: true);
        var r = await h.ServeRepositoriesAsync(NpmLock("root>left", "left>lodash@4.17.20"), local.Output(), Manifest("lodash", "4.17.19", DependencyReferenceKind.Version));
        await h.RunAsync();
        await h.DirectoryAsync();

        var directory = await ReadAsync(h, new ListPackageDirectoryRequest());
        Assert.Equal([("lodash", 3L, 3L, (long?)2), ("left", 1L, 1L, 0)], directory.Rows.Select(x => (x.CanonicalName, x.Repositories, x.Versions, x.OpenFindings)));
        Assert.Equal(["4.17.21", "4.17.20"], directory.Rows[0].Newest);
        Assert.Equal((2L, 3L), (directory.Total, directory.Coverage.Analysed));
        Assert.Equal(["lodash"], (await ReadAsync(h, new ListPackageDirectoryRequest { Findings = true })).Rows.Select(x => x.CanonicalName));
        Assert.Equal(["left"], (await ReadAsync(h, new ListPackageDirectoryRequest { Query = "EF" })).Rows.Select(x => x.CanonicalName));
        var first = await ReadAsync(h, new ListPackageDirectoryRequest { Limit = 1 });
        Assert.Equal(["left"], (await ReadAsync(h, new ListPackageDirectoryRequest { Limit = 1, Cursor = first.NextCursor })).Rows.Select(x => x.CanonicalName));
        Assert.Empty((await ReadAsync(h, new GetPackageUsageRequest { Ecosystem = CE.Npm, Name = "mine" })).Versions);

        var uses = await ReadAsync(h, new ListPackageUsesRequest { Ecosystem = CE.Npm, Name = "lodash" });
        Assert.Equal([
            (r[0], "4.17.20", DependencyDirectness.Transitive, "left", 1L, 0L),
            (r[2], "4.17.19", DependencyDirectness.Direct, "", 1L, 0L),
            (r[1], "4.17.21", DependencyDirectness.Direct, "", 0L, 0L)
        ], uses.Repositories.SelectMany(x => x.Uses.Select(u => (x.RepositoryId, u.Text, u.Directness, string.Join(">", u.Via), u.OpenFindings, u.UncertainFindings))));
        Assert.Equal([null, DeclaredReason.NoLockfile, null], uses.Repositories.SelectMany(x => x.Uses.Select(u => u.DeclaredReason)));
        Assert.Equal(3, uses.Total);
        var one = await ReadAsync(h, new ListPackageUsesRequest { Ecosystem = CE.Npm, Name = "lodash", Origin = PackageOrigin.Installed, Text = "4.17.21" });
        Assert.Equal([r[1]], one.Repositories.Select(x => x.RepositoryId));
        var paged = await ReadAsync(h, new ListPackageUsesRequest { Ecosystem = CE.Npm, Name = "lodash", Limit = 1 });
        Assert.Equal([r[2]], (await ReadAsync(h, new ListPackageUsesRequest { Ecosystem = CE.Npm, Name = "lodash", Limit = 1, Cursor = paged.NextCursor,
            Revision = paged.Revision })).Repositories.Select(x => x.RepositoryId));
    }

    // PEP 503, Cargo and NuGet spellings meet under the canonical name; one name in npm and PyPI stays two packages; Go module
    // paths that differ only by case stay two packages.
    [Fact]
    public async Task Canonical_names_join_spelling_variants_within_an_ecosystem_and_keep_ecosystems_and_case_sensitive_names_apart()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        var first = new EvidenceBuilder();
        var uv = first.File("uv.lock", E.Pypi, DependencyFileKind.Lockfile, "uv-lock-v1");
        first.Package(uv, "Django", "5.0.0", isDirect: true);
        var cargo = first.File("Cargo.lock", E.Cargo, DependencyFileKind.Lockfile, "cargo-lock-v4");
        first.Package(cargo, "serde_json", "1.0.0", isDirect: true);
        var nuget = first.File("packages.lock.json", E.Nuget, DependencyFileKind.Lockfile, "nuget-lock");
        first.Package(nuget, "Newtonsoft.Json", "13.0.1", isDirect: true);
        var npm = first.File("package-lock.json", E.Npm, DependencyFileKind.Lockfile, "npm-lock-v3");
        first.Package(npm, "django", "1.0.0", isDirect: true);
        var go = first.File("go.mod", E.Go, DependencyFileKind.Manifest, "go-mod");
        first.Requirement(go, "github.com/Foo/bar", "v1.0.0", DependencyReferenceKind.Version, sourceKind: null);
        var second = new EvidenceBuilder();
        var requirements = second.File("uv.lock", E.Pypi, DependencyFileKind.Lockfile, "uv-lock-v1");
        second.Package(requirements, "django", "5.0.0", isDirect: true);
        var crates = second.File("Cargo.lock", E.Cargo, DependencyFileKind.Lockfile, "cargo-lock-v4");
        second.Package(crates, "serde-json", "1.0.0", isDirect: true);
        var packages = second.File("packages.lock.json", E.Nuget, DependencyFileKind.Lockfile, "nuget-lock");
        second.Package(packages, "newtonsoft.json", "13.0.1", isDirect: true);
        var module = second.File("go.mod", E.Go, DependencyFileKind.Manifest, "go-mod");
        second.Requirement(module, "github.com/foo/bar", "v1.0.0", DependencyReferenceKind.Version, sourceKind: null);
        await h.ServeRepositoriesAsync(first.Output(), second.Output());

        foreach (var (ecosystem, name, canonical) in new[] { (CE.Pypi, "DJANGO", "django"), (CE.Cargo, "Serde_Json", "serde-json"), (CE.Nuget, "NEWTONSOFT.JSON", "newtonsoft.json") })
        {
            var usage = await ReadAsync(h, new GetPackageUsageRequest { Ecosystem = ecosystem, Name = name });
            Assert.Equal((canonical, 2L), (usage.CanonicalName, Assert.Single(usage.Versions).Repositories));
        }
        Assert.Equal(1L, Assert.Single((await ReadAsync(h, new GetPackageUsageRequest { Ecosystem = CE.Npm, Name = "django" })).Versions).Repositories);
        Assert.Equal(1L, Assert.Single((await ReadAsync(h, new GetPackageUsageRequest { Ecosystem = CE.Go, Name = "github.com/Foo/bar" })).Versions).Repositories);
        Assert.Equal(1L, Assert.Single((await ReadAsync(h, new GetPackageUsageRequest { Ecosystem = CE.Go, Name = "github.com/foo/bar" })).Versions).Repositories);

        var names = await ReadAsync(h, new CompletePackagesRequest { Prefix = "github.com/f" });
        Assert.Equal(["github.com/Foo/bar", "github.com/foo/bar"], names.Suggestions.Select(x => x.CanonicalName).Order(StringComparer.Ordinal));
        var django = await ReadAsync(h, new CompletePackagesRequest { Prefix = "Djan" });
        Assert.Equal([(CE.Npm, "django"), (CE.Pypi, "django")], django.Suggestions.Select(x => (x.Ecosystem, x.CanonicalName)));
    }

    // A .terraform.lock.hcl owns the .tf files of its directory, and records providers only. The provider the .tf declares shows
    // through the lock's installed instance; the modules it declares, which no lock records, stay declared uses in the usage, the
    // package directory and the repository's dependencies.
    [Fact]
    public async Task Terraform_modules_of_a_tf_file_a_lock_owns_stay_declared_and_its_providers_show_through_the_lock()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        var evidence = new EvidenceBuilder();
        var lockfile = evidence.File("infra/.terraform.lock.hcl", E.Terraform, DependencyFileKind.Lockfile, "terraform-lock");
        var aws = evidence.Package(lockfile, "registry.terraform.io/hashicorp/aws", "5.39.1", source: "registry.terraform.io", isDirect: true);
        evidence.Requirement(lockfile, "registry.terraform.io/hashicorp/aws", "~> 5.0", DependencyReferenceKind.Range, source: "registry.terraform.io", resolved: aws);
        var tf = evidence.File("infra/main.tf", E.Terraform, DependencyFileKind.Manifest, "terraform");
        evidence.Requirement(tf, "registry.terraform.io/hashicorp/aws", "~> 5.0", DependencyReferenceKind.Range, source: "registry.terraform.io");
        evidence.Requirement(tf, "terraform-aws-modules/vpc/aws", "~> 5.0", DependencyReferenceKind.Range);
        evidence.Requirement(tf, "app.terraform.io/acme/network/aws", "1.2.0", DependencyReferenceKind.Version, source: "app.terraform.io");
        evidence.Requirement(tf, "github.com/acme/terraform-modules", "v1.0.0", DependencyReferenceKind.Symbolic,
            Corfedo.Data.Entities.Intelligence.DependencySourceKind.Git, source: "github.com/acme/terraform-modules");
        var r = await h.ServeRepositoriesAsync(evidence.Output());
        await h.RunAsync();

        foreach (var (module, text) in new[] { ("terraform-aws-modules/vpc/aws", "~> 5.0"), ("app.terraform.io/acme/network/aws", "1.2.0"),
                     ("github.com/acme/terraform-modules", "v1.0.0") })
        {
            var usage = await ReadAsync(h, new GetPackageUsageRequest { Ecosystem = CE.Terraform, Name = module });
            Assert.Equal((PackageOrigin.Declared, text, 1L), Assert.Single(usage.Versions) is var version ? (version.Origin, version.Text, version.Repositories) : default);
        }
        var provider = await ReadAsync(h, new GetPackageUsageRequest { Ecosystem = CE.Terraform, Name = "registry.terraform.io/hashicorp/aws" });
        Assert.Equal((PackageOrigin.Installed, "5.39.1"), Assert.Single(provider.Versions) is var installed ? (installed.Origin, installed.Text) : default);

        await h.DirectoryAsync();
        var directory = await ReadAsync(h, new ListPackageDirectoryRequest { Ecosystem = CE.Terraform });
        Assert.Equal(["app.terraform.io/acme/network/aws", "github.com/acme/terraform-modules", "registry.terraform.io/hashicorp/aws", "terraform-aws-modules/vpc/aws"],
            directory.Rows.Select(x => x.CanonicalName).Order(StringComparer.Ordinal));
        Assert.All(directory.Rows, x => Assert.Equal((1L, 1L), (x.Repositories, x.Versions)));

        var repository = await ReadAsync(h, new ListRepositoryDependenciesRequest { RepositoryId = r[0], Ecosystem = CE.Terraform });
        Assert.Equal([("app.terraform.io/acme/network/aws", PackageOrigin.Declared, DeclaredReason.NotResolved),
                ("github.com/acme/terraform-modules", PackageOrigin.Declared, DeclaredReason.NotResolved),
                ("registry.terraform.io/hashicorp/aws", PackageOrigin.Installed, null), ("terraform-aws-modules/vpc/aws", PackageOrigin.Declared, DeclaredReason.NotResolved)],
            repository.Rows.Select(x => (x.CanonicalName, x.Origin, Assert.Single(x.Files).DeclaredReason)).Order());
    }

    // Terraform writes a provider source without a host for the public registry: hashicorp/aws, in any case, is the package the lock
    // records as registry.terraform.io/hashicorp/aws, and completion marks it as the exact name.
    [Fact]
    public async Task Terraform_provider_names_without_a_host_are_the_public_registry_providers()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        var evidence = new EvidenceBuilder();
        var lockfile = evidence.File(".terraform.lock.hcl", E.Terraform, DependencyFileKind.Lockfile, "terraform-lock");
        evidence.Package(lockfile, "registry.terraform.io/hashicorp/aws", "5.39.1", source: "registry.terraform.io", isDirect: true);
        await h.ServeRepositoriesAsync(evidence.Output());

        foreach (var name in new[] { "hashicorp/aws", "HashiCorp/AWS", "registry.terraform.io/hashicorp/aws" })
        {
            var usage = await ReadAsync(h, new GetPackageUsageRequest { Ecosystem = CE.Terraform, Name = name });
            Assert.Equal(("registry.terraform.io/hashicorp/aws", "5.39.1"), (usage.CanonicalName, Assert.Single(usage.Versions).Text));
        }
        var names = await ReadAsync(h, new CompletePackagesRequest { Prefix = "hashicorp/aws" });
        Assert.Equal((CE.Terraform, "registry.terraform.io/hashicorp/aws", true),
            Assert.Single(names.Suggestions) is var suggestion ? (suggestion.Ecosystem, suggestion.CanonicalName, suggestion.Exact) : default);
        var prefix = await ReadAsync(h, new CompletePackagesRequest { Prefix = "registry.terraform.io/hashi" });
        Assert.False(Assert.Single(prefix.Suggestions).Exact);
    }
}
