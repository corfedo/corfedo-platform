using DeclaredReason = Corfedo.Contracts.Dependencies.DeclaredReason;
using PackageOrigin = Corfedo.Contracts.Dependencies.PackageOrigin;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Intelligence.Dependencies;
using Corfedo.Intelligence.Tests.Vulnerabilities;
using E = Corfedo.Data.Entities.Intelligence.DependencyEcosystem;

namespace Corfedo.Intelligence.Tests.Dependencies.Lockfiles;

[Trait("Category", "Unit")]
public sealed class LockfileCoverageTests
{
    private static string[] Shown(EvidenceBuilder evidence) =>
        [.. evidence.Requirements.Where(x => x.FromPackageOrdinal is null && DependencyRows.Origin(x) == PackageOrigin.Declared).Select(x => $"{evidence.Files[x.FileOrdinal].Path}:{x.Name}")];

    [Fact]
    public void The_lockfile_listing_a_manifests_directory_covers_it_before_a_lockfile_in_that_directory()
    {
        var evidence = new EvidenceBuilder();
        var outer = evidence.File("pnpm-lock.yaml", E.Npm, DependencyFileKind.Lockfile);
        evidence.Package(outer, "inspector", "", DependencySourceKind.Local, directory: "packages/inspector");
        evidence.Package(outer, "middle", "", DependencySourceKind.Local, directory: "packages/middle/app");
        var inner = evidence.File("packages/inspector/pnpm-lock.yaml", E.Npm, DependencyFileKind.Lockfile);
        var middle = evidence.File("packages/middle/pnpm-lock.yaml", E.Npm, DependencyFileKind.Lockfile);
        evidence.Package(middle, "app", "", DependencySourceKind.Local, directory: "packages/middle/app");
        var inspector = evidence.File("packages/inspector/package.json", E.Npm, DependencyFileKind.Manifest);
        var app = evidence.File("packages/middle/app/package.json", E.Npm, DependencyFileKind.Manifest);

        var coverage = evidence.Cover();
        // The outer workspace lists the directory; the stale inner lockfile does not.
        Assert.Equal(outer, coverage.Covering[inspector]);
        Assert.NotEqual(inner, coverage.Covering[inspector]);
        // Of two lockfiles listing the directory, the nearest.
        Assert.Equal(middle, coverage.Covering[app]);
        Assert.Equal(ManifestOwnership.Owned, coverage.Ownership[app]);
    }

    [Fact]
    public void Of_two_lockfiles_in_a_manifests_directory_the_first_by_path_covers_it_and_both_record_its_names()
    {
        var evidence = new EvidenceBuilder();
        var bun = evidence.File("app/bun.lock", E.Npm, DependencyFileKind.Lockfile);
        evidence.Package(bun, "left", "1.0.0");
        var npm = evidence.File("app/package-lock.json", E.Npm, DependencyFileKind.Lockfile);
        evidence.Package(npm, "right", "1.0.0");
        var manifest = evidence.File("app/package.json", E.Npm, DependencyFileKind.Manifest);
        evidence.Requirement(manifest, "left", "^1.0.0", DependencyReferenceKind.Range);
        evidence.Requirement(manifest, "right", "^1.0.0", DependencyReferenceKind.Range);
        evidence.Requirement(manifest, "neither", "^1.0.0", DependencyReferenceKind.Range);

        var coverage = evidence.Cover();
        Assert.Equal(bun, coverage.Covering[manifest]);
        Assert.Equal(["app/package.json:neither"], Shown(evidence));
    }

    [Fact]
    public void A_manifest_requirement_is_declared_unless_a_covering_lockfile_records_its_name()
    {
        var evidence = new EvidenceBuilder();
        var lockfile = evidence.File("pnpm-lock.yaml", E.Npm, DependencyFileKind.Lockfile);
        var react = evidence.Package(lockfile, "react", "18.2.0");
        var real = evidence.Package(lockfile, "@curious/plugin-appload", "1.0.0", DependencySourceKind.Git, "github:curious/plugin-appload",
            DependencyReferenceKind.Commit);
        var web = evidence.Package(lockfile, "web", "", DependencySourceKind.Local, directory: "apps/web");
        evidence.Requirement(lockfile, "react", "^18.2.0", DependencyReferenceKind.Range, resolved: react);
        evidence.Requirement(lockfile, "root-only", "^1.0.0", DependencyReferenceKind.Range);
        // A member's git dependency is installed under another name than its key; its peer resolves to nothing.
        evidence.Requirement(lockfile, "@hoppscotch/plugin-appload", "github:curious/plugin-appload", DependencyReferenceKind.Commit,
            DependencySourceKind.Git, from: web, resolved: real);
        evidence.Requirement(lockfile, "vue", "^3.0.0", DependencyReferenceKind.Range, from: web);
        // An installed package's own requirement names nothing for rule 4.
        evidence.Requirement(lockfile, "loose-envify", "^1.1.0", DependencyReferenceKind.Range, from: react, resolved: null);
        var root = evidence.File("package.json", E.Npm, DependencyFileKind.Manifest);
        evidence.Requirement(root, "react", "^18.2.0", DependencyReferenceKind.Range);
        evidence.Requirement(root, "root-only", "^1.0.0", DependencyReferenceKind.Range);
        var member = evidence.File("apps/web/package.json", E.Npm, DependencyFileKind.Manifest);
        evidence.Requirement(member, "@hoppscotch/plugin-appload", "github:curious/plugin-appload", DependencyReferenceKind.Commit, DependencySourceKind.Git);
        evidence.Requirement(member, "vue", "^3.0.0", DependencyReferenceKind.Range, DependencySourceKind.Registry);
        evidence.Requirement(member, "loose-envify", "^1.1.0", DependencyReferenceKind.Range);
        var unlocked = evidence.File("docs/package.json", E.Npm, DependencyFileKind.Manifest);
        evidence.Requirement(unlocked, "react", "^18.2.0", DependencyReferenceKind.Range);

        evidence.Cover();
        // The lockfile's unresolved root requirement stays declared, and so does the manifest's requirement no lockfile row names.
        Assert.Equal(["pnpm-lock.yaml:root-only", "apps/web/package.json:vue", "apps/web/package.json:loose-envify", "docs/package.json:react"],
            Shown(evidence));
        Assert.Equal(DeclaredReason.NotResolved, DependencyRows.Reason(evidence.Files[member]));
        Assert.All(evidence.Requirements.Where(x => x.FromPackageOrdinal is not null), x => Assert.False(x.RecordedByLockfile));
    }

    [Fact]
    public void An_unresolved_lockfile_root_requirement_is_recorded_when_the_lockfile_has_its_name_as_a_package()
    {
        var evidence = new EvidenceBuilder();
        var lockfile = evidence.File("yarn.lock", E.Npm, DependencyFileKind.Lockfile);
        evidence.Package(lockfile, "react", "18.2.0");
        evidence.Requirement(lockfile, "react", "^18.0.0", DependencyReferenceKind.Range);
        evidence.Requirement(lockfile, "react-dom", "^18.0.0", DependencyReferenceKind.Range);
        var other = evidence.File("site/yarn.lock", E.Npm, DependencyFileKind.Lockfile);
        evidence.Requirement(other, "react", "^18.0.0", DependencyReferenceKind.Range);

        evidence.Cover();
        Assert.Equal(["yarn.lock:react-dom", "site/yarn.lock:react"], Shown(evidence));
    }

    [Fact]
    public void A_terraform_provider_is_recorded_by_its_lockfile_and_a_module_is_declared()
    {
        var evidence = new EvidenceBuilder();
        var lockfile = evidence.File("infra/.terraform.lock.hcl", E.Terraform, DependencyFileKind.Lockfile, "terraform-lock");
        evidence.Package(lockfile, "registry.terraform.io/hashicorp/aws", "5.31.0");
        var main = evidence.File("infra/main.tf", E.Terraform, DependencyFileKind.Manifest, "terraform");
        evidence.Requirement(main, "registry.terraform.io/hashicorp/aws", "~> 5.0", DependencyReferenceKind.Range);
        evidence.Requirement(main, "terraform-aws-modules/vpc/aws", "5.0.0", DependencyReferenceKind.Version);

        var coverage = evidence.Cover();
        Assert.Equal(lockfile, coverage.Covering[main]);
        Assert.Equal(["infra/main.tf:terraform-aws-modules/vpc/aws"], Shown(evidence));
    }
}
