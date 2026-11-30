using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Contracts.Search;
using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.Reads;
using Corfedo.Intelligence.Tests.Vulnerabilities;
using static Corfedo.Intelligence.Tests.Dependencies.DependencyReadEvidence;
using E = Corfedo.Data.Entities.Intelligence.DependencyEcosystem;

namespace Corfedo.Intelligence.Tests.Dependencies.Packages;

[Trait("Category", "Integration")]
public sealed class DependencyQualifierTests
{
    // The serving build's lockfile decides depends_on: and its negation, with or without a version range; a manifest range
    // without a lockfile is undecided under a constraint, and a build without an applied projection is not analysed.
    [Fact]
    public async Task Depends_on_selects_repositories_by_the_applied_projection_of_the_searched_build()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        await h.ServeAsync(Lockfile(("4.17.21", true, "node_modules/lodash")));
        Assert.Equal((1, 0), await SelectAsync(h, "depends_on:npm/lodash"));
        Assert.Equal((1, 0), await SelectAsync(h, "depends_on:npm/lodash@^4.17.0"));
        Assert.Equal((1, 0), await SelectAsync(h, "depends_on:npm/lodash@4.17.21"));
        Assert.Equal((0, 0), await SelectAsync(h, "depends_on:npm/lodash@^5"));
        Assert.Equal((0, 0), await SelectAsync(h, "depends_on:npm/react"));
        Assert.Equal((0, 0), await SelectAsync(h, "-depends_on:npm/lodash"));
        Assert.Equal((1, 0), await SelectAsync(h, "-depends_on:npm/react"));
        // A search over a selected repository binds the qualifier into its continuation intent and reports the whole scope.
        await h.Serving.Forge.WaitForReadStateAsync();
        var page = (await h.Serving.Forge.Search(false).InvokeAsync(new SearchCodeRequest { Query = "depends_on:npm/lodash needle" },
            h.Serving.Forge.Identity.Authority, TestContext.Current.CancellationToken)).Page;
        Assert.Equal(1, page.Scope!.IncludedCount);

        await h.ServeAsync(Manifest("lodash", "^4.17.0"));
        Assert.Equal((1, 0), await SelectAsync(h, "depends_on:npm/lodash"));
        var uncertain = await PrepareAsync(h, "depends_on:npm/lodash@^4");
        Assert.Empty(uncertain.Repositories);
        var exclusion = Assert.Single(uncertain.Selection!.Summary().Exclusions);
        Assert.Equal(("depends_on", "npm/lodash@^4", false, ScopeExclusionReason.Uncertain, 1), (exclusion.Qualifier, exclusion.Value, exclusion.Negated, exclusion.Reason, exclusion.Repositories));

        await DropVersionAsync(h, h.RepositoryId);
        var pending = await PrepareAsync(h, "-depends_on:npm/react");
        Assert.Empty(pending.Repositories);
        exclusion = Assert.Single(pending.Selection!.Exclusions);
        Assert.Equal((true, ScopeExclusionReason.NotAnalysed), (exclusion.Negated, exclusion.Reason));

        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => PrepareAsync(h, "depends_on:nope/lodash"))).Code);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => PrepareAsync(h, "depends_on:npm/lodash@not-a-range"))).Code);
    }

    // A positive depends_on: carries the versions behind each match: the distinct installed versions of every lockfile newest first,
    // only those a constraint admits, or the declared range without an installed instance. -depends_on: carries none.
    [Fact]
    public async Task Depends_on_carries_the_versions_behind_each_match()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        var evidence = new EvidenceBuilder();
        foreach (var (path, versions) in new[] { ("package-lock.json", new[] { "4.9.0", "4.17.21" }), ("web/package-lock.json", new[] { "4.17.21", "4.10.0" }) })
        {
            var file = evidence.File(path, E.Npm, DependencyFileKind.Lockfile, "npm-lock-v3");
            foreach (var version in versions) evidence.Package(file, "lodash", version, location: "node_modules/lodash", isDirect: true);
        }
        await h.ServeAsync(evidence.Output());
        var read = await PrepareAsync(h, "depends_on:npm/lodash depends_on:npm/lodash@>=4.10");
        var dependencies = read.Selection!.Dependencies[h.RepositoryId];
        Assert.Equal([("npm/lodash", "lodash", "4.17.21,4.10.0,4.9.0", ""), ("npm/lodash@>=4.10", "lodash", "4.17.21,4.10.0", "")],
            dependencies.Select(x => (x.Value, x.Package, string.Join(',', x.Installed), string.Join(',', x.Declared))));
        Assert.Empty((await PrepareAsync(h, "-depends_on:npm/react")).Selection!.Dependencies);

        await h.ServeAsync(Manifest("lodash", "^4.17.0"));
        var declared = Assert.Single((await PrepareAsync(h, "depends_on:npm/lodash")).Selection!.Dependencies[h.RepositoryId]);
        Assert.Equal(("npm/lodash", "lodash", "", "^4.17.0"), (declared.Value, declared.Package, string.Join(',', declared.Installed), string.Join(',', declared.Declared)));
    }

    // Every ecosystem with a comparer takes comparisons, series and its native forms against the installed version; an exact
    // version is equal under the comparer.
    [Fact]
    public async Task Depends_on_compares_versions_in_every_ecosystem_with_a_comparer()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        var evidence = new EvidenceBuilder();
        foreach (var (ecosystem, format, name, version) in new[]
        {
            (E.Npm, "npm-lock-v3", "next", "16.4.0-canary.31"), (E.Pypi, "uv-lock", "django", "5.0.4"), (E.Cargo, "cargo-lock", "serde", "1.0.200"),
            (E.Go, "go-mod", "golang.org/x/net", "v0.9.1"), (E.Maven, "maven-lock", "org.yaml:snakeyaml", "2.2"),
            (E.Gradle, "gradle-lockfile", "com.google.guava:guava", "32.1.3-jre"), (E.Nuget, "nuget-lock", "Newtonsoft.Json", "13.0.3"),
            (E.Rubygems, "gemfile-lock", "rails", "7.1.3"), (E.Hex, "mix-lock", "plug", "1.15.2"), (E.Pub, "pubspec-lock", "http", "1.2.1"),
            (E.Packagist, "composer-lock", "symfony/console", "v6.4.1"), (E.Hackage, "stack-lock", "aeson", "2.2.1.0"),
            (E.Terraform, "terraform-lock", "registry.terraform.io/hashicorp/aws", "5.40.0"), (E.Swift, "swift-package-resolved", "swift-nio", "2.62.0")
        })
            evidence.Package(evidence.File($"{ecosystem}/lock", ecosystem, DependencyFileKind.Lockfile, format), name, version, isDirect: true);
        await h.ServeAsync(evidence.Output());
        foreach (var query in new[]
        {
            "npm/next@<16.4.1", "\"npm/next@>= 16.0.0, < 16.4.1\"", "npm/next@^16.4.0-canary.1", "pypi/django@>=5.0,<5.0.5", "pypi/django@~=5.0",
            "cargo/serde@^1.0.150", "cargo/serde@1.*", "go/golang.org/x/net@>=v0.9", "go/golang.org/x/net@0.9.1", "maven/org.yaml:snakeyaml@2.2.0",
            "maven/org.yaml:snakeyaml@[2.0,3.0)", "gradle/com.google.guava:guava@[32,33)", "gradle/com.google.guava:guava@>=32", "nuget/Newtonsoft.Json@[13.0,14.0)",
            "rubygems/rails@~>7.1", "hex/plug@~>1.15", "pub/http@^1.2.0", "packagist/symfony/console@^6.4||^7.0", "hackage/aeson@<2.3",
            "terraform/registry.terraform.io/hashicorp/aws@~>5.40", "terraform/registry.terraform.io/hashicorp/aws@>=5,<6", "swift/swift-nio@2.*"
        })
            Assert.True((1, 0) == await SelectAsync(h, "depends_on:" + query), query);
        foreach (var query in new[] { "npm/next@>=16.4.1", "cargo/serde@<1", "gradle/com.google.guava:guava@[33,)", "rubygems/rails@!=7.1.3", "pub/http@1.3.*",
            "terraform/registry.terraform.io/hashicorp/aws@~>5.41.0", "swift/swift-nio@<2.62.0" })
            Assert.True((0, 0) == await SelectAsync(h, "depends_on:" + query), query);
    }

    // A constraint the ecosystem cannot evaluate is an error, never an empty result: comparisons without a comparer, partial exact
    // versions, and text no grammar reads.
    [Fact]
    public async Task Depends_on_refuses_constraints_it_cannot_evaluate()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        await h.ServeAsync(Lockfile(("4.17.21", true, "node_modules/lodash")));
        foreach (var (query, message) in new[]
        {
            ("conan/zlib@>=1.3", "conan versions are compared as exact text"), ("cargo/serde@1.2", "1.2 is not a complete cargo version"),
            ("gradle/com.google.guava:guava@latest", "cannot read 'latest' as a gradle version"), ("cargo/serde@[1.0,2.0)", "cannot read '[1.0,2.0)' as a cargo version")
        })
        {
            var failure = await Assert.ThrowsAsync<OperationFailure>(() => PrepareAsync(h, "depends_on:" + query));
            Assert.Equal(FailureCode.InvalidArgument, failure.Code);
            Assert.Contains(message, failure.Message);
        }
        Assert.Equal((0, 0), await SelectAsync(h, "depends_on:docker/nginx@1.25-alpine"));
    }

    // An action release tag is its release and a moving tag its release series: the series matches when it lies inside the
    // constraint, does not when they are disjoint, and is undecided otherwise, like branches and commit pins. -depends_on: is the
    // exact complement of the decided repositories.
    [Fact]
    public async Task Depends_on_decides_action_refs_by_their_release_or_release_series()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        async Task ServeRefsAsync(params (string Ref, DependencyReferenceKind Kind)[] refs)
        {
            var evidence = new EvidenceBuilder();
            var workflow = evidence.File(".github/workflows/ci.yml", E.GithubActions, DependencyFileKind.Manifest, "github-workflow");
            foreach (var (reference, kind) in refs)
                evidence.Requirement(workflow, "actions/checkout", reference, kind, DependencySourceKind.Git, source: "actions/checkout");
            await h.ServeAsync(evidence.Output());
        }
        async Task ExpectAsync(string constraint, (int, int) positive, (int, int) negative)
        {
            Assert.True(positive == await SelectAsync(h, $"depends_on:github-actions/actions/checkout@{constraint}"), constraint);
            Assert.True(negative == await SelectAsync(h, $"-depends_on:github-actions/actions/checkout@{constraint}"), "-" + constraint);
        }

        await ServeRefsAsync(("v4.1.1", DependencyReferenceKind.Symbolic));
        Assert.Equal((1, 0), await SelectAsync(h, "depends_on:github-actions/actions/checkout"));
        await ExpectAsync("v4.1.1", (1, 0), (0, 0));
        await ExpectAsync(">=4", (1, 0), (0, 0));
        await ExpectAsync(">=4.2", (0, 0), (1, 0));

        await ServeRefsAsync(("v4", DependencyReferenceKind.Symbolic));
        await ExpectAsync(">=4", (1, 0), (0, 0));
        await ExpectAsync("4.*", (1, 0), (0, 0));
        await ExpectAsync(">=3.9,<5", (1, 0), (0, 0));
        await ExpectAsync("<4||>=5", (0, 0), (1, 0));
        await ExpectAsync("<4.2", (0, 1), (0, 1));
        await ExpectAsync("!=4.1.1", (0, 1), (0, 1));

        await ServeRefsAsync(("main", DependencyReferenceKind.Symbolic), ("8e5e7e5ab8b370d6c329ec480221332ada57f0ab", DependencyReferenceKind.Commit));
        await ExpectAsync(">=4", (0, 1), (0, 1));

        // One satisfying ref decides a match; without one, an undecided ref leaves the repository undecided.
        await ServeRefsAsync(("v4", DependencyReferenceKind.Symbolic), ("8e5e7e5ab8b370d6c329ec480221332ada57f0ab", DependencyReferenceKind.Commit));
        await ExpectAsync(">=4", (1, 0), (0, 0));
        await ExpectAsync("<4", (0, 1), (0, 1));
    }

    // Without an installed instance, a declaration decides a constraint only when it names the version the build uses: a strict
    // version or a Go require shown as declared (no lockfile installs or records it), without a supplied value or a condition. A
    // match carries the declarations that satisfied the constraint.
    [Fact]
    public async Task Depends_on_decides_fixed_declarations_without_a_lockfile()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        var go = new EvidenceBuilder();
        go.Requirement(go.File("go.mod", E.Go, DependencyFileKind.Manifest, "go-mod"), "golang.org/x/net", "v0.23.0", DependencyReferenceKind.Version,
            strength: DependencyStrength.Minimum);
        await h.ServeAsync(go.Output());
        Assert.Equal((1, 0), await SelectAsync(h, "depends_on:go/golang.org/x/net@>=0.23.0"));
        Assert.Equal((0, 0), await SelectAsync(h, "depends_on:go/golang.org/x/net@<0.23.0"));
        Assert.Equal((1, 0), await SelectAsync(h, "-depends_on:go/golang.org/x/net@<0.23.0"));

        var npm = new EvidenceBuilder();
        npm.Requirement(npm.File("package.json", E.Npm, DependencyFileKind.Manifest, "package-json"), "lodash", "4.17.21", DependencyReferenceKind.Version);
        npm.Requirement(npm.File("web/package.json", E.Npm, DependencyFileKind.Manifest, "package-json"), "lodash", "^4.0.0", DependencyReferenceKind.Range);
        await h.ServeAsync(npm.Output());
        var matched = Assert.Single((await PrepareAsync(h, "depends_on:npm/lodash@>=4.17")).Selection!.Dependencies[h.RepositoryId]);
        Assert.Equal(("", "4.17.21"), (string.Join(',', matched.Installed), string.Join(',', matched.Declared)));
        // The range cannot decide, so the repository is undecided when the fixed version does not satisfy the constraint.
        Assert.Equal((0, 1), await SelectAsync(h, "depends_on:npm/lodash@^5"));

        foreach (var (name, evidence) in new (string, EvidenceBuilder)[]
        {
            ("minimum", Nuget(x => x.Requirement(x.Files.Count - 1, "Newtonsoft.Json", "13.0.1", DependencyReferenceKind.Version, strength: DependencyStrength.Minimum))),
            ("supplied", Nuget(x => x.Requirement(x.Files.Count - 1, "Newtonsoft.Json", "", DependencyReferenceKind.Version, supplied: "[13.0.1]", suppliedPath: "Directory.Packages.props", version: "13.0.1"))),
            ("condition", Nuget(x => x.Requirement(x.Files.Count - 1, "Newtonsoft.Json", "[13.0.1]", DependencyReferenceKind.Version, version: "13.0.1", condition: "'$(TargetFramework)' == 'net8.0'")))
        })
        {
            await h.ServeAsync(evidence.Output());
            Assert.True((0, 1) == await SelectAsync(h, "depends_on:nuget/Newtonsoft.Json@>=13"), name);
        }

        // A covered manifest's requirement whose name the lockfile records is read through the lockfile; one whose name it does
        // not record is a declared use, decided by its fixed version, and so is a lockfile root requirement the lockfile does not
        // resolve.
        var covered = new EvidenceBuilder();
        var manifest = covered.File("package.json", E.Npm, DependencyFileKind.Manifest, "package-json");
        covered.Requirement(manifest, "lodash", "4.17.21", DependencyReferenceKind.Version);
        covered.Requirement(manifest, "react", "17.0.0", DependencyReferenceKind.Version);
        var lockfile = covered.File("package-lock.json", E.Npm, DependencyFileKind.Lockfile, "npm-lock-v3");
        covered.Package(lockfile, "react", "18.2.0", isDirect: true);
        covered.Requirement(lockfile, "espree", "9.3.2", DependencyReferenceKind.Version);
        await h.ServeAsync(covered.Output());
        Assert.Equal((1, 0), await SelectAsync(h, "depends_on:npm/lodash@>=4"));
        Assert.Equal((0, 0), await SelectAsync(h, "depends_on:npm/react@<18"));
        Assert.Equal((1, 0), await SelectAsync(h, "depends_on:npm/espree@9.3.2"));
    }

    // Terraform: an exact provider or registry module version in a .tf file no lockfile owns is the version the configuration
    // uses, so it decides a constraint; a range or no version leaves the repository undecided, and a provider in a .tf file beside
    // a .terraform.lock.hcl defers to the lock's installed version. The lock records no modules, so a module's exact version there
    // still decides.
    [Fact]
    public async Task Depends_on_decides_exact_terraform_declarations_without_a_lockfile()
    {
        const string aws = "registry.terraform.io/hashicorp/aws";
        await using var h = await VulnerabilityHarness.CreateAsync();
        async Task ServeDeclarationAsync(string constraint, DependencyReferenceKind kind)
        {
            var evidence = new EvidenceBuilder();
            evidence.Requirement(evidence.File("modules/vpc/versions.tf", E.Terraform, DependencyFileKind.Manifest, "terraform"), aws, constraint, kind,
                source: "registry.terraform.io", version: kind == DependencyReferenceKind.Version ? "5.40.0" : null);
            await h.ServeAsync(evidence.Output());
        }

        await ServeDeclarationAsync("= 5.40.0", DependencyReferenceKind.Version);
        Assert.Equal((1, 0), await SelectAsync(h, $"depends_on:terraform/{aws}@>=5"));
        Assert.Equal((0, 0), await SelectAsync(h, $"depends_on:terraform/{aws}@<5"));
        foreach (var constraint in new[] { "~> 5.0", "" })
        {
            await ServeDeclarationAsync(constraint, DependencyReferenceKind.Range);
            Assert.True((0, 1) == await SelectAsync(h, $"depends_on:terraform/{aws}@>=5"), constraint);
            Assert.True((1, 0) == await SelectAsync(h, $"depends_on:terraform/{aws}"), constraint);
        }

        var module = new EvidenceBuilder();
        module.Requirement(module.File("main.tf", E.Terraform, DependencyFileKind.Manifest, "terraform"), "terraform-aws-modules/vpc/aws", "5.1.0",
            DependencyReferenceKind.Version);
        await h.ServeAsync(module.Output());
        Assert.Equal((1, 0), await SelectAsync(h, "depends_on:terraform/terraform-aws-modules/vpc/aws@>=5"));
        Assert.Equal((0, 0), await SelectAsync(h, "depends_on:terraform/terraform-aws-modules/vpc/aws@<5"));

        var owned = new EvidenceBuilder();
        var lockfile = owned.File(".terraform.lock.hcl", E.Terraform, DependencyFileKind.Lockfile, "terraform-lock");
        var installed = owned.Package(lockfile, aws, "5.31.0", source: "registry.terraform.io", isDirect: true);
        owned.Requirement(lockfile, aws, "~> 5.0", DependencyReferenceKind.Range, source: "registry.terraform.io", resolved: installed);
        var versions = owned.File("versions.tf", E.Terraform, DependencyFileKind.Manifest, "terraform");
        owned.Requirement(versions, aws, "5.40.0", DependencyReferenceKind.Version, source: "registry.terraform.io");
        owned.Requirement(versions, "terraform-aws-modules/vpc/aws", "5.1.0", DependencyReferenceKind.Version);
        await h.ServeAsync(owned.Output());
        Assert.Equal((0, 0), await SelectAsync(h, $"depends_on:terraform/{aws}@>=5.40"));
        Assert.Equal((1, 0), await SelectAsync(h, $"depends_on:terraform/{aws}@>=5.31"));
        Assert.Equal((1, 0), await SelectAsync(h, "depends_on:terraform/terraform-aws-modules/vpc/aws@>=5"));
        Assert.Equal((0, 0), await SelectAsync(h, "depends_on:terraform/terraform-aws-modules/vpc/aws@<5"));
    }

    // A repository whose only occurrences of a crate are local (a workspace instance and a path requirement, or a path requirement
    // alone) does not depend on it, with or without a constraint, and is not undecided; a registry use of the same name matches.
    [Fact]
    public async Task Local_occurrences_do_not_match_depends_on()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        var workspace = new EvidenceBuilder();
        var manifest = workspace.File("app/Cargo.toml", E.Cargo, DependencyFileKind.Manifest, "cargo-toml");
        workspace.Requirement(manifest, "shared-utils", "../shared-utils", DependencyReferenceKind.Location, DependencySourceKind.Local, source: "../shared-utils");
        var lockfile = workspace.File("Cargo.lock", E.Cargo, DependencyFileKind.Lockfile, "cargo-lock-v4");
        workspace.Package(lockfile, "shared-utils", "0.1.0", DependencySourceKind.Local, null, DependencyReferenceKind.Location);
        var path = new EvidenceBuilder();
        path.Requirement(path.File("Cargo.toml", E.Cargo, DependencyFileKind.Manifest, "cargo-toml"), "shared-utils", "../shared-utils",
            DependencyReferenceKind.Location, DependencySourceKind.Local, source: "../shared-utils");
        foreach (var local in new[] { workspace, path })
        {
            await h.ServeAsync(local.Output());
            Assert.Equal((0, 0), await SelectAsync(h, "depends_on:cargo/shared-utils"));
            Assert.Equal((0, 0), await SelectAsync(h, "depends_on:cargo/shared-utils@>=0.1"));
            Assert.Equal((1, 0), await SelectAsync(h, "-depends_on:cargo/shared-utils"));
        }

        var registry = new EvidenceBuilder();
        registry.Package(registry.File("Cargo.lock", E.Cargo, DependencyFileKind.Lockfile, "cargo-lock-v4"), "shared-utils", "0.2.0", isDirect: true);
        await h.ServeAsync(registry.Output());
        Assert.Equal((1, 0), await SelectAsync(h, "depends_on:cargo/shared-utils"));
        Assert.Equal((1, 0), await SelectAsync(h, "depends_on:cargo/shared-utils@>=0.1"));
    }

    private static EvidenceBuilder Nuget(Action<EvidenceBuilder> declare)
    {
        var evidence = new EvidenceBuilder();
        evidence.File("App.csproj", E.Nuget, DependencyFileKind.Manifest, "msbuild-project");
        declare(evidence);
        return evidence;
    }

    private static async Task<(int Included, int Exclusions)> SelectAsync(VulnerabilityHarness h, string query)
    {
        var read = await PrepareAsync(h, query);
        return (read.Repositories.Count, read.Selection!.Exclusions.Sum(x => x.Repositories));
    }

    private static async Task<PreparedCodeRead> PrepareAsync(VulnerabilityHarness h, string query)
    {
        await h.Serving.Forge.WaitForReadStateAsync();
        return await h.Serving.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead { Qualifiers = CodeQueryParser.Parse(query).Scope });
    }
}
