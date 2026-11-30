using DeclaredReason = Corfedo.Contracts.Dependencies.DeclaredReason;
using PackageOrigin = Corfedo.Contracts.Dependencies.PackageOrigin;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Intelligence.Dependencies;
using Corfedo.Intelligence.Tests.Vulnerabilities;
using E = Corfedo.Data.Entities.Intelligence.DependencyEcosystem;

namespace Corfedo.Intelligence.Tests.Dependencies;

[Trait("Category", "Unit")]
public sealed class DeclaredReasonTests
{
    // A declared use's reason follows its file: an unresolved lockfile requirement and a Terraform module of a configuration its lock
    // owns are not resolved; a manifest below a lockfile it is not matched to, one without any lockfile of its ecosystem, and one of
    // an ecosystem without a lockfile format each name their own reason. A requirement its lockfile records is not declared.
    [Fact]
    public void A_declared_use_names_why_it_has_no_installed_version()
    {
        var evidence = new EvidenceBuilder();
        var lockfile = evidence.File("package-lock.json", E.Npm, DependencyFileKind.Lockfile, "npm-lock-v3");
        var manifest = evidence.File("package.json", E.Npm, DependencyFileKind.Manifest, "package-json");
        var left = evidence.Package(lockfile, "left", "1.0.0");
        evidence.Requirement(manifest, "left", "^1.0.0", DependencyReferenceKind.Range);
        evidence.Requirement(lockfile, "left", "^1.0.0", DependencyReferenceKind.Range, resolved: left);
        evidence.Requirement(lockfile, "missing", "^2.0.0", DependencyReferenceKind.Range);
        var template = evidence.File("packages/template/package.json", E.Npm, DependencyFileKind.Manifest, "package-json");
        evidence.Requirement(template, "react", "^18.2.0", DependencyReferenceKind.Range);
        var docs = evidence.File("docs/requirements.txt", E.Pypi, DependencyFileKind.Manifest, "requirements-txt");
        evidence.Requirement(docs, "sphinx", "==7.2.0", DependencyReferenceKind.Version);
        var terraformLock = evidence.File("infra/.terraform.lock.hcl", E.Terraform, DependencyFileKind.Lockfile, "terraform-lock");
        evidence.Package(terraformLock, "registry.terraform.io/hashicorp/aws", "5.0.0");
        var tf = evidence.File("infra/main.tf", E.Terraform, DependencyFileKind.Manifest, "terraform");
        evidence.Requirement(tf, "registry.terraform.io/hashicorp/aws", "~> 5.0", DependencyReferenceKind.Range);
        evidence.Requirement(tf, "terraform-aws-modules/vpc/aws", "5.0.0", DependencyReferenceKind.Version);
        var mod = evidence.File("go.mod", E.Go, DependencyFileKind.Manifest, "go-mod");
        evidence.Requirement(mod, "golang.org/x/text", "v0.3.8", DependencyReferenceKind.Version, null);
        evidence.Extract();

        Assert.Equal([
            ("left", null), ("left", null), ("missing", DeclaredReason.NotResolved), ("react", DeclaredReason.NotMatchedToLockfile),
            ("sphinx", DeclaredReason.NoLockfile), ("registry.terraform.io/hashicorp/aws", null), ("terraform-aws-modules/vpc/aws", DeclaredReason.NotResolved),
            ("golang.org/x/text", DeclaredReason.NoLockfileFormat)
        ], evidence.Requirements.Select(x => (x.Name, DependencyRows.Origin(x) == PackageOrigin.Declared
            ? DependencyRows.Reason(evidence.Files[x.FileOrdinal]) : (DeclaredReason?)null)));
    }
}
