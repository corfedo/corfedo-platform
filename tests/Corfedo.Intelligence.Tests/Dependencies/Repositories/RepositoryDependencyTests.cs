using System.Text.Json.Nodes;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Vulnerabilities;
using Corfedo.Intelligence.Tests.Advisories;
using Corfedo.Intelligence.Tests.Vulnerabilities;
using static Corfedo.Intelligence.Tests.Dependencies.DependencyReadEvidence;
using CE = Corfedo.Contracts.Dependencies.DependencyEcosystem;
using DependencyFileKind = Corfedo.Data.Entities.Intelligence.DependencyFileKind;
using DependencyReferenceKind = Corfedo.Data.Entities.Intelligence.DependencyReferenceKind;
using DependencySourceKind = Corfedo.Data.Entities.Intelligence.DependencySourceKind;
using E = Corfedo.Data.Entities.Intelligence.DependencyEcosystem;

namespace Corfedo.Intelligence.Tests.Dependencies.Repositories;

[Trait("Category", "Integration")]
public sealed class RepositoryDependencyTests
{
    // package-lock.json has root → left → vuln and a local package; site/package.json declares foo at an exact version no lockfile
    // records. vuln and foo each have an open finding; the local package is repository structure and not listed.
    [Fact]
    public async Task Occurrences_carry_directness_findings_and_whether_they_are_checked_with_filters_and_paging()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        await h.AdvisoriesAsync("mixed", OsvFixtures.Record("GHSA-vuln-vuln-vuln", "2026-02-01T00:00:00Z", affected: new JsonArray(
            Affected("vuln", "2.0.0"), Affected("foo", "1.7.0"))));
        var evidence = new EvidenceBuilder();
        var packages = NpmLock(evidence, "package-lock.json", "root>left", "left>vuln");
        evidence.Package(0, "mine", "0.1.0", sourceKind: DependencySourceKind.Local, location: "node_modules/mine");
        var site = evidence.File("site/package.json", E.Npm, DependencyFileKind.Manifest, "package-json");
        evidence.Requirement(site, "foo", "1.4.3", DependencyReferenceKind.Version);
        await h.ServeAsync(evidence.Output());
        await h.RunAsync();

        var all = await ListAsync(h, new() { RepositoryId = h.RepositoryId });
        Assert.Equal((DependencyCoverageState.Scanned, RepositorySecurityState.Scanned, (string?)null), (all.State, all.SecurityState, all.NextCursor));
        Assert.Equal([
            ("foo", PackageOrigin.Declared, "1.4.3", DependencyDirectness.Direct, "site/package.json", AdvisoryCheck.Checked, 1L, 0L),
            ("left", PackageOrigin.Installed, "1.0.0", DependencyDirectness.Direct, "package-lock.json", AdvisoryCheck.Checked, 0L, 0L),
            ("vuln", PackageOrigin.Installed, "1.0.0", DependencyDirectness.Transitive, "package-lock.json", AdvisoryCheck.Checked, 1L, 0L)
        ], all.Rows.Select(x => (x.CanonicalName, x.Origin, x.Text, x.Directness, x.Files.Single().Path, x.Security!.Check, x.Security.OpenFindings, x.Security.UncertainFindings)));
        Assert.Equal(packages["vuln"], all.Rows[2].Files.Single().Uses.Single().Ordinal);
        Assert.Equal(SecuritySeverity.Unknown, all.Rows[2].Security!.Severity);
        Assert.Null(all.Rows[1].Security!.Severity);

        async Task<string[]> Names(ListRepositoryDependenciesRequest request) => [.. (await ListAsync(h, request)).Rows.Select(x => x.CanonicalName)];
        Assert.Equal(["vuln"], await Names(new() { RepositoryId = h.RepositoryId, Query = " UL " }));
        Assert.Equal(["foo"], await Names(new() { RepositoryId = h.RepositoryId, Version = "1.4.3" }));
        Assert.Equal(["left", "vuln"], await Names(new() { RepositoryId = h.RepositoryId, Version = "1.0.0" }));
        Assert.Equal(["vuln"], await Names(new() { RepositoryId = h.RepositoryId, Directness = DependencyDirectness.Transitive }));
        Assert.Equal(["foo", "vuln"], await Names(new() { RepositoryId = h.RepositoryId, Vulnerable = true }));
        Assert.Equal(["vuln"], await Names(new() { RepositoryId = h.RepositoryId, Ecosystem = CE.Npm, Package = "vuln" }));
        Assert.Empty(await Names(new() { RepositoryId = h.RepositoryId, Ecosystem = CE.Cargo }));

        List<string> paged = [];
        string? cursor = null;
        do
        {
            var page = await ListAsync(h, new() { RepositoryId = h.RepositoryId, Limit = 3, Cursor = cursor });
            paged.AddRange(page.Rows.Select(x => x.CanonicalName));
            cursor = page.NextCursor;
        } while (cursor is not null);
        Assert.Equal(all.Rows.Select(x => x.CanonicalName), paged);

        // A cursor carries the pin of its list and continues only that list.
        var first = (await ListAsync(h, new() { RepositoryId = h.RepositoryId, Limit = 1 })).NextCursor!;
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() =>
            ListAsync(h, new() { RepositoryId = h.RepositoryId, Vulnerable = true, Cursor = first }))).Code);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() =>
            ListAsync(h, new() { RepositoryId = h.RepositoryId, Cursor = "not-a-cursor" }))).Code);

        // Without SecurityRead the rows have no security status and the vulnerability filter is refused.
        var withoutSecurity = h.Serving.Forge.Identity.Authority with { Permissions = new() { Repository = RepositoryPermissions.ActiveAll
            & ~(RepositoryPermissions.SecurityRead | RepositoryPermissions.SecurityWrite) } };
        var hidden = await ListAsync(h, new() { RepositoryId = h.RepositoryId }, withoutSecurity);
        Assert.Null(hidden.SecurityState);
        Assert.All(hidden.Rows, x => Assert.Null(x.Security));
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() =>
            ListAsync(h, new() { RepositoryId = h.RepositoryId, Vulnerable = true }, withoutSecurity))).Code);
        var withoutDependencies = h.Serving.Forge.Identity.Authority with { Permissions = new() { Repository = RepositoryPermissions.ActiveAll
            & ~RepositoryPermissions.DependenciesRead } };
        await Assert.ThrowsAsync<OperationFailure>(() => ListAsync(h, new() { RepositoryId = h.RepositoryId }, withoutDependencies));
    }

    // Until the serving build's projection is applied there are no rows, and the state says why.
    [Fact]
    public async Task A_repository_without_applied_evidence_has_its_state_and_no_rows()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        var build = await h.ServeAsync(NpmLock("root>left"));
        await DropVersionAsync(h, h.RepositoryId);

        var pending = await ListAsync(h, new() { RepositoryId = h.RepositoryId });
        Assert.Equal((DependencyCoverageState.Pending, RepositorySecurityState.Pending, 0), (pending.State, pending.SecurityState, pending.Rows.Count));
        Assert.Equal(build, pending.BuildId);
    }

    // package.json and package-lock.json: left and right both require shared, shared requires vuln, vuln requires shared back, and
    // orphan is reached from nothing. site/package.json declares foo below a lockfile it is not matched to, and a workflow uses
    // actions/checkout and a local action, which is repository structure: listed as written, not counted and without a security status.
    [Fact]
    public async Task Projects_and_tree_levels_show_repeats_cycles_unreached_packages_and_findings_below()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        await h.AdvisoriesAsync("mixed", OsvFixtures.Record("GHSA-vuln-vuln-vuln", "2026-02-01T00:00:00Z", affected: new JsonArray(
            Affected("vuln", "2.0.0"), Affected("foo", "1.7.0"))));
        var evidence = new EvidenceBuilder();
        var manifest = evidence.File("package.json", E.Npm, DependencyFileKind.Manifest, "package-json");
        evidence.Requirement(manifest, "left", "^1.0.0", DependencyReferenceKind.Range);
        var packages = NpmLock(evidence, "package-lock.json", "root>left", "root>right", "left>shared", "right>shared", "shared>vuln", "vuln>shared", "orphan>orphan");
        var site = evidence.File("site/package.json", E.Npm, DependencyFileKind.Manifest, "package-json");
        evidence.Requirement(site, "foo", "1.4.3", DependencyReferenceKind.Version);
        var workflow = evidence.File(".github/workflows/ci.yml", E.GithubActions, DependencyFileKind.Manifest, "github-workflow");
        evidence.Requirement(workflow, "actions/checkout", "v4", DependencyReferenceKind.Symbolic);
        evidence.Requirement(workflow, "./.github/actions/setup", "", DependencyReferenceKind.Location, DependencySourceKind.Local);
        await h.ServeAsync(evidence.Output());
        await h.RunAsync();

        var projects = await ReadAsync(h, new ListDependencyProjectsRequest { RepositoryId = h.RepositoryId });
        Assert.Equal([
            (DependencyProjectKind.Locked, "package-lock.json", "package.json,package-lock.json", 2L, 5L, 1L, (long?)1),
            (DependencyProjectKind.Manifest, "site/package.json", "site/package.json", 1L, 1L, 0L, 1),
            (DependencyProjectKind.Workflows, null, ".github/workflows/ci.yml", 1L, 1L, 0L, 0)
        ], projects.Projects.Select(x => (x.Kind, x.Path, string.Join(',', x.Files.Select(f => f.Path)), x.Direct, x.Total, x.PathNotRecorded, x.WithFindings)));
        Assert.Equal((DependencyCoverageState.Scanned, 7L, (long?)2), (projects.State, projects.Packages, projects.WithFindings));
        Assert.Equal([null, DeclaredReason.NotMatchedToLockfile, null], projects.Projects.Select(x => x.DeclaredReason));
        var revision = projects.Revision!;

        Task<ListDependencyTreeResponse> Level(int? parent = null, int[]? ancestors = null, DependencyTreeGroup? group = null) => ReadAsync(h, new ListDependencyTreeRequest
        {
            RepositoryId = h.RepositoryId, Revision = revision, Project = DependencyProjectKind.Locked, Path = "package-lock.json", Parent = parent,
            Ancestors = ancestors ?? [], Group = group
        });
        // Both roots list shared, a full row each, with the affected package below them.
        var top = await Level();
        Assert.Equal([("left", 1, 1L), ("right", 1, 1L)], top.Rows.Select(x => (x.Name, x.Requirements, x.Security!.Below)));
        Assert.Equal(SecuritySeverity.Unknown, top.Rows[0].Security!.BelowSeverity);
        foreach (var root in top.Rows)
            Assert.Equal(["shared"], (await Level(root.Ordinal)).Rows.Select(x => x.Name));
        var vuln = Assert.Single((await Level(packages["shared"], [packages["left"]])).Rows);
        Assert.Equal(("vuln", 1L, false), (vuln.Name, vuln.Security!.OpenFindings, vuln.Cycle));
        var back = Assert.Single((await Level(packages["vuln"], [packages["left"], packages["shared"]])).Rows);
        Assert.Equal(("shared", true), (back.Name, back.Cycle));
        Assert.Equal(["orphan"], (await Level(group: DependencyTreeGroup.PathNotRecorded)).Rows.Select(x => x.Name));
        Assert.Empty((await Level(group: DependencyTreeGroup.DirectnessUnknown)).Rows);
        var paged = await ReadAsync(h, new ListDependencyTreeRequest { RepositoryId = h.RepositoryId, Revision = revision, Project = DependencyProjectKind.Locked,
            Path = "package-lock.json", Limit = 1 });
        Assert.Equal((2L, "left"), (paged.Total, paged.Rows[0].Name));
        Assert.Equal(["right"], (await ReadAsync(h, new ListDependencyTreeRequest { RepositoryId = h.RepositoryId, Revision = revision,
            Project = DependencyProjectKind.Locked, Path = "package-lock.json", Limit = 1, Cursor = paged.NextCursor })).Rows.Select(x => x.Name));
        Assert.Equal([("./.github/actions/setup", DependencyTreeRowKind.Requirement, (DependencySourceKind?)DependencySourceKind.Local, false),
                ("actions/checkout", DependencyTreeRowKind.Requirement, DependencySourceKind.Registry, true)],
            (await ReadAsync(h, new ListDependencyTreeRequest { RepositoryId = h.RepositoryId, Revision = revision, Project = DependencyProjectKind.Workflows }))
            .Rows.Select(x => (x.Name, x.Kind, (DependencySourceKind?)x.SourceKind, x.Security is not null)));

        // The use of vuln is brought in through both roots; left is declared by package.json.
        var use = await ReadAsync(h, new GetDependencyUseRequest { RepositoryId = h.RepositoryId, Path = "package-lock.json", Ecosystem = CE.Npm, Name = "vuln",
            Origin = PackageOrigin.Installed, Text = "1.0.0" });
        Assert.Equal(["left > shared > vuln", "right > shared > vuln"], use.Chains.Select(x => string.Join(" > ", x.Steps.Select(s => s.Name))));
        Assert.Equal((0L, "shared", "shared"), (use.OtherChains, Assert.Single(use.RequiredBy).Name, Assert.Single(use.DependsOn).Name));
        var left = await ReadAsync(h, new GetDependencyUseRequest { RepositoryId = h.RepositoryId, Path = "package-lock.json", Ecosystem = CE.Npm, Name = "left",
            Origin = PackageOrigin.Installed, Text = "1.0.0" });
        Assert.Equal(("package.json", "^1.0.0"), (Assert.Single(left.Declarations).Path, left.Declarations[0].Constraint));
        // A use is found only with the origin its row is shown with: an action reference is never a declared row.
        Assert.Null((await ReadAsync(h, new GetDependencyUseRequest { RepositoryId = h.RepositoryId, Path = ".github/workflows/ci.yml", Ecosystem = CE.GithubActions,
            Name = "actions/checkout", Origin = PackageOrigin.Declared, Text = "v4" })).Row);
        var declared = await ReadAsync(h, new GetDependencyUseRequest { RepositoryId = h.RepositoryId, Path = "site/package.json", Ecosystem = CE.Npm, Name = "foo",
            Origin = PackageOrigin.Declared, Text = "1.4.3" });
        Assert.Equal((DependencyProjectKind.Manifest, 1L), (declared.Project!.Kind, declared.Row!.Security!.OpenFindings));
        Assert.Equal(DeclaredReason.NotMatchedToLockfile, declared.Row.DeclaredReason);
        Assert.Null(left.Row!.DeclaredReason);

        // A filter lists each match with the path above it.
        var matches = await ReadAsync(h, new ListDependencyMatchesRequest { RepositoryId = h.RepositoryId, Revision = revision, Query = "VUL" });
        var match = Assert.Single(matches.Matches);
        Assert.Equal(("left > shared", "vuln"), (string.Join(" > ", match.Path.Select(x => x.Name)), match.Row.Name));
        Assert.Equal(["orphan"], (await ReadAsync(h, new ListDependencyMatchesRequest { RepositoryId = h.RepositoryId, Revision = revision, Query = "orph" }))
            .Matches.Where(x => x.Group == DependencyTreeGroup.PathNotRecorded).Select(x => x.Row.Name));
        Assert.Equal(["foo", "vuln"], (await ReadAsync(h, new ListDependencyMatchesRequest { RepositoryId = h.RepositoryId, Revision = revision, Vulnerable = true }))
            .Matches.Select(x => x.Row.Name).Order());

        // Another serving build makes the revision stale.
        await h.ServeAsync(NpmLock("root>left"));
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() => Level())).Code);
    }

    // A pnpm workspace is one flat project: its top level lists the lockfile's direct packages, the root's and the member's
    // alike, then the declared rows: the member's peer the lockfile does not record. A direct package's preview names the covered
    // manifests that declare it. A Cargo crate's own package is local, so its tree starts at the crate's dependencies.
    [Fact]
    public async Task A_workspace_is_one_project_listing_its_direct_packages_then_its_declared_rows()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        var evidence = new EvidenceBuilder();
        var root = evidence.File("package.json", E.Npm, DependencyFileKind.Manifest, "package-json");
        evidence.Requirement(root, "x", "^1.0.0", DependencyReferenceKind.Range);
        evidence.Requirement(root, "a", "workspace:*", null, DependencySourceKind.Local, source: "workspace:*");
        var manifest = evidence.File("packages/a/package.json", E.Npm, DependencyFileKind.Manifest, "package-json");
        evidence.Requirement(manifest, "y", "^2.0.0", DependencyReferenceKind.Range);
        evidence.Requirement(manifest, "react", "^18.0.0", DependencyReferenceKind.Range);
        var pnpm = evidence.File("pnpm-lock.yaml", E.Npm, DependencyFileKind.Lockfile, "pnpm-lock-v9");
        var member = evidence.Package(pnpm, "a", "", DependencySourceKind.Local, "packages/a", DependencyReferenceKind.Location, "packages/a", directory: "packages/a");
        var x = evidence.Package(pnpm, "x", "1.0.0", isDirect: true);
        var y = evidence.Package(pnpm, "y", "2.0.0", isDirect: true);
        evidence.Requirement(pnpm, "x", "^1.0.0", DependencyReferenceKind.Range, resolved: x);
        evidence.Requirement(pnpm, "a", "workspace:*", null, DependencySourceKind.Local, source: "workspace:*", resolved: member);
        evidence.Requirement(pnpm, "y", "^2.0.0", DependencyReferenceKind.Range, from: member, resolved: y);
        evidence.Requirement(pnpm, "react", "^18.0.0", DependencyReferenceKind.Range, from: member);
        var crate = evidence.File("tool/Cargo.toml", E.Cargo, DependencyFileKind.Manifest, "cargo-toml");
        evidence.Publish(crate, "tool");
        evidence.Requirement(crate, "serde", "1", DependencyReferenceKind.Range);
        var cargo = evidence.File("tool/Cargo.lock", E.Cargo, DependencyFileKind.Lockfile, "cargo-lock-v4");
        var own = evidence.Package(cargo, "tool", "0.1.0", DependencySourceKind.Local, null, DependencyReferenceKind.Location, isDirect: false, directory: "tool");
        var serde = evidence.Package(cargo, "serde", "1.0.0", isDirect: true);
        evidence.Requirement(cargo, "serde", "", null, from: own, resolved: serde);
        await h.ServeAsync(evidence.Output());

        var projects = await ReadAsync(h, new ListDependencyProjectsRequest { RepositoryId = h.RepositoryId });
        Assert.Equal([(DependencyProjectKind.Locked, "pnpm-lock.yaml", "package.json,pnpm-lock.yaml", 3L, 3L, 0L),
                (DependencyProjectKind.Locked, "tool/Cargo.lock", "tool/Cargo.toml,tool/Cargo.lock", 1L, 1L, 0L)],
            projects.Projects.Select(p => (p.Kind, p.Path, string.Join(',', p.Files.Select(f => f.Path)), p.Direct, p.Total, p.PathNotRecorded + p.DirectnessUnknown)));
        Assert.Equal("tool", projects.Projects[1].Name);
        var top = await ReadAsync(h, new ListDependencyTreeRequest { RepositoryId = h.RepositoryId, Revision = projects.Revision!,
            Project = DependencyProjectKind.Locked, Path = "pnpm-lock.yaml" });
        Assert.Equal([(DependencyTreeRowKind.Package, "a", "pnpm-lock.yaml", (DeclaredReason?)null), (DependencyTreeRowKind.Package, "x", "pnpm-lock.yaml", null),
                (DependencyTreeRowKind.Package, "y", "pnpm-lock.yaml", null), (DependencyTreeRowKind.Requirement, "react", "packages/a/package.json", DeclaredReason.NotResolved)],
            top.Rows.Select(r => (r.Kind, r.Name, r.Path, r.DeclaredReason)));
        var use = await ReadAsync(h, new GetDependencyUseRequest { RepositoryId = h.RepositoryId, Path = "pnpm-lock.yaml", Ecosystem = CE.Npm, Name = "y",
            Origin = PackageOrigin.Installed, Text = "2.0.0" });
        Assert.Equal(["y"], Assert.Single(use.Chains).Steps.Select(s => s.Name));
        Assert.Equal([("packages/a/package.json", "^2.0.0")], use.Declarations.Select(d => (d.Path, d.Constraint)));
        var declared = await ReadAsync(h, new GetDependencyUseRequest { RepositoryId = h.RepositoryId, Path = "packages/a/package.json", Ecosystem = CE.Npm,
            Name = "react", Origin = PackageOrigin.Declared, Text = "^18.0.0" });
        Assert.Equal((DependencyProjectKind.Locked, "pnpm-lock.yaml"), (declared.Project!.Kind, declared.Project.Path));
        Assert.Equal(["react"], (await ReadAsync(h, new ListDependencyMatchesRequest { RepositoryId = h.RepositoryId, Revision = projects.Revision!, Query = "rea" }))
            .Matches.Select(m => m.Row.Name));
        Assert.Equal(["serde"], (await ReadAsync(h, new ListDependencyTreeRequest { RepositoryId = h.RepositoryId, Revision = projects.Revision!,
            Project = DependencyProjectKind.Locked, Path = "tool/Cargo.lock" })).Rows.Select(r => r.Name));
    }

    // A Yarn classic workspace lists packages/b as a member while b also has a lockfile of its own: the workspace covers b's
    // manifest, and b's lockfile is a project of its own that covers nothing. A Cargo virtual workspace root, which declares
    // nothing, is a file of its lockfile's project, whose top level is what its members require.
    [Fact]
    public async Task A_member_a_workspace_lists_belongs_to_the_workspace_before_a_lockfile_in_its_directory()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        var evidence = new EvidenceBuilder();
        evidence.File("package.json", E.Npm, DependencyFileKind.Manifest, "package-json");
        evidence.File("packages/a/package.json", E.Npm, DependencyFileKind.Manifest, "package-json");
        evidence.Requirement(evidence.File("packages/b/package.json", E.Npm, DependencyFileKind.Manifest, "package-json"), "w", "^1.0.0", DependencyReferenceKind.Range);
        var own = evidence.File("packages/b/package-lock.json", E.Npm, DependencyFileKind.Lockfile, "npm-lock-v3");
        evidence.Package(own, "w", "1.0.0", isDirect: true);
        var yarn = evidence.File("yarn.lock", E.Npm, DependencyFileKind.Lockfile, "yarn-lock-v1");
        var x = evidence.Package(yarn, "x", "1.0.0", isDirect: true, location: "x@^1.0.0");
        var w = evidence.Package(yarn, "w", "1.0.0", isDirect: true, location: "w@^1.0.0");
        var a = evidence.Package(yarn, "a", "", DependencySourceKind.Local, "packages/a", DependencyReferenceKind.Location, "packages/a", isDirect: false, directory: "packages/a");
        var b = evidence.Package(yarn, "b", "", DependencySourceKind.Local, "packages/b", DependencyReferenceKind.Location, "packages/b", isDirect: false, directory: "packages/b");
        evidence.Requirement(yarn, "x", "^1.0.0", DependencyReferenceKind.Range, from: a, resolved: x);
        evidence.Requirement(yarn, "w", "^1.0.0", DependencyReferenceKind.Range, from: b, resolved: w);
        evidence.File("rs/Cargo.toml", E.Cargo, DependencyFileKind.Manifest, "cargo-toml");
        var crate = evidence.File("rs/crates/c/Cargo.toml", E.Cargo, DependencyFileKind.Manifest, "cargo-toml");
        evidence.Publish(crate, "c");
        var cargo = evidence.File("rs/Cargo.lock", E.Cargo, DependencyFileKind.Lockfile, "cargo-lock-v4");
        var c = evidence.Package(cargo, "c", "0.1.0", DependencySourceKind.Local, null, DependencyReferenceKind.Location, isDirect: false, directory: "rs/crates/c");
        var serde = evidence.Package(cargo, "serde", "1.0.0", isDirect: true);
        evidence.Requirement(cargo, "serde", "", null, from: c, resolved: serde);
        await h.ServeAsync(evidence.Output());

        var projects = await ReadAsync(h, new ListDependencyProjectsRequest { RepositoryId = h.RepositoryId });
        Assert.Equal([(DependencyProjectKind.Locked, "yarn.lock", 2L, 0L), (DependencyProjectKind.Lockfile, "packages/b/package-lock.json", 1L, 0L),
                (DependencyProjectKind.Locked, "rs/Cargo.lock", 1L, 0L)],
            projects.Projects.Select(p => (p.Kind, p.Path!, p.Direct, p.PathNotRecorded + p.DirectnessUnknown)));
        Task<ListDependencyTreeResponse> Level(DependencyProjectKind kind, string path) => ReadAsync(h, new ListDependencyTreeRequest
        {
            RepositoryId = h.RepositoryId, Revision = projects.Revision!, Project = kind, Path = path
        });
        Assert.Equal(["w", "x"], (await Level(DependencyProjectKind.Locked, "yarn.lock")).Rows.Select(r => r.Name));
        Assert.Equal(["serde"], (await Level(DependencyProjectKind.Locked, "rs/Cargo.lock")).Rows.Select(r => r.Name));
        // b's requirement is recorded by both lockfiles that claim it, and its preview names it from the covering workspace.
        var use = await ReadAsync(h, new GetDependencyUseRequest { RepositoryId = h.RepositoryId, Path = "yarn.lock", Ecosystem = CE.Npm, Name = "w",
            Origin = PackageOrigin.Installed, Text = "1.0.0" });
        Assert.Equal(["packages/b/package.json"], use.Declarations.Select(d => d.Path));
        Assert.Empty((await ReadAsync(h, new GetDependencyUseRequest { RepositoryId = h.RepositoryId, Path = "packages/b/package-lock.json", Ecosystem = CE.Npm,
            Name = "w", Origin = PackageOrigin.Installed, Text = "1.0.0" })).Declarations);
    }

    // A pnpm workspace whose root requires x and a local package tools that no parsed manifest covers; tools and member a require z,
    // which has an open finding. tools is listed as written where the graph puts it and expands to z; it is not counted and has no
    // security status, while the project still counts z's finding.
    [Fact]
    public async Task Local_instances_are_listed_where_the_lockfile_puts_them_and_are_not_counted()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        await h.AdvisoriesAsync("mixed", OsvFixtures.Record("GHSA-zzzz-zzzz-zzzz", "2026-02-01T00:00:00Z", affected: new JsonArray(Affected("z", "2.0.0"))));
        var evidence = new EvidenceBuilder();
        evidence.File("package.json", E.Npm, DependencyFileKind.Manifest, "package-json");
        evidence.File("packages/a/package.json", E.Npm, DependencyFileKind.Manifest, "package-json");
        var pnpm = evidence.File("pnpm-lock.yaml", E.Npm, DependencyFileKind.Lockfile, "pnpm-lock-v9");
        var member = evidence.Package(pnpm, "a", "", DependencySourceKind.Local, "packages/a", DependencyReferenceKind.Location, "packages/a", directory: "packages/a");
        var tools = evidence.Package(pnpm, "tools", "", DependencySourceKind.Local, "tools", DependencyReferenceKind.Location, "tools", isDirect: true);
        var x = evidence.Package(pnpm, "x", "1.0.0", isDirect: true);
        var z = evidence.Package(pnpm, "z", "1.0.0");
        evidence.Requirement(pnpm, "x", "^1.0.0", DependencyReferenceKind.Range, resolved: x);
        evidence.Requirement(pnpm, "tools", "link:tools", DependencyReferenceKind.Location, DependencySourceKind.Local, resolved: tools);
        evidence.Requirement(pnpm, "z", "^1.0.0", DependencyReferenceKind.Range, from: tools, resolved: z);
        evidence.Requirement(pnpm, "tools", "link:../../tools", DependencyReferenceKind.Location, DependencySourceKind.Local, from: member, resolved: tools);
        var workflow = evidence.File(".github/workflows/ci.yml", E.GithubActions, DependencyFileKind.Manifest, "github-workflow");
        evidence.Requirement(workflow, "./.github/actions/setup", "./.github/actions/setup", DependencyReferenceKind.Location, DependencySourceKind.Local);
        await h.ServeAsync(evidence.Output());
        await h.RunAsync();

        var projects = await ReadAsync(h, new ListDependencyProjectsRequest { RepositoryId = h.RepositoryId });
        Assert.Equal([DependencyProjectKind.Locked, DependencyProjectKind.Workflows], projects.Projects.Select(x => x.Kind));
        var project = projects.Projects[0];
        Assert.Equal((1L, 2L, 0L, (long?)1), (project.Direct, project.Total, project.PathNotRecorded + project.DirectnessUnknown, project.WithFindings));
        var revision = projects.Revision!;
        Task<ListDependencyTreeResponse> Level(int? parent = null) => ReadAsync(h, new ListDependencyTreeRequest
        {
            RepositoryId = h.RepositoryId, Revision = revision, Project = DependencyProjectKind.Locked, Path = "pnpm-lock.yaml", Parent = parent
        });
        var top = await Level();
        Assert.Equal([("tools", (DependencySourceKind?)DependencySourceKind.Local, 1, false), ("x", DependencySourceKind.Registry, 0, true)],
            top.Rows.Select(r => (r.Name, (DependencySourceKind?)r.SourceKind, r.Requirements, r.Security is not null)));
        var below = Assert.Single((await Level(parent: tools)).Rows);
        Assert.Equal(("z", 1L), (below.Name, below.Security!.OpenFindings));

        // The preview of z lists tools as the package requiring it and as the step of its chain.
        var use = await ReadAsync(h, new GetDependencyUseRequest { RepositoryId = h.RepositoryId, Path = "pnpm-lock.yaml", Ecosystem = CE.Npm, Name = "z",
            Origin = PackageOrigin.Installed, Text = "1.0.0" });
        Assert.Equal(("tools", "tools > z"), (Assert.Single(use.RequiredBy).Name, string.Join(" > ", use.Chains[0].Steps.Select(s => s.Name))));
        // Expand all lists every row the levels list, local ones included.
        var all = await ReadAsync(h, new ListDependencyMatchesRequest { RepositoryId = h.RepositoryId, Revision = revision });
        Assert.Equal(["Locked tools", "Locked x", "Locked tools > z", "Workflows ./.github/actions/setup"],
            all.Matches.Select(m => m.Project + " " + string.Join(" > ", [.. m.Path.Select(r => r.Name), m.Row.Name])));
        Assert.False(all.Truncated);
        // A filter matches packages by name, never a local row.
        Assert.Empty((await ReadAsync(h, new ListDependencyMatchesRequest { RepositoryId = h.RepositoryId, Revision = revision, Query = "tools" })).Matches);
        Assert.Empty((await ReadAsync(h, new ListDependencyMatchesRequest { RepositoryId = h.RepositoryId, Revision = revision, Query = "setup" })).Matches);
    }

    // packages.lock.json with two target sections: A is direct on netstandard2.0 and C on net8.0; both require B, which requires D
    // only on net8.0. D has an open finding.
    [Fact]
    public async Task Paths_and_chains_of_a_lockfile_with_contexts_stay_within_one_context()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        await h.AdvisoriesAsync("nuget", OsvFixtures.Record("GHSA-dddd-dddd-dddd", "2026-02-01T00:00:00Z", affected: new JsonArray(Affected("D", "2.0.0", "NuGet"))));
        var evidence = new EvidenceBuilder();
        var file = evidence.File("packages.lock.json", E.Nuget, DependencyFileKind.Lockfile, "nuget-lock");
        int Package(string name, bool direct, params string[] contexts)
        {
            var package = evidence.Package(file, name, "1.0.0", isDirect: direct);
            evidence.Packages[package].ContextOrdinals = [.. contexts.Select(x => evidence.Context(file, x)).Order()];
            return package;
        }
        void Requirement(int? from, int to, string context)
        {
            evidence.Requirement(file, evidence.Packages[to].Name, "[1.0.0, )", DependencyReferenceKind.Range, from: from, resolved: to);
            evidence.Requirements[^1].ContextOrdinal = evidence.Context(file, context);
        }
        var a = Package("A", true, "netstandard2.0");
        var c = Package("C", true, "net8.0");
        var b = Package("B", false, "net8.0", "netstandard2.0");
        var d = Package("D", false, "net8.0");
        Requirement(null, a, "netstandard2.0");
        Requirement(null, c, "net8.0");
        Requirement(a, b, "netstandard2.0");
        Requirement(c, b, "net8.0");
        Requirement(b, d, "net8.0");
        await h.ServeAsync(evidence.Output());
        await h.RunAsync();

        var revision = (await ReadAsync(h, new ListDependencyProjectsRequest { RepositoryId = h.RepositoryId })).Revision!;
        Task<ListDependencyTreeResponse> Level(int? parent = null, int[]? ancestors = null) => ReadAsync(h, new ListDependencyTreeRequest
        {
            RepositoryId = h.RepositoryId, Revision = revision, Project = DependencyProjectKind.Lockfile, Path = "packages.lock.json", Parent = parent,
            Ancestors = ancestors ?? []
        });
        string Row(DependencyTreeRow x) => $"{x.Name} {x.Requirements} [{string.Join(',', x.Contexts)}] {x.Security!.Below}";
        Assert.Equal(["A 1 [netstandard2.0] 0", "C 1 [net8.0] 1"], (await Level()).Rows.Select(Row));
        // B is in both sections; under A it requires nothing, under C it requires D.
        Assert.Equal(["B 0 [] 0"], (await Level(a)).Rows.Select(Row));
        Assert.Equal(["B 1 [] 1"], (await Level(c)).Rows.Select(Row));
        Assert.Empty((await Level(b, [a])).Rows);
        Assert.Equal(["D 0 [net8.0] 0"], (await Level(b, [c])).Rows.Select(Row));

        var use = await ReadAsync(h, new GetDependencyUseRequest { RepositoryId = h.RepositoryId, Path = "packages.lock.json", Ecosystem = CE.Nuget, Name = "d",
            Origin = PackageOrigin.Installed, Text = "1.0.0" });
        var chain = Assert.Single(use.Chains);
        Assert.Equal(("C > B > D", "net8.0", 0L), (string.Join(" > ", chain.Steps.Select(x => x.Name)), string.Join(',', chain.Contexts), use.OtherChains));
        var match = Assert.Single((await ReadAsync(h, new ListDependencyMatchesRequest { RepositoryId = h.RepositoryId, Revision = revision, Query = "D" }))
            .Matches);
        Assert.Equal("C > B", string.Join(" > ", match.Path.Select(x => x.Name)));
    }

    // packages.lock.json with a framework, its runtime section and a second framework: P is direct on the framework and Q on the
    // second one, both require ILAsm, which all three sections list; only the runtime section states ILAsm's edge to the runtime
    // package. The path from P continues into the runtime section; the path from Q does not.
    [Fact]
    public async Task A_path_in_a_framework_continues_into_its_runtime_section()
    {
        const string Framework = "net11.0-windows7.0", Runtime = "net11.0-windows7.0/win-x64", Other = "net11.0";
        await using var h = await VulnerabilityHarness.CreateAsync();
        var evidence = new EvidenceBuilder();
        var file = evidence.File("packages.lock.json", E.Nuget, DependencyFileKind.Lockfile, "nuget-lock");
        evidence.Context(file, Framework);
        evidence.Context(file, Runtime, refines: Framework);
        evidence.Context(file, Other);
        int Package(string name, bool direct, params string[] contexts)
        {
            var package = evidence.Package(file, name, "1.0.0", isDirect: direct);
            evidence.Packages[package].ContextOrdinals = [.. contexts.Select(x => evidence.Context(file, x)).Order()];
            return package;
        }
        void Requirement(int? from, int to, string context)
        {
            evidence.Requirement(file, evidence.Packages[to].Name, "[1.0.0, )", DependencyReferenceKind.Range, from: from, resolved: to);
            evidence.Requirements[^1].ContextOrdinal = evidence.Context(file, context);
        }
        var p = Package("P", true, Framework);
        var q = Package("Q", true, Other);
        var ilasm = Package("Microsoft.NETCore.ILAsm", false, Framework, Runtime, Other);
        var native = Package("runtime.win-x64.Microsoft.NETCore.ILAsm", false, Runtime);
        Requirement(null, p, Framework);
        Requirement(null, q, Other);
        Requirement(p, ilasm, Framework);
        Requirement(q, ilasm, Other);
        Requirement(ilasm, native, Runtime);
        await h.ServeAsync(evidence.Output());

        var projects = await ReadAsync(h, new ListDependencyProjectsRequest { RepositoryId = h.RepositoryId });
        Assert.Equal(0L, Assert.Single(projects.Projects) is var only ? only.PathNotRecorded + only.DirectnessUnknown : -1);
        Task<ListDependencyTreeResponse> Level(int? parent = null, int[]? ancestors = null) => ReadAsync(h, new ListDependencyTreeRequest
        {
            RepositoryId = h.RepositoryId, Revision = projects.Revision!, Project = DependencyProjectKind.Lockfile, Path = "packages.lock.json",
            Parent = parent, Ancestors = ancestors ?? []
        });
        string Row(DependencyTreeRow x) => $"{x.Name} {x.Requirements} [{string.Join(',', x.Contexts)}]";
        Assert.Equal([$"P 1 [{Framework}]", $"Q 1 [{Other}]"], (await Level()).Rows.Select(Row));
        Assert.Equal(["Microsoft.NETCore.ILAsm 1 []"], (await Level(p)).Rows.Select(Row));
        Assert.Equal(["Microsoft.NETCore.ILAsm 0 []"], (await Level(q)).Rows.Select(Row));
        Assert.Equal([$"runtime.win-x64.Microsoft.NETCore.ILAsm 0 [{Runtime}]"], (await Level(ilasm, [p])).Rows.Select(Row));
        Assert.Empty((await Level(ilasm, [q])).Rows);

        var use = await ReadAsync(h, new GetDependencyUseRequest { RepositoryId = h.RepositoryId, Path = "packages.lock.json", Ecosystem = CE.Nuget,
            Name = "runtime.win-x64.microsoft.netcore.ilasm", Origin = PackageOrigin.Installed, Text = "1.0.0" });
        var chain = Assert.Single(use.Chains);
        Assert.Equal(("P > Microsoft.NETCore.ILAsm > runtime.win-x64.Microsoft.NETCore.ILAsm", Runtime, 0L),
            (string.Join(" > ", chain.Steps.Select(x => x.Name)), string.Join(',', chain.Contexts), use.OtherChains));
        var rows = (await ListAsync(h, new() { RepositoryId = h.RepositoryId })).Rows.ToDictionary(x => x.Name, x => string.Join(',', x.Files.Single().Uses.Single().Contexts));
        Assert.Equal("", rows["Microsoft.NETCore.ILAsm"]);
        Assert.Equal(Runtime, rows["runtime.win-x64.Microsoft.NETCore.ILAsm"]);
    }

    // A workflow uses actions/checkout in four jobs and setup-node in one job of two workflows; the lockfile installs vuln at two
    // locations. Each package, version and kind of use is one row with its uses by file; vuln's two locations share one subject and its
    // finding.
    [Fact]
    public async Task Rows_list_their_uses_by_file_with_contexts_and_findings_counted_once()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        await h.AdvisoriesAsync("npm", OsvFixtures.Record("GHSA-vuln-vuln-vuln", "2026-02-01T00:00:00Z", affected: new JsonArray(Affected("vuln", "2.0.0"))));
        var evidence = new EvidenceBuilder();
        var ci = evidence.File(".github/workflows/ci.yml", E.GithubActions, DependencyFileKind.Manifest, "github-workflow");
        var release = evidence.File(".github/workflows/release.yml", E.GithubActions, DependencyFileKind.Manifest, "github-workflow");
        void Uses(int workflow, string action, string job)
        {
            evidence.Requirement(workflow, action, "v4", DependencyReferenceKind.Symbolic);
            evidence.Requirements[^1].ContextOrdinal = evidence.Context(workflow, job);
        }
        foreach (var job in new[] { "test", "build", "lint", "docs" })
            Uses(ci, "actions/checkout", job);
        Uses(ci, "actions/setup-node", "build");
        Uses(release, "actions/setup-node", "publish");
        var packages = NpmLock(evidence, "package-lock.json", "root>left", "left>vuln");
        evidence.Packages[packages["vuln"]].Location = "node_modules/left/node_modules/vuln";
        evidence.Package(evidence.Packages[packages["vuln"]].FileOrdinal, "vuln", "1.0.0", location: "node_modules/vuln", isDirect: false);
        var docs = evidence.File("docs/package.json", E.Npm, DependencyFileKind.Manifest, "package-json");
        evidence.Requirement(docs, "left", "1.0.0", DependencyReferenceKind.Version);
        evidence.Requirement(docs, "react", "^18.2.0", DependencyReferenceKind.Range);
        await h.ServeAsync(evidence.Output());
        await h.RunAsync();

        var rows = await ListAsync(h, new() { RepositoryId = h.RepositoryId });
        static string Files(RepositoryDependencyRow row) => string.Join("; ", row.Files.Select(f =>
            $"{f.Path}: {string.Join(", ", f.Uses.Select(u => $"{u.Location}[{string.Join(',', u.Contexts)}]"))}"));
        Assert.Equal([
            ("actions/checkout", ".github/workflows/ci.yml: [test], [build], [lint], [docs]", 0L, AdvisoryCheck.Checked),
            ("actions/setup-node", ".github/workflows/ci.yml: [build]; .github/workflows/release.yml: [publish]", 0L, AdvisoryCheck.Checked),
            ("left", "package-lock.json: node_modules/left[]", 0L, AdvisoryCheck.Checked),
            ("left", "docs/package.json: []", 0L, AdvisoryCheck.Checked),
            ("react", "docs/package.json: []", 0L, AdvisoryCheck.Checked),
            ("vuln", "package-lock.json: node_modules/left/node_modules/vuln[], node_modules/vuln[]", 1L, AdvisoryCheck.Checked)
        ], rows.Rows.Select(x => (x.CanonicalName, Files(x), x.Security!.OpenFindings, x.Security.Check)));

        // The repository root comes first, workflows last. The header counts each package once: left is in the lockfile and in
        // docs/package.json. A workflow row stands for every use of an action and ref.
        var projects = await ReadAsync(h, new ListDependencyProjectsRequest { RepositoryId = h.RepositoryId });
        Assert.Equal([(DependencyProjectKind.Lockfile, "package-lock.json", 3L), (DependencyProjectKind.Manifest, "docs/package.json", 2L),
            (DependencyProjectKind.Workflows, null, 2L)], projects.Projects.Select(x => (x.Kind, x.Path, x.Total)));
        Assert.Equal((5L, (long?)1), (projects.Packages, projects.WithFindings));
        Assert.Equal([
            ("actions/checkout", ".github/workflows/ci.yml", 4, 1, "test,build,lint,docs"),
            ("actions/setup-node", ".github/workflows/ci.yml", 2, 2, "")
        ], (await ReadAsync(h, new ListDependencyTreeRequest { RepositoryId = h.RepositoryId, Revision = projects.Revision!, Project = DependencyProjectKind.Workflows }))
            .Rows.Select(x => (x.Name, x.Path, x.Uses, x.Files, string.Join(',', x.Contexts))));
    }

    // App.csproj declares Newtonsoft.Json without a version, which Directory.Packages.props supplies, and Serilog only under an
    // MSBuild condition. The supplied version is the text of the declared use everywhere it is listed, and the use and its
    // declaration carry the specification with the constraint as written.
    [Fact]
    public async Task A_supplied_version_is_the_text_of_a_declared_use_and_the_specification_says_where_it_comes_from()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        var evidence = new EvidenceBuilder();
        var project = evidence.File("src/App/App.csproj", E.Nuget, DependencyFileKind.Manifest, "msbuild-project");
        evidence.Requirement(project, "Newtonsoft.Json", "", DependencyReferenceKind.Version, supplied: "13.0.1", suppliedPath: "Directory.Packages.props");
        evidence.Requirement(project, "Serilog", "[3.0.0]", DependencyReferenceKind.Version, version: "3.0.0", condition: "'$(Configuration)' == 'Debug'");
        await h.ServeAsync(evidence.Output());
        await h.RunAsync();

        var rows = await ListAsync(h, new() { RepositoryId = h.RepositoryId });
        Assert.Equal([("newtonsoft.json", "13.0.1", "Directory.Packages.props", null), ("serilog", "[3.0.0]", null, "'$(Configuration)' == 'Debug'")],
            rows.Rows.Select(x => (x.CanonicalName, x.Text, x.Files[0].Uses[0].Specification!.Supplied?.Path, x.Files[0].Uses[0].Specification!.Condition)));
        Assert.Equal(["newtonsoft.json"], (await ListAsync(h, new() { RepositoryId = h.RepositoryId, Version = "13.0.1" })).Rows.Select(x => x.CanonicalName));

        var use = await ReadAsync(h, new GetDependencyUseRequest { RepositoryId = h.RepositoryId, Path = "src/App/App.csproj", Ecosystem = CE.Nuget,
            Name = "Newtonsoft.Json", Origin = PackageOrigin.Declared, Text = "13.0.1" });
        Assert.Equal("13.0.1", use.Row!.Text);
        Assert.Equal(("", "Directory.Packages.props", "13.0.1", (DependencyStrength?)DependencyStrength.Strict), Assert.Single(use.Declarations) is var d
            ? (d.Constraint, d.Specification.Supplied!.Path, d.Specification.Supplied.Value, d.Specification.Strength) : default);

        var repositories = await ReadAsync(h, new ListPackageRepositoriesRequest { Ecosystem = CE.Nuget, Name = "Newtonsoft.Json" });
        Assert.Equal(("13.0.1", "Directory.Packages.props"), Assert.Single(repositories.Rows) is var row
            ? (row.Text, row.Files[0].Uses[0].Specification!.Supplied!.Path) : default);
        await h.DirectoryAsync();
        Assert.Equal(["13.0.1"], Assert.Single((await ReadAsync(h, new ListPackageDirectoryRequest { Query = "newtonsoft" })).Rows).Newest);
    }

    // A Terraform configuration is one project of the lock and the .tf files beside it that declare a dependency. The lock's
    // provider that providers.tf declares is a direct root, its preview names the declaration and the lock; a provider only a
    // child module requires stays of unknown use, with no declared row.
    [Fact]
    public async Task A_terraform_lock_provider_the_configuration_declares_is_direct_with_its_declaration()
    {
        const string aws = "registry.terraform.io/hashicorp/aws", tls = "registry.terraform.io/hashicorp/tls";
        await using var h = await VulnerabilityHarness.CreateAsync();
        var evidence = new EvidenceBuilder();
        var lockfile = evidence.File(".terraform.lock.hcl", E.Terraform, DependencyFileKind.Lockfile, "terraform-lock");
        var installed = evidence.Package(lockfile, aws, "5.40.0", source: "registry.terraform.io", isDirect: true);
        evidence.Package(lockfile, tls, "4.0.5", source: "registry.terraform.io");
        evidence.Requirement(lockfile, aws, "~> 5.0", DependencyReferenceKind.Range, source: "registry.terraform.io", resolved: installed);
        evidence.File("main.tf", E.Terraform, DependencyFileKind.Manifest, "terraform");
        evidence.File("variables.tf", E.Terraform, DependencyFileKind.Manifest, "terraform");
        evidence.Requirement(evidence.File("providers.tf", E.Terraform, DependencyFileKind.Manifest, "terraform"), aws, "~> 5.0",
            DependencyReferenceKind.Range, source: "registry.terraform.io");
        await h.ServeAsync(evidence.Output());

        var projects = await ReadAsync(h, new ListDependencyProjectsRequest { RepositoryId = h.RepositoryId });
        Assert.Equal((DependencyProjectKind.Locked, "providers.tf,.terraform.lock.hcl", 1L, 2L, 1L),
            Assert.Single(projects.Projects) is var project ? (project.Kind, string.Join(',', project.Files.Select(f => f.Path)), project.Direct, project.Total, project.DirectnessUnknown) : default);
        var level = await ReadAsync(h, new ListDependencyTreeRequest { RepositoryId = h.RepositoryId, Revision = projects.Revision!, Project = DependencyProjectKind.Locked,
            Path = ".terraform.lock.hcl" });
        Assert.Equal([aws], level.Rows.Select(x => x.Name));
        var rows = await ListAsync(h, new() { RepositoryId = h.RepositoryId, Ecosystem = CE.Terraform });
        Assert.Equal([(aws, PackageOrigin.Installed, "5.40.0", DependencyDirectness.Direct), (tls, PackageOrigin.Installed, "4.0.5", DependencyDirectness.Unknown)],
            rows.Rows.Select(x => (x.CanonicalName, x.Origin, x.Text, x.Directness)));

        var use = await ReadAsync(h, new GetDependencyUseRequest { RepositoryId = h.RepositoryId, Path = ".terraform.lock.hcl", Ecosystem = CE.Terraform,
            Name = aws, Origin = PackageOrigin.Installed, Text = "5.40.0" });
        Assert.Equal((DependencyTreeRowKind.Package, ".terraform.lock.hcl"), (use.Row!.Kind, use.Row.Path));
        Assert.Equal([("providers.tf", "~> 5.0")], use.Declarations.Select(x => (x.Path, x.Constraint)));
        var child = await ReadAsync(h, new GetDependencyUseRequest { RepositoryId = h.RepositoryId, Path = ".terraform.lock.hcl", Ecosystem = CE.Terraform,
            Name = tls, Origin = PackageOrigin.Installed, Text = "4.0.5" });
        Assert.Empty(child.Declarations);
    }

    // Packages no direct package reaches: a mix.lock states only its direct packages, so phoenix reached from plug is transitive
    // and ecto, reached from nothing, is of unknown directness; a Pipfile.lock states the others not direct without links; a
    // Gemfile.lock without a manifest names no direct package and lists every package at its top level.
    [Fact]
    public async Task Unreached_packages_are_grouped_by_what_the_lockfile_states_and_a_lockfile_without_roots_lists_all()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        var evidence = new EvidenceBuilder();
        var mix = evidence.File("mix.lock", E.Hex, DependencyFileKind.Lockfile, "mix-lock");
        var plug = evidence.Package(mix, "plug", "1.16.0", isDirect: true);
        var mime = evidence.Package(mix, "mime", "2.0.6");
        evidence.Package(mix, "ecto", "3.12.0");
        evidence.Requirement(mix, "mime", "~> 2.0", DependencyReferenceKind.Range, from: plug, resolved: mime);
        var pipfile = evidence.File("docs/Pipfile.lock", E.Pypi, DependencyFileKind.Lockfile, "pipfile-lock");
        evidence.Package(pipfile, "mkdocs", "1.6.1", isDirect: true);
        evidence.Package(pipfile, "click", "8.1.8", isDirect: false);
        var gemfile = evidence.File("fixture/Gemfile.lock", E.Rubygems, DependencyFileKind.Lockfile, "gemfile-lock");
        evidence.Package(gemfile, "rake", "13.1.0");
        evidence.Package(gemfile, "rack", "3.1.8");
        evidence.Package(gemfile, "app", "0.1.0", DependencySourceKind.Local, source: ".", referenceKind: DependencyReferenceKind.Location, directory: "fixture");
        // A local direct package is a direct package: the lockfile's other packages are grouped.
        var workspace = evidence.File("ws/mix.lock", E.Hex, DependencyFileKind.Lockfile, "mix-lock");
        evidence.Package(workspace, "ws", "0.1.0", DependencySourceKind.Local, source: ".", referenceKind: DependencyReferenceKind.Location, isDirect: true,
            directory: "ws");
        evidence.Package(workspace, "jason", "1.4.4");
        await h.ServeAsync(evidence.Output());

        var projects = await ReadAsync(h, new ListDependencyProjectsRequest { RepositoryId = h.RepositoryId });
        Assert.Equal([("mix.lock", 1L, 3L, 0L, 1L), ("docs/Pipfile.lock", 1L, 2L, 1L, 0L), ("fixture/Gemfile.lock", 0L, 2L, 0L, 0L), ("ws/mix.lock", 1L, 1L, 0L, 1L)],
            projects.Projects.Select(p => (p.Path!, p.DirectPackages, p.Total, p.PathNotRecorded, p.DirectnessUnknown)));
        Task<ListDependencyTreeResponse> Level(string path, DependencyTreeGroup? group = null) => ReadAsync(h, new ListDependencyTreeRequest
        {
            RepositoryId = h.RepositoryId, Revision = projects.Revision!, Project = DependencyProjectKind.Lockfile, Path = path, Group = group
        });
        Assert.Equal(["plug"], (await Level("mix.lock")).Rows.Select(x => x.Name));
        Assert.Equal(["ecto"], (await Level("mix.lock", DependencyTreeGroup.DirectnessUnknown)).Rows.Select(x => x.Name));
        Assert.Empty((await Level("mix.lock", DependencyTreeGroup.PathNotRecorded)).Rows);
        Assert.Equal(["click"], (await Level("docs/Pipfile.lock", DependencyTreeGroup.PathNotRecorded)).Rows.Select(x => x.Name));
        // Without direct packages the top level lists every package, a local one as written.
        Assert.Equal(["app", "rack", "rake"], (await Level("fixture/Gemfile.lock")).Rows.Select(x => x.Name));
        Assert.Equal(["jason"], (await Level("ws/mix.lock", DependencyTreeGroup.DirectnessUnknown)).Rows.Select(x => x.Name));
        Assert.Empty((await Level("fixture/Gemfile.lock", DependencyTreeGroup.DirectnessUnknown)).Rows);

        // Every listing agrees: a package a direct package reaches is transitive, also where the lockfile states nothing about it.
        var rows = await ListAsync(h, new() { RepositoryId = h.RepositoryId });
        Assert.Equal([("click", DependencyDirectness.Transitive), ("ecto", DependencyDirectness.Unknown), ("jason", DependencyDirectness.Unknown), ("mime", DependencyDirectness.Transitive),
                ("mkdocs", DependencyDirectness.Direct), ("plug", DependencyDirectness.Direct), ("rack", DependencyDirectness.Unknown),
                ("rake", DependencyDirectness.Unknown)],
            rows.Rows.Select(x => (x.Name, x.Directness)).Order());
        var matches = await ReadAsync(h, new ListDependencyMatchesRequest { RepositoryId = h.RepositoryId, Revision = projects.Revision! });
        Assert.Equal([("app", null), ("click", (DependencyTreeGroup?)DependencyTreeGroup.PathNotRecorded), ("ecto", DependencyTreeGroup.DirectnessUnknown),
                ("jason", DependencyTreeGroup.DirectnessUnknown), ("rack", null), ("rake", null)],
            matches.Matches.Where(x => x.Path.Count == 0 && x.Row.Name is "app" or "click" or "ecto" or "jason" or "rack" or "rake").Select(x => (x.Row.Name, x.Group)).Order());
    }

    // Manifests in the lockfile's directory are files of its own project: a pyproject.toml whose package the lock records and a
    // requirements.txt beside it are one project starting at the lock's direct packages, the targets of the project's edges.
    [Fact]
    public async Task Manifests_beside_a_lockfile_are_files_of_its_own_project()
    {
        await using var h = await VulnerabilityHarness.CreateAsync();
        var evidence = new EvidenceBuilder();
        var lockfile = evidence.File("uv.lock", E.Pypi, DependencyFileKind.Lockfile, "uv-lock-v1");
        var app = evidence.Package(lockfile, "app", "0.1.0", DependencySourceKind.Local, source: ".", referenceKind: DependencyReferenceKind.Location, isDirect: false,
            directory: "");
        var requests = evidence.Package(lockfile, "requests", "2.32.3", isDirect: true);
        evidence.Requirement(lockfile, "requests", ">=2.31", DependencyReferenceKind.Range, from: app, resolved: requests);
        evidence.Requirement(evidence.File("pyproject.toml", E.Pypi, DependencyFileKind.Manifest, "pyproject-toml"), "requests", ">=2.31", DependencyReferenceKind.Range);
        evidence.Requirement(evidence.File("requirements.txt", E.Pypi, DependencyFileKind.Manifest, "requirements-txt"), "requests", "==2.32.3", DependencyReferenceKind.Version);
        await h.ServeAsync(evidence.Output());

        var projects = await ReadAsync(h, new ListDependencyProjectsRequest { RepositoryId = h.RepositoryId });
        Assert.Equal((DependencyProjectKind.Locked, "pyproject.toml,requirements.txt,uv.lock", 1L),
            Assert.Single(projects.Projects) is var project ? (project.Kind, string.Join(',', project.Files.Select(f => f.Path)), project.Direct) : default);
        var level = await ReadAsync(h, new ListDependencyTreeRequest { RepositoryId = h.RepositoryId, Revision = projects.Revision!, Project = DependencyProjectKind.Locked,
            Path = "uv.lock" });
        Assert.Equal(["requests"], level.Rows.Select(x => x.Name));
    }

    private static JsonObject Affected(string package, string fixedVersion, string ecosystem = "npm") => new()
    {
        ["package"] = new JsonObject { ["ecosystem"] = ecosystem, ["name"] = package },
        ["ranges"] = new JsonArray(new JsonObject
        {
            ["type"] = "SEMVER", ["events"] = new JsonArray(new JsonObject { ["introduced"] = "0" }, new JsonObject { ["fixed"] = fixedVersion })
        })
    };

    private static Task<ListRepositoryDependenciesResponse> ListAsync(VulnerabilityHarness h, ListRepositoryDependenciesRequest request,
        InvocationAuthority? authority = null) => ReadAsync(h, request, authority);
}
