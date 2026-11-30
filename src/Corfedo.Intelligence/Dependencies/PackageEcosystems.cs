using System.Text;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Intelligence.Versioning;

namespace Corfedo.Intelligence.Dependencies;

/// <summary>What dependency evidence needs to know about the packages of one ecosystem.</summary>
public sealed record PackageEcosystem
{
    /// <summary>The ecosystem's version order; null where versions are compared as exact text.</summary>
    public VersionScheme? Order { get; init; }

    /// <summary>The version text a declaration or a query names, as <see cref="Order"/> reads it.</summary>
    public Func<string, string> VersionText { get; init; } = version => version;

    /// <summary><see cref="Order"/> reading version text through <see cref="VersionText"/>; null where versions are compared as exact text.</summary>
    public VersionScheme? TextOrder => Order is { } order ? VersionSchemes.Reading(order, VersionText) : null;

    /// <summary>The ecosystem whose naming rule identifies the packages (Gradle names Maven packages).</summary>
    public required DependencyEcosystem Names { get; init; }

    /// <summary>Whether versions recorded for git and url sources are releases; elsewhere they are a manifest's version.</summary>
    public bool SourceVersionsAreReleases { get; init; }

    /// <summary>
    /// Whether a minimum declaration written in the manifest names the version the build uses: a go.mod <c>require</c>, which
    /// the go command keeps at the selected version.
    /// </summary>
    public bool MinimumIsSelected { get; init; }

    /// <summary>
    /// Whether the ecosystem has a lockfile format, so a manifest no lockfile owns leaves its transitive uses unrecorded. A go.mod
    /// lists every module the build selects, and Maven, Docker and GitHub Actions have no lockfile.
    /// </summary>
    public bool Lockfile { get; init; }

    /// <summary>Whether the ecosystem has no lockfile format although its packages have transitive dependencies, so none of those are
    /// recorded.</summary>
    public bool TransitiveNotRecorded { get; init; }
}

/// <summary>
/// The package facts of every ecosystem: version order, installed-version normalisation and package identity. Search,
/// completion, package pages and vulnerability matching all read them here.
/// </summary>
public static class PackageEcosystems
{
    private static readonly Dictionary<DependencyEcosystem, PackageEcosystem> Known = new()
    {
        [DependencyEcosystem.Npm] = new() { Names = DependencyEcosystem.Npm, Order = VersionSchemes.SemVer, Lockfile = true },
        [DependencyEcosystem.Cargo] = new() { Names = DependencyEcosystem.Cargo, Order = VersionSchemes.SemVer, Lockfile = true },
        [DependencyEcosystem.Pypi] = new() { Names = DependencyEcosystem.Pypi, Order = VersionSchemes.Pep440, Lockfile = true },
        [DependencyEcosystem.Go] = new()
        {
            Names = DependencyEcosystem.Go, Order = VersionSchemes.Go, SourceVersionsAreReleases = true, MinimumIsSelected = true
        },
        [DependencyEcosystem.Rubygems] = new() { Names = DependencyEcosystem.Rubygems, Order = VersionSchemes.RubyGems, Lockfile = true },
        [DependencyEcosystem.Maven] = new() { Names = DependencyEcosystem.Maven, Order = VersionSchemes.Maven, TransitiveNotRecorded = true },
        [DependencyEcosystem.Gradle] = new() { Names = DependencyEcosystem.Maven, Order = VersionSchemes.Maven, Lockfile = true },
        [DependencyEcosystem.Nuget] = new() { Names = DependencyEcosystem.Nuget, Order = VersionSchemes.NuGet, Lockfile = true },
        [DependencyEcosystem.Hex] = new() { Names = DependencyEcosystem.Hex, Order = VersionSchemes.SemVer, Lockfile = true },
        [DependencyEcosystem.Pub] = new() { Names = DependencyEcosystem.Pub, Order = VersionSchemes.SemVer, Lockfile = true },
        [DependencyEcosystem.Packagist] = new() { Names = DependencyEcosystem.Packagist, Order = VersionSchemes.Composer, Lockfile = true },
        [DependencyEcosystem.Hackage] = new() { Names = DependencyEcosystem.Hackage, Order = VersionSchemes.Dotted, Lockfile = true },
        // A workflow ref names a release with or without its leading 'v'.
        [DependencyEcosystem.GithubActions] = new()
        {
            Names = DependencyEcosystem.GithubActions, Order = VersionSchemes.ActionRelease, VersionText = ActionReleaseVersion.FromTag
        },
        // Versions as .terraform.lock.hcl and Package.resolved record them; no advisories are matched for either.
        [DependencyEcosystem.Terraform] = new() { Names = DependencyEcosystem.Terraform, Order = VersionSchemes.SemVer, Lockfile = true },
        [DependencyEcosystem.Swift] = new() { Names = DependencyEcosystem.Swift, Order = VersionSchemes.SemVer, Lockfile = true },
        [DependencyEcosystem.Conan] = new() { Names = DependencyEcosystem.Conan, Lockfile = true },
        [DependencyEcosystem.Vcpkg] = new() { Names = DependencyEcosystem.Vcpkg, TransitiveNotRecorded = true }
    };

    public static PackageEcosystem Of(DependencyEcosystem ecosystem) => Known.GetValueOrDefault(ecosystem) ?? new() { Names = ecosystem };

    /// <summary>
    /// The identity name of a package, under its ecosystem's naming rule. PyPI uses PEP 503 normalization; NuGet and
    /// Packagist names are case-insensitive; crates.io treats case and '-' versus '_' as the same crate; GitHub owner and
    /// repository names are case-insensitive while an action's path inside the repository is not. A Terraform provider source
    /// without a host names the public registry, as the lock file writes it. Other ecosystems compare names exactly. Dependency
    /// evidence, advisories and findings store this value and join on (ecosystem, canonical name).
    /// </summary>
    public static string CanonicalName(DependencyEcosystem ecosystem, string name) => Of(ecosystem).Names switch
    {
        DependencyEcosystem.Pypi => Pep503(name),
        DependencyEcosystem.Nuget or DependencyEcosystem.Packagist => name.ToLowerInvariant(),
        DependencyEcosystem.Cargo => name.ToLowerInvariant().Replace('_', '-'),
        DependencyEcosystem.GithubActions => GitHubAction(name),
        DependencyEcosystem.Terraform => TerraformProvider(name),
        _ => name
    };

    /// <summary>
    /// Whether a declaration writes the version the build uses and nothing outside it can change it: a strict one-version
    /// form, or a minimum the ecosystem selects as written, without a supplied value or a condition.
    /// </summary>
    public static bool Fixed(DependencyRequirement requirement) =>
        requirement.SuppliedValue is null && requirement.Condition is null
        && (requirement.Strength == DependencyStrength.Strict || Of(requirement.Ecosystem).MinimumIsSelected && requirement.Strength == DependencyStrength.Minimum);

    // Lowercase, with every run of '-', '_' and '.' replaced by one '-'.
    private static string Pep503(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (c is '-' or '_' or '.')
            {
                if (builder.Length == 0 || builder[^1] != '-') builder.Append('-');
            }
            else builder.Append(char.ToLowerInvariant(c));
        }
        return builder.ToString();
    }

    // namespace/type is the provider registry.terraform.io/namespace/type, lowercased like the lock file's addresses. The engine stores
    // providers with their host and modules with three or more parts, so a stored name never has this form.
    private static string TerraformProvider(string name)
    {
        var slash = name.IndexOf('/');
        return slash > 0 && slash < name.Length - 1 && name.IndexOf('/', slash + 1) < 0 && name.IndexOf('.', 0, slash) < 0
            ? "registry.terraform.io/" + name.ToLowerInvariant() : name;
    }

    // owner/repo[/path]: the repository identity is lowercased, the path is kept. Names that are not of this form are exact.
    private static string GitHubAction(string name)
    {
        if (name.Contains("://", StringComparison.Ordinal)) return name;
        var slash = name.IndexOf('/');
        if (slash <= 0) return name;
        var end = name.IndexOf('/', slash + 1);
        return end < 0 ? name.ToLowerInvariant() : name[..end].ToLowerInvariant() + name[end..];
    }
}
