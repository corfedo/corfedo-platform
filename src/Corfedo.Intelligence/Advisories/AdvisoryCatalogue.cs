using Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Intelligence.Advisories;

/// <summary>
/// Code tables of advisory normalization: the parser version, the licensed sources, the OSV feeds and ecosystems, and the
/// canonical package names used as matching keys.
/// </summary>
public static class AdvisoryCatalogue
{
    /// <summary>
    /// Version of normalization, canonical names and the licence table. Any change to stored values or outcomes increments
    /// it; feeds then reprocess every entry of an older version, including Excluded and Rejected ones.
    /// </summary>
    public const int ParserVersion = 1;

    // OSV database prefixes whose licence permits storing and redistributing the records, with attribution.
    private static readonly Dictionary<string, AdvisorySource> Sources = new(StringComparer.Ordinal)
    {
        ["GHSA"] = AdvisorySource.Ghsa, ["PYSEC"] = AdvisorySource.Pysec, ["GO"] = AdvisorySource.Go, ["PSF"] = AdvisorySource.Psf,
        ["OSV"] = AdvisorySource.Osv, ["EEF"] = AdvisorySource.Eef, ["RUSTSEC"] = AdvisorySource.Rustsec, ["HSEC"] = AdvisorySource.Hsec,
        ["GSD"] = AdvisorySource.Gsd, ["MAL"] = AdvisorySource.Mal
    };

    /// <summary>The source database of a record ID, from the prefix before its first '-'; null for an unlicensed source.</summary>
    public static AdvisorySource? SourceOf(string osvId)
    {
        var dash = osvId.IndexOf('-');
        return dash > 0 && Sources.TryGetValue(osvId[..dash], out var source) ? source : null;
    }

    public static AdvisoryLicence LicenceOf(AdvisorySource source) => source switch
    {
        AdvisorySource.Ghsa or AdvisorySource.Pysec or AdvisorySource.Go or AdvisorySource.Psf or AdvisorySource.Osv or AdvisorySource.Eef
            => AdvisoryLicence.CcBy40,
        AdvisorySource.Rustsec or AdvisorySource.Hsec or AdvisorySource.Gsd => AdvisoryLicence.Cc010,
        AdvisorySource.Mal => AdvisoryLicence.Apache20,
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };

    /// <summary>The OSV export directories synchronized as feeds, with the platform ecosystem each one serves.</summary>
    public static IReadOnlyDictionary<string, DependencyEcosystem> Feeds { get; } = new Dictionary<string, DependencyEcosystem>(StringComparer.Ordinal)
    {
        ["npm"] = DependencyEcosystem.Npm, ["crates.io"] = DependencyEcosystem.Cargo, ["PyPI"] = DependencyEcosystem.Pypi,
        ["Maven"] = DependencyEcosystem.Maven, ["NuGet"] = DependencyEcosystem.Nuget, ["Go"] = DependencyEcosystem.Go,
        ["RubyGems"] = DependencyEcosystem.Rubygems, ["Packagist"] = DependencyEcosystem.Packagist, ["Pub"] = DependencyEcosystem.Pub,
        ["Hex"] = DependencyEcosystem.Hex, ["Hackage"] = DependencyEcosystem.Hackage, ["GitHub Actions"] = DependencyEcosystem.GithubActions
    };

    /// <summary>
    /// Splits an OSV ecosystem string at its first ':' into the base, which maps to a platform ecosystem, and the suffix
    /// (for example a registry URL). Unmapped bases give a null ecosystem.
    /// </summary>
    public static (DependencyEcosystem? Ecosystem, string? Suffix) MapEcosystem(string osvEcosystem)
    {
        var colon = osvEcosystem.IndexOf(':');
        var name = colon < 0 ? osvEcosystem : osvEcosystem[..colon];
        return (Feeds.TryGetValue(name, out var ecosystem) ? ecosystem : null, colon < 0 ? null : osvEcosystem[(colon + 1)..]);
    }
}
