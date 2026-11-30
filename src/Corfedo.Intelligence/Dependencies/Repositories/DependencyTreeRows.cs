using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Vulnerabilities;
using Corfedo.Data.Context;
using Corfedo.Intelligence.Vulnerabilities;
using Corfedo.Intelligence.Dependencies.Lockfiles;
using Corfedo.Intelligence.Vulnerabilities.Reads;
using Microsoft.EntityFrameworkCore;
using Evidence = Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Intelligence.Dependencies.Repositories;

/// <summary>The open and uncertain findings of one evidence row, and whether advisories are checked for it or why not.</summary>
internal readonly record struct RowFindings
{
    public AdvisoryCheck? Check { get; init; }
    public string? Subject { get; init; }
    public long Open { get; init; }
    public long Uncertain { get; init; }
    public short? Rank { get; init; }
    // Groups partly overlapping a declared range.
    public long PartialOverlaps { get; init; }

    public bool Affected => Open + Uncertain > 0;
}

/// <summary>
/// The open and uncertain findings of a repository, joined to evidence rows by their subject identity (ecosystem,
/// canonical name, file, origin and subject text, <see cref="VulnerabilitySubjects"/>), and the partial overlaps of its range
/// subjects.
/// </summary>
internal sealed class RepositoryFindings
{
    private readonly ILookup<(Evidence.DependencyEcosystem, string, string, Evidence.VulnerabilityOrigin, string),
        (Evidence.VulnerabilityDetection Detection, short Rank)> _findings;
    private readonly Dictionary<(Evidence.DependencyEcosystem, string, string, string), long> _overlaps;

    private RepositoryFindings(ILookup<(Evidence.DependencyEcosystem, string, string, Evidence.VulnerabilityOrigin, string), (Evidence.VulnerabilityDetection, short)> findings,
        Dictionary<(Evidence.DependencyEcosystem, string, string, string), long> overlaps) => (_findings, _overlaps) = (findings, overlaps);

    public static async Task<RepositoryFindings> LoadAsync(CorfedoDbContext db, long repositoryId, CancellationToken cancellationToken) =>
        new((await db.VulnerabilityFindings.AsNoTracking()
                .Where(x => x.RepositoryId == repositoryId && x.Detection != Evidence.VulnerabilityDetection.Resolved && x.DismissalReason == null)
                .Select(x => new { x.Ecosystem, x.CanonicalName, x.ManifestPath, x.Origin, x.Subject, x.Detection, x.SeverityRank }).ToArrayAsync(cancellationToken))
            .ToLookup(x => (x.Ecosystem, x.CanonicalName, x.ManifestPath, x.Origin, x.Subject), x => (x.Detection, x.SeverityRank)),
            await RangeOverlaps.OfRepositoryAsync(db, repositoryId, null, cancellationToken));

    /// <summary>The findings of an instance; none and no check for a local one, which is repository structure.</summary>
    public RowFindings Of(Evidence.DependencyFile file, Evidence.DependencyPackage package)
    {
        if (!DependencyRows.Inventory(package.SourceKind)) return default;
        var (subject, reason) = VulnerabilitySubjects.Of(file, package);
        return Of(subject, VulnerabilitySubjects.Check(subject, reason));
    }

    public RowFindings Of(Evidence.DependencyFile file, Evidence.DependencyRequirement requirement) =>
        Of(VulnerabilitySubjects.Of(file, requirement).Subject, VulnerabilitySubjects.Check(file, requirement));

    private RowFindings Of(VulnerabilitySubject? subject, AdvisoryCheck check)
    {
        if (subject is null) return new() { Check = check };
        var own = _findings[subject.Identity].ToArray();
        return new()
        {
            Check = check, Subject = subject.Subject, Open = own.LongCount(x => x.Detection == Evidence.VulnerabilityDetection.Affected),
            Uncertain = own.LongCount(x => x.Detection == Evidence.VulnerabilityDetection.Uncertain), Rank = own.Length == 0 ? null : own.Max(x => x.Rank),
            PartialOverlaps = subject.Origin == Evidence.VulnerabilityOrigin.DeclaredRange
                ? _overlaps.GetValueOrDefault((subject.Ecosystem, subject.CanonicalName, subject.ManifestPath, subject.Subject)) : 0
        };
    }
}

/// <summary>
/// Tree rows of a project model. With findings, instance rows carry
/// their own findings and the affected instances below them, computed once per lockfile. A local instance or requirement is
/// repository structure: its row is listed as written, without a security status, and project counts leave it out.
/// </summary>
internal sealed class DependencyTreeRows(RepositoryFindings? findings)
{
    private readonly Dictionary<int, (Dictionary<int, RowFindings> Own, Dictionary<int, HashSet<int>> Below)> _lockfiles = [];

    private (Dictionary<int, RowFindings> Own, Dictionary<int, HashSet<int>> Below) Lockfile(LockfileGraph graph)
    {
        if (_lockfiles.TryGetValue(graph.File.FileOrdinal, out var known)) return known;
        var own = findings is null ? [] : graph.Packages.Values.ToDictionary(x => x.PackageOrdinal, x => findings.Of(graph.File, x));
        return _lockfiles[graph.File.FileOrdinal] = (own, graph.Below(own.Where(x => x.Value.Affected).Select(x => x.Key)));
    }

    /// <summary>
    /// The row of an instance under the instances above it on its path, top first. The path's contexts limit the requirements
    /// it lists and the affected instances below it.
    /// </summary>
    public DependencyTreeRow Instance(LockfileGraph graph, int instance, IReadOnlyList<int>? above = null)
    {
        var package = graph.Packages[instance];
        var (own, below) = findings is null ? default : Lockfile(graph);
        var contexts = graph.Contexts.All.Count == 0 ? null : graph.Along([.. above ?? [], instance]);
        if (contexts is not null && findings is not null)
            below = new() { [instance] = graph.AffectedBelow(instance, contexts, own.Where(x => x.Value.Affected).Select(x => x.Key).ToHashSet()) };
        return new()
        {
            Kind = DependencyTreeRowKind.Package, Ecosystem = (DependencyEcosystem)package.Ecosystem, Name = package.Name, CanonicalName = package.CanonicalName,
            Text = package.Version, ReferenceKind = (DependencyReferenceKind?)package.ReferenceKind, Scope = (DependencyKind?)package.Kind,
            SourceKind = (DependencySourceKind?)package.SourceKind, Path = graph.File.Path, Location = package.Location, Ordinal = instance,
            Requirements = DependencyProjectModel.Ordered(graph, graph.Children(instance, contexts)).Count(), Cycle = above?.Contains(instance) == true,
            Contexts = graph.Contexts.Limited(package.ContextOrdinals),
            Security = findings is null || !DependencyRows.Inventory(package.SourceKind) ? null : Security(own[instance], below.GetValueOrDefault(instance), graph)
        };
    }

    public DependencyTreeRow Requirement(Evidence.DependencyFile file, FileContexts contexts, Evidence.DependencyRequirement requirement) => new()
    {
        Kind = DependencyTreeRowKind.Requirement, Ecosystem = (DependencyEcosystem)requirement.Ecosystem, Name = requirement.Name,
        CanonicalName = requirement.CanonicalName, Text = requirement.EffectiveConstraint, ReferenceKind = (DependencyReferenceKind?)requirement.ReferenceKind,
        Scope = (DependencyKind?)requirement.Kind, SourceKind = (DependencySourceKind?)requirement.SourceKind, Path = file.Path,
        Ordinal = requirement.RequirementOrdinal, Requirements = 0, Cycle = false, Contexts = requirement.ContextOrdinal is { } context ? [contexts.Name(context)] : [],
        Security = findings is null || !DependencyRows.Inventory(requirement.SourceKind) ? null : Security(findings.Of(file, requirement), null, null),
        DeclaredReason = DependencyRows.Origin(requirement) == PackageOrigin.Declared ? DependencyRows.Reason(file) : null
    };

    /// <summary>The project of a layout with its counts; the graph and declarations must be loaded.</summary>
    public DependencyProject Project(DependencyProjectLayout layout, DependencyProjectModel model)
    {
        long direct = 0, total = 0, directPackages = 0, pathNotRecorded = 0, directnessUnknown = 0, withFindings = 0;
        short? rank = null;
        void Add(long rows, IReadOnlyCollection<short?> affected)
        {
            (direct, total, withFindings) = (direct + rows, total + rows, withFindings + affected.Count);
            if (affected.Count > 0) rank = new[] { rank, affected.Max() }.Max();
        }
        // A workflow row stands for every use of an action and ref (Actions); any other declaration is a row of its own.
        object Row(Evidence.DependencyRequirement r) => layout.Kind == DependencyProjectKind.Workflows ? (r.CanonicalName, r.EffectiveConstraint) : r;
        var declared = (layout.Graph is null
            ? layout.Declaring.SelectMany(file => model.Declared(file.FileOrdinal).Select(r => (File: file, Requirement: r)))
            : model.DeclaredRows(layout)).Select(x => (x.File, x.Requirement, Row: Row(x.Requirement))).ToArray();
        var declaredAffected = findings is null ? []
            : declared.Select(x => (x.Row, Findings: findings.Of(x.File, x.Requirement))).Where(x => x.Findings.Affected)
                .GroupBy(x => x.Row).Select(x => x.Max(y => y.Findings.Rank)).ToArray();
        Add(declared.Select(x => x.Row).Distinct().LongCount(), declaredAffected);
        if (layout.Graph is { } graph)
        {
            directPackages = layout.Tops.Count;
            direct += DependencyProjectModel.Shown(graph, layout.Tops).LongCount();
            total += DependencyProjectModel.Shown(graph, graph.Packages.Keys).LongCount();
            foreach (var instance in layout.Unreached)
                if (layout.Group(instance) == DependencyTreeGroup.PathNotRecorded) pathNotRecorded++;
                else if (layout.Group(instance) == DependencyTreeGroup.DirectnessUnknown) directnessUnknown++;
            if (findings is not null)
            {
                var affected = Lockfile(graph).Own.Values.Where(x => x.Affected).ToArray();
                withFindings += affected.Length;
                if (affected.Length > 0) rank = new[] { rank, affected.Max(x => x.Rank) }.Max();
            }
        }
        return new()
        {
            Kind = layout.Kind, Path = layout.Path, Ecosystem = layout.Ecosystem, Name = layout.Name, Directory = layout.Directory, Files = layout.Files,
            Direct = direct, Total = total, DirectPackages = directPackages, PathNotRecorded = pathNotRecorded, DirectnessUnknown = directnessUnknown,
            DeclaredReason = layout.DeclaredReason, WithFindings = findings is null ? null : withFindings,
            Severity = rank is { } r ? SecurityReadModel.FromRank(r) : null
        };
    }

    /// <summary>
    /// The workflow rows of requirement rows: one per action and ref, in name and ref order, standing for its uses in every
    /// workflow file. Uses in one file share a subject, so findings add up over files; the uses of an action and ref share their
    /// advisory check.
    /// </summary>
    public static IEnumerable<DependencyTreeRow> Actions(IEnumerable<DependencyTreeRow> requirements) => requirements
        .GroupBy(x => (x.CanonicalName, x.Text))
        .OrderBy(x => x.Key.CanonicalName, StringComparer.Ordinal).ThenBy(x => x.Key.Text, StringComparer.Ordinal)
        .Select(group =>
        {
            DependencyTreeRow[] uses = [.. group.OrderBy(x => x.Path, StringComparer.Ordinal).ThenBy(x => x.Ordinal)];
            var first = uses[0];
            string[] files = [.. uses.Select(x => x.Path).Distinct(StringComparer.Ordinal)];
            DependencyRowSecurity[] security = [.. uses.Where(x => x.Security is not null).DistinctBy(x => x.Path).Select(x => x.Security!)];
            return first with
            {
                Uses = uses.Length, Files = files.Length,
                Contexts = files.Length == 1 ? [.. uses.SelectMany(x => x.Contexts).Distinct(StringComparer.Ordinal)] : [],
                Security = first.Security is null ? null : first.Security with
                {
                    OpenFindings = security.Sum(x => x.OpenFindings), UncertainFindings = security.Sum(x => x.UncertainFindings),
                    Severity = security.Select(x => x.Severity).OfType<SecuritySeverity>().Select(x => (SecuritySeverity?)x).MaxBy(SeverityRank)
                }
            };
        });

    // The order of SecurityReadModel.FromRank.
    private static int SeverityRank(SecuritySeverity? severity) => severity switch
    {
        SecuritySeverity.Critical => 5, SecuritySeverity.High => 4, SecuritySeverity.Medium => 3, SecuritySeverity.Low => 2, SecuritySeverity.None => 1, _ => 0
    };

    /// <summary>
    /// The distinct packages (ecosystem and canonical name) the projects show, and with findings those with open or uncertain
    /// findings in any row; graphs and declarations must be loaded.
    /// </summary>
    public (long Packages, long? WithFindings) Distinct(IEnumerable<DependencyProjectLayout> layouts, DependencyProjectModel model)
    {
        var all = new HashSet<(Evidence.DependencyEcosystem, string)>();
        var affected = new HashSet<(Evidence.DependencyEcosystem, string)>();
        foreach (var layout in layouts)
        {
            if (layout.Graph is { } graph)
            {
                var own = findings is null ? null : Lockfile(graph).Own;
                foreach (var instance in DependencyProjectModel.Shown(graph, graph.Packages.Keys))
                {
                    var package = graph.Packages[instance];
                    all.Add((package.Ecosystem, package.CanonicalName));
                    if (own is not null && own[instance].Affected) affected.Add((package.Ecosystem, package.CanonicalName));
                }
            }
            var declared = layout.Graph is null
                ? layout.Declaring.SelectMany(file => model.Declared(file.FileOrdinal).Select(r => (File: file, Requirement: r)))
                : model.DeclaredRows(layout);
            foreach (var (file, requirement) in declared)
            {
                all.Add((requirement.Ecosystem, requirement.CanonicalName));
                if (findings is not null && findings.Of(file, requirement).Affected) affected.Add((requirement.Ecosystem, requirement.CanonicalName));
            }
        }
        return (all.Count, findings is null ? null : affected.Count);
    }

    private DependencyRowSecurity Security(RowFindings own, HashSet<int>? below, LockfileGraph? graph)
    {
        short[] ranks = below is null || graph is null ? [] : [.. below.Select(x => Lockfile(graph).Own[x].Rank ?? 0)];
        return new()
        {
            Check = own.Check, OpenFindings = own.Open, UncertainFindings = own.Uncertain, Severity = own.Rank is { } rank ? SecurityReadModel.FromRank(rank) : null,
            Subject = own.Subject, Below = ranks.Length, BelowSeverity = ranks.Length == 0 ? null : SecurityReadModel.FromRank(ranks.Max()),
            PartialOverlaps = own.PartialOverlaps
        };
    }
}
