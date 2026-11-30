namespace Corfedo.Channel.Api;

public enum DependencyEcosystem
{
    Npm, Cargo, Pypi, Maven, Nuget, Go, Rubygems, Packagist, Pub, Hex, Hackage, Swift, Vcpkg, Conan, Docker, Gradle, Terraform, GithubActions, Pulumi
}

// Installed is a resolved version, Declared a requirement without one (DeclaredReason says why), Action a CI action reference.
public enum PackageOrigin { Installed, Declared, Action }

// Why a declared dependency has no resolved version: NoLockfile, no lockfile at or above its manifest; NotMatchedToLockfile, a
// lockfile above the manifest it is not matched to; NotResolved, the lockfile that owns the file resolves no version for it (an
// unresolved lockfile entry, or a requirement the lockfile does not record, such as a Terraform module); NoLockfileFormat, the
// ecosystem has no lockfile format (Go, Maven, Vcpkg, Docker, Pulumi).
public enum DeclaredReason { NoLockfile, NotMatchedToLockfile, NotResolved, NoLockfileFormat }

public enum DependencyDirectness { Direct, Transitive, Unknown }

public enum DependencyKind { Runtime, Dev, Build, Peer, Optional }

public enum DependencyReferenceKind { Version, Range, Symbolic, Commit, Digest, Location }

public enum DependencyFileKind { Manifest, Lockfile, Checksums, Versions }

public enum DependencySourceKind { Registry, Git, Oci, Url, Local }

// How firmly a declaration binds the resolver: Strict, inside the set; Minimum, a lower bound the resolver may exceed; Preferred,
// a request dependency mediation may replace.
public enum DependencyStrength { Strict, Minimum, Preferred }

// Checked: matched against advisories by its version, tag or range. Otherwise what the dependency lacks: an ecosystem
// (UnsupportedEcosystem) or registry (OtherRegistry) advisories cover; a release version (GitOrUrlSource, CommitOrDigestPin,
// SymbolicReference such as a branch, NoVersion); a version known without more resolution (UnresolvedVersionProperty,
// CatalogAlias, ManagedOutsideCheckout, NotRecordedByLockfile); or a constraint form that is not evaluated (DeclaredRange, a range no
// lockfile resolves; UnclassifiedConstraint).
public enum AdvisoryCheck
{
    Checked, UnsupportedEcosystem, OtherRegistry, GitOrUrlSource, CommitOrDigestPin, SymbolicReference, NoVersion, DeclaredRange,
    UnresolvedVersionProperty, CatalogAlias, ManagedOutsideCheckout, NotRecordedByLockfile, UnclassifiedConstraint
}

// Whether the repository's serving build has dependency evidence.
public enum DependencyCoverageState { NotIndexed, Disabled, Pending, Failed, Partial, Scanned }
