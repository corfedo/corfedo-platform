using System.Data;
using System.Numerics;
using System.Text.RegularExpressions;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Data.Context;
using Corfedo.Intelligence.Versioning;
using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.Scope;
using Microsoft.EntityFrameworkCore;
using Evidence = Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Intelligence.Dependencies.Packages;

/// <summary>
/// Resolves depends_on: qualifiers to repository sets over the applied dependency projections of the builds search reads.
/// A repository matches when that build has an installed instance or a root requirement of the package; with a version
/// constraint, when an installed version satisfies it or, without an installed instance, a declaration that names the version
/// the build uses does. Repositories the evidence cannot decide are returned with a reason, and a positive qualifier's matches
/// with the versions behind them.
/// </summary>
public sealed partial class DependencyQualifierResolver(CorfedoDbContext db, IApplicationAccess access, ICurrentActor actor)
{
    private static readonly Dictionary<string, DependencyEcosystem> Ecosystems =
        Enum.GetValues<DependencyEcosystem>().ToDictionary(PackageNames.Token, StringComparer.OrdinalIgnoreCase);

    /// <param name="candidates">The repositories the caller may search.</param>
    /// <param name="routed">The build search reads for a repository; null when it has none.</param>
    public async Task<IReadOnlyDictionary<CodeScopeQualifier, ProjectionQualifierMatch>> ResolveAsync(IReadOnlyList<CodeScopeQualifier> qualifiers,
        IReadOnlyList<long> candidates, Func<long, Guid?> routed, CancellationToken cancellationToken)
    {
        var dependencies = qualifiers.OfType<DependencyScopeQualifier>().Distinct().ToArray();
        var resolved = new Dictionary<CodeScopeQualifier, ProjectionQualifierMatch>();
        if (dependencies.Length == 0) return resolved;
        // Validate every value before reading evidence.
        var parsed = dependencies.Select(x => (Qualifier: x, Ecosystem: Ecosystem(x.Ecosystem), Check: x.VersionConstraint is { } text
            ? Constraint(Ecosystem(x.Ecosystem), text) : null)).ToArray();

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var scope = await DependencyScope.LoadAsync(db, access, actor.TenantId,
            RepositoryPermissions.DependenciesRead | RepositoryPermissions.CodeRead, cancellationToken);
        // Evidence describes a repository only when its applied build is the build search reads.
        var undecided = new Dictionary<long, ScopeExclusionReason>();
        foreach (var id in candidates)
            if (!scope.Repositories.TryGetValue(id, out var repository)) undecided[id] = ScopeExclusionReason.NoAccess;
            else if (!repository.Applied || routed(id) != repository.ServingBuildId) undecided[id] = ScopeExclusionReason.NotAnalysed;

        foreach (var (qualifier, ecosystem, check) in parsed)
        {
            var canonical = PackageEcosystems.CanonicalName((Evidence.DependencyEcosystem)ecosystem, qualifier.Package);
            var installed = await DependencyRows.InstalledAsync(db, scope, ecosystem, canonical, null, cancellationToken);
            var declared = await DependencyRows.RootRequirementsAsync(db, scope, ecosystem, canonical, null, cancellationToken);
            long Repository(Guid build) => scope.ByBuild[build].RepositoryId;
            var matched = new HashSet<long>();
            var uncertain = new HashSet<long>();
            // Installed instances behind each repository's match; with a constraint, only those that satisfy it.
            var admitted = installed.ToList();
            HashSet<Evidence.DependencyRequirement>? satisfying = null;
            if (check is null) matched.UnionWith(installed.Select(x => Repository(x.BuildId)).Concat(declared.Select(x => Repository(x.BuildId))));
            else
            {
                admitted.Clear();
                var files = await DependencyRows.FilesAsync(db, declared.Select(x => (x.BuildId, x.FileOrdinal)), cancellationToken);
                foreach (var row in installed)
                {
                    switch (check.Admits(row.Version))
                    {
                        case true: matched.Add(Repository(row.BuildId)); admitted.Add(row); break;
                        case null: uncertain.Add(Repository(row.BuildId)); break;
                    }
                }
                // Without an installed instance, a repository matches when one of its declarations satisfies the constraint, does not
                // when every declaration is decided and none does, and is undecided otherwise.
                var withInstances = installed.Select(x => Repository(x.BuildId)).ToHashSet();
                satisfying = [];
                foreach (var group in declared.GroupBy(x => Repository(x.BuildId)).Where(x => !withInstances.Contains(x.Key)))
                {
                    var decided = group.Select(x => (Row: x, Satisfies: Declared(x, files[(x.BuildId, x.FileOrdinal)], check))).ToArray();
                    satisfying.UnionWith(decided.Where(x => x.Satisfies == true).Select(x => x.Row));
                    if (decided.Any(x => x.Satisfies == true)) matched.Add(group.Key);
                    else if (decided.Any(x => x.Satisfies is null)) uncertain.Add(group.Key);
                }
            }
            uncertain.ExceptWith(matched);
            var reasons = new Dictionary<long, ScopeExclusionReason>(undecided);
            foreach (var id in uncertain) reasons.TryAdd(id, ScopeExclusionReason.Uncertain);
            matched.RemoveWhere(reasons.ContainsKey);
            resolved[qualifier] = new() { Matched = matched, Undecided = reasons,
                Versions = qualifier.Excluded ? new Dictionary<long, DependencyMatchVersions>() : Versions(ecosystem, matched, admitted,
                    satisfying is null ? declared : [.. declared.Where(satisfying.Contains)], Repository) };
        }
        await transaction.CommitAsync(cancellationToken);
        return resolved;
    }

    /// <summary>
    /// Per matched repository, its distinct installed versions newest first under the ecosystem's comparer (unparsable versions after the
    /// others in text order) or, without an installed version, its declared constraints in text order: those that satisfied the
    /// version constraint, or all of them without one.
    /// </summary>
    private static Dictionary<long, DependencyMatchVersions> Versions(DependencyEcosystem ecosystem, HashSet<long> matched,
        IReadOnlyList<PackageRow> installed, IReadOnlyList<Evidence.DependencyRequirement> declared, Func<Guid, long> repository)
    {
        var order = VersionOrder.NewestFirst(ecosystem, installed.Select(x => x.Version).Where(x => x.Length != 0));
        var instances = installed.Where(x => x.Version.Length != 0).ToLookup(x => repository(x.BuildId));
        var requirements = declared.Where(x => x.EffectiveConstraint.Length != 0).ToLookup(x => repository(x.BuildId));
        var versions = new Dictionary<long, DependencyMatchVersions>();
        foreach (var id in matched)
        {
            var rows = instances[id].OrderBy(x => order[x.Version]).ThenBy(x => x.Name, StringComparer.Ordinal).ToArray();
            if (rows.Length != 0)
                versions[id] = new() { Package = rows[0].Name, Installed = [.. rows.Select(x => x.Version).Distinct(StringComparer.Ordinal)] };
            else if (requirements[id].OrderBy(x => x.EffectiveConstraint, StringComparer.Ordinal).ThenBy(x => x.Name, StringComparer.Ordinal).ToArray() is [var first, ..] ranges)
                versions[id] = new() { Package = first.Name, Declared = [.. ranges.Select(x => x.EffectiveConstraint).Distinct(StringComparer.Ordinal)] };
        }
        return versions;
    }

    private static DependencyEcosystem Ecosystem(string token) =>
        Ecosystems.TryGetValue(token, out var ecosystem) ? ecosystem : throw Invalid($"depends_on: has no ecosystem named '{token}'.");

    /// <summary>
    /// How versions are checked against a constraint. With a comparer: the comparison grammar with the ecosystem's range operators,
    /// else its native grammar (npm ranges, PEP 440 specifiers, Maven and NuGet intervals); a version that does not parse is
    /// undecided. Without one: equal text.
    /// </summary>
    private static VersionCheck Constraint(DependencyEcosystem ecosystem, string text)
    {
        var token = PackageNames.Token(ecosystem);
        var scheme = PackageEcosystems.Of((Evidence.DependencyEcosystem)ecosystem).TextOrder;
        if (scheme is null)
            return !Operators().IsMatch(text) ? new() { Admits = version => version == text }
                : throw Invalid($"depends_on: {token} versions are compared as exact text; write the version as recorded, without operators.");
        var operators = ecosystem switch
        {
            DependencyEcosystem.Cargo => RangeOperators.Cargo, DependencyEcosystem.Packagist => RangeOperators.Composer,
            DependencyEcosystem.Pub => RangeOperators.Pub, DependencyEcosystem.Rubygems or DependencyEcosystem.Hex or DependencyEcosystem.Terraform => RangeOperators.Pessimistic,
            _ => RangeOperators.None
        };
        var constraint = DeclaredConstraint.Comparison(scheme, text, operators, out var partial) ?? ecosystem switch
        {
            DependencyEcosystem.Npm => DeclaredConstraint.Npm(text),
            DependencyEcosystem.Pypi => DeclaredConstraint.Pep440(text),
            DependencyEcosystem.Maven or DependencyEcosystem.Gradle or DependencyEcosystem.Nuget => DeclaredConstraint.Interval(scheme, text),
            _ => null
        };
        if (constraint is null)
            throw Invalid(partial is not null ? $"depends_on: {partial} is not a complete {token} version; write {partial}.* for the series or a full version."
                : text.Contains('@') ? "depends_on: stability flags such as @dev are not version constraints; leave them out."
                : $"depends_on: cannot read '{text}' as a {token} version. Use a version (1.2.3), a comparison (>=1.2.3, <2.0.0), clauses joined by , (all) " +
                  $"or || (any), or a series (1.2.*){Native(ecosystem)}. Quote the whole value when it contains spaces.");
        return new() { Admits = version => scheme.Parse(version) is null ? null : constraint.Admits(version), AdmitsSeries = constraint.AdmitsSeries };
    }

    /// <summary>
    /// Whether a root requirement satisfies the constraint, or null when it does not name the version the build uses. An action's
    /// release tag (<c>v4.1.1</c>) is that release and a moving tag (<c>v4</c>) its release series, decided only when the whole
    /// series lies inside the constraint or outside it. Another requirement decides only through a fixed declaration shown as
    /// declared, one no lockfile installs or records (<see cref="DependencyRows.Origin"/>): a version written there, strict or a
    /// minimum the ecosystem selects, without a supplied value or a condition, from the registry or a source whose versions are
    /// releases.
    /// </summary>
    private static bool? Declared(Evidence.DependencyRequirement requirement, Evidence.DependencyFile file, VersionCheck check)
    {
        if (requirement.ReferenceKind is Evidence.DependencyReferenceKind.Commit or Evidence.DependencyReferenceKind.Digest) return null;
        if (requirement.Ecosystem == Evidence.DependencyEcosystem.GithubActions)
        {
            if (requirement.ReferenceKind != Evidence.DependencyReferenceKind.Symbolic) return null;
            var release = ActionReleaseVersion.FromTag(requirement.Constraint);
            return ActionReleaseVersion.Classify(requirement.Constraint) switch
            {
                ActionTagForm.Release => check.Admits(release),
                ActionTagForm.Moving => check.AdmitsSeries?.Invoke(ActionReleaseVersion.Parse(release)!.Components),
                _ => null
            };
        }
        var fixedVersion = DependencyRows.Origin(requirement) == PackageOrigin.Declared
            && (requirement.SourceKind is not (Evidence.DependencySourceKind.Git or Evidence.DependencySourceKind.Url)
                || PackageEcosystems.Of(requirement.Ecosystem).SourceVersionsAreReleases)
            && requirement.ReferenceKind is Evidence.DependencyReferenceKind.Version or Evidence.DependencyReferenceKind.Range
            && PackageEcosystems.Fixed(requirement) ? requirement.Version : null;
        return fixedVersion is null ? null : check.Admits(fixedVersion);
    }

    // An installed or declared version's admission (null when it does not parse), and a release series' admission where modelled.
    private sealed record VersionCheck
    {
        public required Func<string, bool?> Admits { get; init; }
        public Func<IReadOnlyList<BigInteger>, bool?>? AdmitsSeries { get; init; }
    }

    private static string Native(DependencyEcosystem ecosystem) => ecosystem switch
    {
        DependencyEcosystem.Npm => "; npm ranges such as ^1.2 also work",
        DependencyEcosystem.Pypi => "; PEP 440 specifiers such as ~=1.2 also work",
        DependencyEcosystem.Cargo or DependencyEcosystem.Packagist => "; ^1.2 and ~1.2 also work",
        DependencyEcosystem.Pub => "; ^1.2.3 also works",
        DependencyEcosystem.Rubygems or DependencyEcosystem.Hex or DependencyEcosystem.Terraform => "; ~> 1.2 also works",
        DependencyEcosystem.Maven or DependencyEcosystem.Gradle or DependencyEcosystem.Nuget => "; intervals such as [1.0,2.0) also work",
        _ => ""
    };

    // Text that is not one exact version: operators, separators, wildcards, intervals or whitespace.
    [GeneratedRegex(@"[\s<>=!,|*^~\[\]()]", RegexOptions.CultureInvariant)]
    private static partial Regex Operators();

    private static OperationFailure Invalid(string message) => new(FailureCode.InvalidArgument, message);
}
