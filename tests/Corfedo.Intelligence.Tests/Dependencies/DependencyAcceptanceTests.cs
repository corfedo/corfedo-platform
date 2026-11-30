using Corfedo.Runtime.Security;
using Corfedo.Contracts.Execution;
using System.Text.Json;
using Corfedo.Contracts.Dependencies;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Intelligence.Dependencies;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Evidence = Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Intelligence.Tests.Dependencies;

// Payloads produced by the engine (corfedo-deps golden payloads and indexer builds), accepted, published and projected by the
// executor, then read through the DependenciesRead handlers.
[Trait("Category", "Integration")]
public sealed class DependencyAcceptanceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Nested_npm_requirements_resolve_within_their_subtree_and_copies_stay_distinct()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync();
        await ServeAsync(f, node, "npm");
        var packages = await PackagesAsync(f);
        Assert.Equal([("node_modules/a/node_modules/lodash", "4.17.20"), ("node_modules/d/node_modules/lodash", "4.17.20"), ("node_modules/lodash", "4.17.21")],
            packages.Where(x => x.Name == "lodash").Select(x => (x.Location!, x.Version)));
        var requirements = await RequirementsAsync(f);
        // From a, d and b: the nearest node_modules; from c under b: the root copy, never a's or d's.
        Assert.Equal([(0, "lodash", 1), (4, "lodash", 5), (2, "lodash", 8), (3, "lodash", 8)],
            requirements.Where(x => x.Name == "lodash" && x.FromPackage is not null).Select(x => (x.FromPackage!.Value, x.Name, x.ResolvedPackage!.Value)).OrderBy(x => x.Item3).ThenBy(x => x.Item1));
        // An alias is named by the package it installs.
        Assert.Equal(("npm:lodash@4.17.21", "4.17.21"), requirements.Where(x => x.Name == "lodash" && x.FromPackage is null).Select(x => (x.Constraint, x.Specification.Version)).Single());
        Assert.All(requirements.Where(x => x.Name is "missing" or "e"), x => Assert.Equal(((int?)null, (DependencyResolution?)null), (x.ResolvedPackage, x.Resolution)));
        Assert.All(requirements.Where(x => x.ResolvedPackage is not null), x => Assert.Equal(DependencyResolution.LockfilePath, x.Resolution!.Value));
    }

    [Fact]
    public async Task Yarn_and_pnpm_requirements_resolve_to_their_locked_entry_among_two_versions()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync();
        foreach (var (payload, name, expected) in new[]
        {
            ("yarn-classic", "lodash", new[] { ("^4.17.20", "4.17.21"), ("^3.0.0", "3.10.1") }),
            ("yarn-berry", "lodash", [("npm:^4.17.21", "4.17.21"), ("^3.0.0", "3.10.1")]),
            ("pnpm-v9", "react", [("^17.0.0", "17.0.2"), ("17.0.2", "17.0.2"), ("18.2.0", "18.2.0")])
        })
        {
            await ServeAsync(f, node, payload);
            var packages = await PackagesAsync(f);
            var resolved = (await RequirementsAsync(f)).Where(x => x.Name == name)
                .Select(x => (x.Constraint, packages[x.ResolvedPackage!.Value].Version, x.Resolution!.Value)).ToArray();
            Assert.Equal(expected.Select(x => (x.Item1, x.Item2, DependencyResolution.LockfileEntry)), resolved);
        }
    }

    [Fact]
    public async Task Unreadable_dependency_files_give_partial_coverage_and_the_build_still_serves()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync();
        var build = await ServeAsync(f, node, "outcomes");
        var coverage = await SendAsync(f, new GetDependencyCoverageRequest { RepositoryId = f.RepositoryId });
        Assert.Equal((DependencyCoverageState.Partial, build), (coverage.State, coverage.BuildId!.Value));
        Assert.Equal([("binary/Cargo.toml", DependencyFileOutcome.NotUtf8, null), ("large/composer.json", DependencyFileOutcome.Oversized, null),
            ("malformed/package.json", DependencyFileOutcome.Malformed, "syntax"), ("old/package-lock.json", DependencyFileOutcome.UnsupportedFormat, "lockfile-version")],
            coverage.Issues.Select(x => (x.Path, x.Outcome, x.Code)));
        Assert.Equal("example.org/dep", Assert.Single(await RequirementsAsync(f)).Name);
    }

    // An indexer build whose first lockfile's evidence fills over half of the 16 MiB budget: its 55,000 packages are imported in
    // one projection, the second lockfile is budget_exceeded without evidence, and the manifest after it is still parsed.
    [Fact]
    public async Task A_lockfile_over_the_evidence_budget_gives_partial_coverage_and_the_build_still_serves()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync();
        var build = await ServeAsync(f, node, "budget");
        var coverage = await SendAsync(f, new GetDependencyCoverageRequest { RepositoryId = f.RepositoryId });
        Assert.Equal((DependencyCoverageState.Partial, build), (coverage.State, coverage.BuildId!.Value));
        Assert.Equal([("b/package-lock.json", DependencyFileOutcome.BudgetExceeded, (string?)null)], coverage.Issues.Select(x => (x.Path, x.Outcome, x.Code)));
        await using var check = f.Forge.Identity.TenantDb();
        Assert.Equal(55_000, await check.DependencyPackages.CountAsync(x => x.BuildId == build && x.FileOrdinal == 0, Ct));
        Assert.Equal(55_000, await check.DependencyPackages.CountAsync(Ct));
        Assert.Equal("x", Assert.Single(await RequirementsAsync(f)).Name);
    }

    // Each lockfile's hashes keep their own kind, and git, local and registry sources keep their references.
    [Fact]
    public async Task Lockfiles_project_hash_kinds_and_sources_with_commit_references()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync();
        var commit = "4c129667b24f3d6a0e9e2d1c8a8b4b3e7f6a1e88";
        foreach (var (payload, kinds) in new (string, (DependencyHashKind, long)[])[]
        {
            ("npm", [(DependencyHashKind.NpmIntegrity, 2)]),
            ("yarn-classic", [(DependencyHashKind.NpmIntegrity, 1), (DependencyHashKind.YarnTarballSha1, 2)]),
            ("yarn-berry", [(DependencyHashKind.YarnCacheChecksum, 1)]),
            ("pnpm-v9", [(DependencyHashKind.NpmIntegrity, 4)]),
            ("cargo", [(DependencyHashKind.CargoCrate, 1)]),
            ("pypi", [(DependencyHashKind.PythonDistribution, 2)]),
            ("nuget", [(DependencyHashKind.NugetContent, 4)]),
            ("rubygems", [(DependencyHashKind.GemFile, 3)])
        })
        {
            await ServeAsync(f, node, payload);
            var coverage = await SendAsync(f, new GetDependencyCoverageRequest { RepositoryId = f.RepositoryId });
            Assert.Equal(kinds, coverage.RecordedHashes.Select(x => (x.Kind, x.Rows)));
            var packages = await PackagesAsync(f);
            if (payload is not ("pnpm-v9" or "nuget"))
                Assert.Contains(packages, x => x.Provenance is { SourceKind: DependencySourceKind.Git, ReferenceKind: DependencyReferenceKind.Commit } && x.Provenance.Reference == commit);
            if (payload == "npm")
                Assert.Equal([DependencyHashAlgorithm.Sha1, DependencyHashAlgorithm.Sha512], packages[0].RecordedHashes.Select(x => x.Algorithm!.Value));
            if (payload is "cargo" or "rubygems")
                Assert.Contains(packages, x => x.Provenance.SourceKind == DependencySourceKind.Local);
            if (payload == "cargo")
                Assert.Equal((DependencySourceKind.Registry, "registry+https://github.com/rust-lang/crates.io-index", DependencyHashKind.CargoCrate),
                    (packages[2].Provenance.SourceKind!.Value, packages[2].Provenance.Source!, Assert.Single(packages[2].RecordedHashes).Kind));
        }
    }

    [Fact]
    public async Task Requirements_txt_hashes_belong_to_their_requirement_and_go_sum_links_only_the_required_version()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync();
        await ServeAsync(f, node, "requirements");
        var requests = (await RequirementsAsync(f))[0];
        Assert.Equal(("requests", "==2.31.0", DependencyReferenceKind.Version), (requests.Name, requests.Constraint, requests.Provenance.ReferenceKind!.Value));
        Assert.Equal([("requirements.txt", DependencyHashKind.PythonDistribution), ("requirements.txt", DependencyHashKind.PythonDistribution)],
            requests.RecordedHashes.Select(x => (x.Path, x.Kind)));

        await ServeAsync(f, node, "go-sum");
        Assert.Empty(await PackagesAsync(f));
        var go = await RequirementsAsync(f);
        Assert.Equal([DependencyHashKind.GoModuleH1, DependencyHashKind.GoModH1], go[0].RecordedHashes.Select(x => x.Kind));
        Assert.Empty(go[1].RecordedHashes);
        var coverage = await SendAsync(f, new GetDependencyCoverageRequest { RepositoryId = f.RepositoryId });
        // The /go.mod-only v1.2.0 row and the unrequired module.
        Assert.Equal(2, coverage.UnlinkedChecksumRows);
        Assert.Equal([(DependencyReferenceClass.ExactVersionWithRecordedHash, 1L), (DependencyReferenceClass.Local, 1L)],
            coverage.ReferenceClasses.Select(x => (x.Class, x.Rows)));
        Assert.DoesNotContain(coverage.ReferenceClasses, x => x.Population == DependencyPopulation.Installed);
    }

    [Fact]
    public async Task Terraform_lock_providers_and_docker_digests_keep_their_identity()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync();
        await ServeAsync(f, node, "terraform-lock");
        var providers = await PackagesAsync(f);
        Assert.Equal(["registry.terraform.io/hashicorp/aws", "registry.opentofu.org/hashicorp/random"], providers.Select(x => x.Name));
        Assert.Equal([DependencyHashKind.TerraformH1, DependencyHashKind.TerraformZip], providers[0].RecordedHashes.Select(x => x.Kind));
        var constraint = (await RequirementsAsync(f))[0];
        Assert.Equal(("registry.terraform.io/hashicorp/aws", "~> 5.0", (int?)null, (int?)0), (constraint.Name, constraint.Constraint, constraint.FromPackage, constraint.ResolvedPackage));

        await ServeAsync(f, node, "docker");
        var image = (await RequirementsAsync(f))[2];
        Assert.Equal(("registry.example.org:5000/team/app", "1.4", DependencySourceKind.Oci, DependencyReferenceKind.Digest),
            (image.Name, image.Constraint, image.Provenance.SourceKind!.Value, image.Provenance.ReferenceKind!.Value));
        Assert.StartsWith("sha256:0f1e2d3c", image.Provenance.Reference, StringComparison.Ordinal);
    }

    // A workflow and a composite action: one declared requirement per uses, owner/repo namespaces, no packages. A full SHA is
    // Commit; tags, branches and an abbreviated SHA are Movable; ./ and $/ are Local; docker:// references are Docker images.
    [Fact]
    public async Task GitHub_Actions_uses_references_project_as_requirements_with_their_reference_classes()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync();
        await ServeAsync(f, node, "github-actions");
        Assert.Empty(await PackagesAsync(f));
        var requirements = await RequirementsAsync(f);
        Assert.All(requirements, x => Assert.Equal((DependencyKind.Build, (int?)null), (x.Kind!.Value, x.FromPackage)));
        var actions = requirements.Where(x => x.Ecosystem == DependencyEcosystem.GithubActions)
            .Select(x => (x.Name, x.Namespace, x.Constraint, x.Provenance.SourceKind!.Value, x.Provenance.ReferenceKind!.Value)).ToArray();
        Assert.Equal(
        [
            ("actions/checkout", "actions/checkout", "11bd71901bbe5b1630ceea73d27597364c9af683", DependencySourceKind.Git, DependencyReferenceKind.Commit),
            ("actions/setup-node", "actions/setup-node", "v4", DependencySourceKind.Git, DependencyReferenceKind.Symbolic),
            ("octo-org/tools", "octo-org/tools", "main", DependencySourceKind.Git, DependencyReferenceKind.Symbolic),
            ("actions/cache", "actions/cache", "11bd719", DependencySourceKind.Git, DependencyReferenceKind.Symbolic),
            ("github/codeql-action/init", "github/codeql-action", "v3.27.0", DependencySourceKind.Git, DependencyReferenceKind.Symbolic),
            ("./.github/actions/build", null, "", DependencySourceKind.Local, DependencyReferenceKind.Location),
            ("$/tools/setup", null, "", DependencySourceKind.Local, DependencyReferenceKind.Location),
            ("octo-org/workflows/.github/workflows/release.yml", "octo-org/workflows", "v2", DependencySourceKind.Git, DependencyReferenceKind.Symbolic),
            ("actions/setup-python", "actions/setup-python", "v5", DependencySourceKind.Git, DependencyReferenceKind.Symbolic),
            ("./tools/cache", null, "", DependencySourceKind.Local, DependencyReferenceKind.Location),
        ], actions);
        var images = requirements.Where(x => x.Ecosystem == DependencyEcosystem.Docker).ToArray();
        Assert.Equal([("alpine", "3.20", DependencyReferenceKind.Symbolic), ("ghcr.io/octo-org/lint", "", DependencyReferenceKind.Digest)],
            images.Select(x => (x.Name, x.Constraint, x.Provenance.ReferenceKind!.Value)));
        Assert.All(images, x => Assert.Equal(".github/workflows/ci.yml", x.Path));
        var coverage = await SendAsync(f, new GetDependencyCoverageRequest { RepositoryId = f.RepositoryId });
        Assert.Equal(DependencyCoverageState.Scanned, coverage.State);
        Assert.Equal([DependencyEcosystem.GithubActions], coverage.Ecosystems);
        Assert.Equal(
        [
            (DependencyEcosystem.Docker, DependencyReferenceClass.Digest, 1L), (DependencyEcosystem.Docker, DependencyReferenceClass.Movable, 1L),
            (DependencyEcosystem.GithubActions, DependencyReferenceClass.Commit, 1L), (DependencyEcosystem.GithubActions, DependencyReferenceClass.Movable, 6L),
            (DependencyEcosystem.GithubActions, DependencyReferenceClass.Local, 3L),
        ], coverage.ReferenceClasses.Select(x => (x.Ecosystem, x.Class, x.Rows)));
        Assert.All(coverage.ReferenceClasses, x => Assert.Equal(DependencyPopulation.Declared, x.Population));
    }

    // A uv workspace: edges of its members make packages direct, two numpy versions resolve by version and source, a Git
    // source keeps its locked commit, and each sdist and wheel hash is a python-distribution hash of its package.
    [Fact]
    public async Task Uv_lock_edges_resolve_by_name_version_and_source_and_member_edges_mark_direct_packages()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync();
        await ServeAsync(f, node, "uv");
        var file = Assert.Single((await SendAsync(f, new ListDependencyFilesRequest { RepositoryId = f.RepositoryId })).Files);
        Assert.Equal(("uv.lock", DependencyEcosystem.Pypi, DependencyFileKind.Lockfile, "uv-lock-v1", DependencyFileOutcome.Parsed),
            (file.Path, file.Ecosystem, file.Kind, file.Format, file.Outcome));
        var packages = await PackagesAsync(f);
        Assert.Equal(
        [
            ("anyio", "4.6.2", true), ("idna", "3.10", false), ("numpy", "2.0.2", true), ("numpy", "2.1.3", true), ("pytest", "8.3.3", true),
            ("service", "0.1.0", false), ("shared", "", true), ("toolkit", "1.2.0", true),
        ], packages.Select(x => (x.Name, x.Version, x.IsDirect!.Value)));
        Assert.Equal((DependencySourceKind.Git, "https://github.com/example/toolkit", DependencyReferenceKind.Commit, "4c1296677c5bf4d0e3cda27e8cb2c3a4b6f1e88f"),
            (packages[7].Provenance.SourceKind!.Value, packages[7].Provenance.Source!, packages[7].Provenance.ReferenceKind!.Value, packages[7].Provenance.Reference!));
        Assert.Equal((DependencySourceKind.Local, "libs/shared", DependencyReferenceKind.Location),
            (packages[6].Provenance.SourceKind!.Value, packages[6].Provenance.Source!, packages[6].Provenance.ReferenceKind!.Value));
        var requirements = await RequirementsAsync(f);
        Assert.Equal(
        [
            (0, "idna", "", DependencyKind.Runtime, 1), (5, "anyio", "", DependencyKind.Runtime, 0), (5, "shared", "", DependencyKind.Runtime, 6),
            (5, "numpy", "2.0.2", DependencyKind.Optional, 2), (5, "numpy", "2.1.3", DependencyKind.Optional, 3), (5, "pytest", "", DependencyKind.Dev, 4),
            (6, "toolkit", "", DependencyKind.Runtime, 7),
        ], requirements.Select(x => (x.FromPackage!.Value, x.Name, x.Constraint, x.Kind!.Value, x.ResolvedPackage!.Value)));
        Assert.All(requirements, x => Assert.Equal(DependencyResolution.LockfileName, x.Resolution!.Value));
        Assert.Equal([2, 1, 0, 0, 0, 0, 0, 0], packages.Select(x => x.RecordedHashes.Count));
        Assert.All(packages.SelectMany(x => x.RecordedHashes),
            x => Assert.Equal((DependencyHashKind.PythonDistribution, DependencyHashAlgorithm.Sha256), (x.Kind, x.Algorithm!.Value)));
    }

    // An indexer build with a valid workflow, invalid YAML, an expression in uses and workflows in nested directories.
    [Fact]
    public async Task Unreadable_GitHub_Actions_files_give_partial_coverage_and_nested_workflows_are_not_recognized()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync();
        var build = await ServeAsync(f, node, "actions-outcomes");
        var coverage = await SendAsync(f, new GetDependencyCoverageRequest { RepositoryId = f.RepositoryId });
        Assert.Equal((DependencyCoverageState.Partial, build), (coverage.State, coverage.BuildId!.Value));
        Assert.Equal([(".github/actions/setup/action.yml", DependencyFileOutcome.UnsupportedFormat, "uses-form"),
            (".github/workflows/broken.yml", DependencyFileOutcome.Malformed, "syntax")], coverage.Issues.Select(x => (x.Path, x.Outcome, x.Code)));
        var files = await SendAsync(f, new ListDependencyFilesRequest { RepositoryId = f.RepositoryId });
        Assert.Equal([".github/actions/setup/action.yml", ".github/workflows/broken.yml", ".github/workflows/ci.yml"], files.Files.Select(x => x.Path));
        var requirement = Assert.Single(await RequirementsAsync(f));
        Assert.Equal(("actions/checkout", "v4"), (requirement.Name, requirement.Constraint));
    }

    // The engine inputs carry user:token, deploy:secret, u:p, user:pw and token query parameters.
    [Fact]
    public async Task Credentials_in_url_userinfo_or_queries_appear_in_no_payload_string_or_projected_row()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync();
        string[] secrets = ["token", "secret", "user:", "u:p@", ":pw@"];
        foreach (var payload in new[] { "npm", "cargo", "terraform-lock", "yarn-classic" })
        {
            var text = DependencyPayloads.Engine(payload).ToJsonString();
            Assert.All(secrets, x => Assert.DoesNotContain(x, text, StringComparison.OrdinalIgnoreCase));
            await ServeAsync(f, node, payload);
            var rows = JsonSerializer.Serialize(new object[] { await PackagesAsync(f), await RequirementsAsync(f) });
            Assert.All(secrets, x => Assert.DoesNotContain(x, rows, StringComparison.OrdinalIgnoreCase));
        }
        await using var db = f.Forge.Identity.SystemDb();
        var stored = await db.Database.SqlQuery<string>($"""
            SELECT concat_ws(' ', "Name", "Constraint", "Source", "Reference") AS "Value" FROM intelligence.dependency_requirements
            UNION ALL SELECT concat_ws(' ', "Name", "Version", "Location", "Source", "Reference") FROM intelligence.dependency_packages
            """).ToListAsync(Ct);
        Assert.NotEmpty(stored);
        Assert.All(stored, row => Assert.All(secrets, x => Assert.DoesNotContain(x, row, StringComparison.OrdinalIgnoreCase)));
    }

    // After cutover the previous serving build is retained and keeps its version; once retention ends, a run with nothing to
    // project prunes it.
    [Fact]
    public async Task Cutover_keeps_the_retained_version_and_retention_expiry_prunes_it_without_a_projection()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync();
        var first = await ServeAsync(f, node, "npm");
        var second = await ServeAsync(f, node, "cargo");
        await using (var check = f.Forge.Identity.TenantDb())
        {
            Assert.Equal(first, (await check.RepositoryPublications.SingleAsync(Ct)).RetainedBuildId);
            Assert.Equal(new[] { first, second }.Order(), (await check.DependencyProjectionVersions.Select(x => x.BuildId).ToArrayAsync(Ct)).Order());
        }
        await using (var db = f.Forge.Identity.TenantDb())
        {
            var publication = await db.RepositoryPublications.SingleAsync(Ct);
            publication.RetainedBuildId = null; publication.RetainUntil = null;
            await db.SaveChangesAsync(Ct);
        }
        await using (var db = DependencyProjectionTests.Db(f)) Assert.Empty(await DependencyProjection.TargetsAsync(db, f.RepositoryId, Ct));
        Assert.Equal(JobResultKind.Completed, (await DependencyProjectionTests.RunAsync(f)).Kind);
        await using var after = f.Forge.Identity.TenantDb();
        Assert.Equal([second], await after.DependencyProjectionVersions.Select(x => x.BuildId).ToArrayAsync(Ct));
        Assert.Empty(await after.DependencyPackages.Where(x => x.BuildId == first).ToArrayAsync(Ct));
    }

    [Fact]
    public async Task Check_constraints_reject_an_ownerless_hash_a_reference_without_its_kind_a_location_without_url_or_local_source_and_ownership_outside_parsed_manifests()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync();
        var build = await ServeAsync(f, node, "npm");
        var tenant = f.Tenant; var repository = f.RepositoryId;
        async Task<string> RejectedAsync(FormattableString sql)
        {
            await using var db = f.Forge.Identity.SystemDb();
            var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlAsync(sql, Ct));
            return error.ConstraintName!;
        }
        Assert.Equal("dependency_hash_values", await RejectedAsync($"""
            INSERT INTO intelligence.dependency_hashes ("TenantId", "RepositoryId", "BuildId", "HashOrdinal", "FileOrdinal", "Kind", "Value")
            VALUES ({tenant}, {repository}, {build}, 100, 0, {(short)Evidence.DependencyHashKind.NpmIntegrity}, 'sha512-AA==')
            """));
        Assert.Equal("dependency_package_values", await RejectedAsync($"""
            INSERT INTO intelligence.dependency_packages ("TenantId", "RepositoryId", "BuildId", "PackageOrdinal", "FileOrdinal", "Ecosystem", "Name", "CanonicalName", "Version", "Reference", "Directness", "ContextOrdinals")
            VALUES ({tenant}, {repository}, {build}, 100, 0, 0, 'x', 'x', '1.0.0', 'main', 2, ARRAY[]::integer[])
            """));
        Assert.Equal("dependency_package_values", await RejectedAsync($"""
            INSERT INTO intelligence.dependency_packages ("TenantId", "RepositoryId", "BuildId", "PackageOrdinal", "FileOrdinal", "Ecosystem", "Name", "CanonicalName", "Version", "SourceKind", "ReferenceKind", "Directness", "ContextOrdinals")
            VALUES ({tenant}, {repository}, {build}, 100, 0, 0, 'x', 'x', '1.0.0', {(short)Evidence.DependencySourceKind.Registry}, {(short)Evidence.DependencyReferenceKind.Location}, 2, ARRAY[]::integer[])
            """));
        Assert.Equal("dependency_file_values", await RejectedAsync($"""
            INSERT INTO intelligence.dependency_files ("TenantId", "RepositoryId", "BuildId", "FileOrdinal", "Path", "Ecosystem", "Kind", "Format", "Bytes", "Outcome", "Ownership")
            VALUES ({tenant}, {repository}, {build}, 100, 'x/package-lock.json', 0, {(int)Evidence.DependencyFileKind.Lockfile}, 'npm-lock-v3', 1,
                {(int)Evidence.DependencyFileOutcome.Parsed}, {(short)Evidence.ManifestOwnership.Owned})
            """));
        Assert.Equal("dependency_file_values", await RejectedAsync($"""
            INSERT INTO intelligence.dependency_files ("TenantId", "RepositoryId", "BuildId", "FileOrdinal", "Path", "Ecosystem", "Kind", "Format", "Bytes", "Outcome")
            VALUES ({tenant}, {repository}, {build}, 100, 'x/package.json', 0, {(int)Evidence.DependencyFileKind.Manifest}, 'package-json', 1,
                {(int)Evidence.DependencyFileOutcome.Parsed})
            """));
        Assert.Equal("dependency_file_values", await RejectedAsync($"""
            INSERT INTO intelligence.dependency_files ("TenantId", "RepositoryId", "BuildId", "FileOrdinal", "Path", "Ecosystem", "Kind", "Format", "Bytes", "Outcome", "Ownership", "CoveringLockfileOrdinal")
            VALUES ({tenant}, {repository}, {build}, 100, 'x/package.json', 0, {(int)Evidence.DependencyFileKind.Manifest}, 'package-json', 1,
                {(int)Evidence.DependencyFileOutcome.Parsed}, {(short)Evidence.ManifestOwnership.NotEstablished}, 0)
            """));
        Assert.Equal("dependency_requirement_values", await RejectedAsync($"""
            INSERT INTO intelligence.dependency_requirements ("TenantId", "RepositoryId", "BuildId", "RequirementOrdinal", "FileOrdinal", "Ecosystem", "Name", "CanonicalName", "Constraint", "ReferenceKind", "RecordedByLockfile")
            VALUES ({tenant}, {repository}, {build}, 100, 0, 0, 'x', 'x', '', {(short)Evidence.DependencyReferenceKind.Location}, false)
            """));
    }

    // Accepts the payload, publishes the build and runs the projection job; returns the serving build. A build retained by
    // an earlier cutover is first released, as retention expiry does, so the node has room for the new build.
    private static async Task<Guid> ServeAsync(ServingFixture f, RegisterNodeRequest node, string payload)
    {
        await using (var db = f.Forge.Identity.TenantDb())
            if (await db.RepositoryPublications.SingleOrDefaultAsync(Ct) is { RetainedBuildId: not null } publication)
            {
                publication.RetainedBuildId = null; publication.RetainUntil = null;
                await db.SaveChangesAsync(Ct);
            }
        var build = await f.AcceptAsync(dependencies: DependencyPayloads.Engine(payload));
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        Assert.True(await f.PublishAsync(build));
        Assert.Equal(JobResultKind.Completed, (await DependencyProjectionTests.RunAsync(f)).Kind);
        return build.TargetBuildId;
    }

    private static async Task<List<DependencyPackageRow>> PackagesAsync(ServingFixture f)
    {
        var rows = new List<DependencyPackageRow>(); ListDependencyPackagesResponse? page = null;
        do
        {
            page = await SendAsync(f, new ListDependencyPackagesRequest { RepositoryId = f.RepositoryId, BuildId = page?.BuildId, AfterOrdinal = page?.NextOrdinal });
            rows.AddRange(page.Packages);
        } while (page.NextOrdinal is not null);
        return rows;
    }

    private static async Task<List<DependencyRequirementRow>> RequirementsAsync(ServingFixture f)
    {
        var rows = new List<DependencyRequirementRow>(); ListDependencyRequirementsResponse? page = null;
        do
        {
            page = await SendAsync(f, new ListDependencyRequirementsRequest { RepositoryId = f.RepositoryId, BuildId = page?.BuildId, AfterOrdinal = page?.NextOrdinal });
            rows.AddRange(page.Requirements);
        } while (page.NextOrdinal is not null);
        return rows;
    }

    private static async Task<T> SendAsync<T>(ServingFixture f, IOperation<T> request) =>
        await f.Forge.GatewayDestination.InvokeAsync(request, new TrustedInvocation(AccessTransport.TestSender(), f.Forge.Identity.Authority), Ct);
}
