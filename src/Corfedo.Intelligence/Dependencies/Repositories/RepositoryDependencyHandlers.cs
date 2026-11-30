using System.Data;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Vulnerabilities;
using Corfedo.Data.Context;
using Corfedo.Intelligence.Vulnerabilities;
using Corfedo.Intelligence.Vulnerabilities.Reads;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Evidence = Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Intelligence.Dependencies.Repositories;

/// <summary>
/// One repository's dependencies in its serving build. Uses are read and filtered in memory per build, ordered by (canonical
/// name, ecosystem, origin, text, path, location, ordinal), grouped into one row per package, version, kind of use and advisory
/// check in that order, and paged by a <see cref="ListCursor"/>. A use is checked when the analysis evaluates it as a subject
/// (<see cref="VulnerabilitySubjects"/>), otherwise its check names why not; its findings are the open and uncertain findings of
/// that subject.
/// </summary>
public sealed class ListRepositoryDependenciesHandler(CorfedoDbContext db, IApplicationAccess access, ICurrentActor actor)
    : IOperationHandler<ListRepositoryDependenciesRequest, ListRepositoryDependenciesResponse>
{
    // One use: the package fields of its row, without files, and where it is.
    private sealed record Occurrence
    {
        public required RepositoryDependencyRow Row { get; init; }
        public required string Path { get; init; }
        public required DependencyFileKind FileKind { get; init; }
        public DeclaredReason? DeclaredReason { get; init; }
        public required RepositoryDependencyUse Use { get; init; }
        public required VulnerabilitySubject? Subject { get; init; }
        public required AdvisoryCheck Check { get; init; }
    }

    public async ValueTask<ListRepositoryDependenciesResponse> Handle(ListRepositoryDependenciesRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var scope = await DependencyScope.LoadAsync(db, access, actor.TenantId, RepositoryPermissions.DependenciesRead, cancellationToken, request.RepositoryId);
        var repository = scope.Repositories[request.RepositoryId];
        var security = repository.Permissions.HasFlag(RepositoryPermissions.SecurityRead);
        if (request.Vulnerable && !security)
            throw new OperationFailure(FailureCode.PermissionDenied, "Filtering by vulnerability needs security read access to the repository.");
        RepositorySecurityState? securityState = null;
        if (security)
            securityState = (await SecurityReadModel.StatesAsync(db, actor.TenantId, [request.RepositoryId], cancellationToken))
                .TryGetValue(request.RepositoryId, out var current) ? current : RepositorySecurityState.NotIndexed;
        var codeReadable = repository.Permissions.HasFlag(RepositoryPermissions.CodeRead);
        if (!repository.Applied)
        {
            var error = repository.State == DependencyCoverageState.Failed ? await db.DependencyProjectionVersions.AsNoTracking()
                .Where(x => x.BuildId == repository.ServingBuildId).Select(x => x.Error).SingleOrDefaultAsync(cancellationToken) : null;
            return new() { State = repository.State, BuildId = repository.ServingBuildId, SecurityState = securityState, CodeReadable = codeReadable, Rows = [], Error = error };
        }

        var build = repository.ServingBuildId!.Value;
        var commit = await db.IndexBuilds.AsNoTracking().Where(x => x.RepositoryId == request.RepositoryId && x.BuildId == build).Select(x => x.PinnedCommit)
            .SingleOrDefaultAsync(cancellationToken);
        var gaps = await db.Database.SqlQueryRaw<DependencyGapCount>(DependencyGaps.BuildSql, new NpgsqlParameter<Guid>("tenant", actor.TenantId),
            new NpgsqlParameter<Guid>("build", build)).ToArrayAsync(cancellationToken);
        var state = gaps.Any(x => x.Kind == Evidence.DependencyCoverageGap.FilesNotParsed) ? DependencyCoverageState.Partial : DependencyCoverageState.Scanned;
        var occurrences = await OccurrencesAsync(build, request, cancellationToken);
        if (security) occurrences = await WithSecurityAsync(request.RepositoryId, occurrences, cancellationToken);
        var shown = occurrences
            .Where(x => request.Directness is not { } directness || x.Row.Directness == directness)
            .Where(x => !request.Vulnerable || x.Row.Security is { } s && s.OpenFindings + s.UncertainFindings > 0)
            .OrderBy(x => x, Order).ToArray();
        RepositoryDependencyRow[] rows = [.. shown.GroupBy(x => (x.Row.Ecosystem, x.Row.CanonicalName, x.Row.Origin, x.Row.Directness, x.Row.Text, x.Row.Security?.Check))
            .Select(Group)];
        var pin = ListCursor.Pin(rows.Select(x => string.Join('\0', build, x.CanonicalName, x.Ecosystem, x.Origin, x.Directness, x.Text, x.Security?.Check)));
        var start = ListCursor.Position(request.Cursor, DependencyListing.RepositoryDependencies, pin, rows.Length);
        var page = rows.Skip(start).Take(request.Limit).ToArray();
        return new()
        {
            State = state, BuildId = build, Commit = commit, CodeReadable = codeReadable, SecurityState = securityState, Rows = page,
            Gaps = [.. gaps.OrderBy(x => x.Ecosystem).ThenBy(x => x.Kind).Select(x => new DependencyCoverageGapCount
            {
                Ecosystem = (DependencyEcosystem)x.Ecosystem, Kind = (DependencyCoverageGap)x.Kind, Files = x.Files, Repositories = 1
            })],
            NextCursor = ListCursor.Next(DependencyListing.RepositoryDependencies, pin, start + page.Length, rows.Length)
        };
    }

    // Installed instances, and root requirements shown as declared or action rows, matching the evidence filters.
    private async Task<Occurrence[]> OccurrencesAsync(Guid build, ListRepositoryDependenciesRequest request, CancellationToken cancellationToken)
    {
        var ecosystem = (Evidence.DependencyEcosystem?)request.Ecosystem;
        var pattern = request.Query is { } query ? "%" + query.Trim().Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal) + "%" : null;
        var packages = db.DependencyPackages.AsNoTracking().Where(x => x.BuildId == build);
        var requirements = db.DependencyRequirements.AsNoTracking().Where(x => x.BuildId == build && x.FromPackageOrdinal == null);
        if (ecosystem is { } e)
        {
            packages = packages.Where(x => x.Ecosystem == e);
            requirements = requirements.Where(x => x.Ecosystem == e);
        }

        if (request.Package is { } package)
        {
            packages = packages.Where(x => x.CanonicalName == package);
            requirements = requirements.Where(x => x.CanonicalName == package);
        }

        if (pattern is not null)
        {
            packages = packages.Where(x => EF.Functions.ILike(x.Name, pattern, "\\"));
            requirements = requirements.Where(x => EF.Functions.ILike(x.Name, pattern, "\\"));
        }

        if (request.Version is { } version)
        {
            packages = packages.Where(x => x.Version == version);
            requirements = requirements.Where(x => (x.SuppliedValue ?? x.Constraint) == version);
        }

        var installed = await packages.ToArrayAsync(cancellationToken);
        var roots = await requirements.ToArrayAsync(cancellationToken);
        var files = await DependencyRows.BuildFilesAsync(db, [build], cancellationToken);
        Evidence.DependencyFile File(int ordinal) => files[(build, ordinal)];
        var contexts = await FileContexts.LoadAsync(db, build,
            [.. installed.Select(x => x.FileOrdinal).Concat(roots.Select(x => x.FileOrdinal)).Distinct()], cancellationToken);
        FileContexts Contexts(int file) => contexts.GetValueOrDefault(file, FileContexts.None);
        return
        [
            .. installed.Where(x => DependencyRows.Inventory(x.SourceKind)).Select(x => new Occurrence
            {
                Row = new RepositoryDependencyRow
                {
                    Ecosystem = (DependencyEcosystem)x.Ecosystem, Name = x.Name, CanonicalName = x.CanonicalName,
                    Origin = PackageOrigin.Installed, Text = x.Version, ReferenceKind = (DependencyReferenceKind?)x.ReferenceKind,
                    Directness = (DependencyDirectness)x.Directness, Kind = (DependencyKind?)x.Kind, Files = []
                },
                Path = File(x.FileOrdinal).Path, FileKind = (DependencyFileKind)File(x.FileOrdinal).Kind,
                Use = new() { Location = x.Location, Ordinal = x.PackageOrdinal, Contexts = Contexts(x.FileOrdinal).Limited(x.ContextOrdinals) },
                Subject = VulnerabilitySubjects.Of(File(x.FileOrdinal), x).Subject,
                Check = VulnerabilitySubjects.Check(File(x.FileOrdinal), x)
            }),
            .. roots.Select(x => (Requirement: x, Origin: DependencyRows.Origin(x)))
                .Where(x => x.Origin is not null)
                .Select(x => new Occurrence
                {
                    Row = new RepositoryDependencyRow
                    {
                        Ecosystem = (DependencyEcosystem)x.Requirement.Ecosystem, Name = x.Requirement.Name, CanonicalName = x.Requirement.CanonicalName,
                        Origin = x.Origin!.Value, Text = x.Requirement.EffectiveConstraint, ReferenceKind = (DependencyReferenceKind?)x.Requirement.ReferenceKind,
                        Directness = DependencyDirectness.Direct, Kind = (DependencyKind?)x.Requirement.Kind, Files = []
                    },
                    Path = File(x.Requirement.FileOrdinal).Path, FileKind = (DependencyFileKind)File(x.Requirement.FileOrdinal).Kind,
                    DeclaredReason = x.Origin == PackageOrigin.Declared ? DependencyRows.Reason(File(x.Requirement.FileOrdinal)) : null,
                    Use = new()
                    {
                        Ordinal = x.Requirement.RequirementOrdinal,
                        Contexts = x.Requirement.ContextOrdinal is { } context ? [Contexts(x.Requirement.FileOrdinal).Name(context)] : [],
                        Specification = DependencyReads.Specification(x.Requirement)
                    },
                    Subject = VulnerabilitySubjects.Of(File(x.Requirement.FileOrdinal), x.Requirement).Subject,
                    Check = VulnerabilitySubjects.Check(File(x.Requirement.FileOrdinal), x.Requirement)
                })
        ];
    }

    // A finding belongs to the occurrences of its subject: the same package, file, origin and subject text; a range overlap to
    // the occurrences of its range subject.
    private async Task<Occurrence[]> WithSecurityAsync(long repositoryId, Occurrence[] occurrences, CancellationToken cancellationToken)
    {
        string[] names = [.. occurrences.Where(x => x.Subject is not null).Select(x => x.Subject!.CanonicalName).Distinct()];
        string[] ranges = [.. occurrences.Where(x => x.Subject?.Origin == Evidence.VulnerabilityOrigin.DeclaredRange).Select(x => x.Subject!.CanonicalName).Distinct()];
        var overlaps = ranges.Length == 0 ? [] : await RangeOverlaps.OfRepositoryAsync(db, repositoryId, ranges, cancellationToken);
        var findings = names.Length == 0 ? [] : await db.VulnerabilityFindings.AsNoTracking()
            .Where(x => x.RepositoryId == repositoryId && names.Contains(x.CanonicalName) && x.Detection != Evidence.VulnerabilityDetection.Resolved
                && x.DismissalReason == null)
            .Select(x => new { x.Ecosystem, x.CanonicalName, x.ManifestPath, x.Origin, x.Subject, x.Detection, x.SeverityRank }).ToArrayAsync(cancellationToken);
        var bySubject = findings.ToLookup(x => (x.Ecosystem, x.CanonicalName, x.ManifestPath, x.Origin, x.Subject));
        return [.. occurrences.Select(x =>
        {
            var own = x.Subject is { } subject ? bySubject[subject.Identity].ToArray() : [];
            return x with
            {
                Row = x.Row with
                {
                    Security = new()
                    {
                        Check = x.Check, OpenFindings = own.LongCount(f => f.Detection == Evidence.VulnerabilityDetection.Affected),
                        UncertainFindings = own.LongCount(f => f.Detection == Evidence.VulnerabilityDetection.Uncertain),
                        Severity = own.Length == 0 ? null : SecurityReadModel.FromRank(own.Max(f => f.SeverityRank)),
                        Subject = x.Subject?.Subject,
                        PartialOverlaps = x.Subject is { Origin: Evidence.VulnerabilityOrigin.DeclaredRange } range
                            ? overlaps.GetValueOrDefault((range.Ecosystem, range.CanonicalName, range.ManifestPath, range.Subject)) : 0
                    }
                }
            };
        })];
    }

    // A group's uses by file. Findings add up over the group's subjects: uses in one file share their subject and its findings.
    // The uses of a group share their advisory check.
    private static RepositoryDependencyRow Group(IEnumerable<Occurrence> occurrences)
    {
        Occurrence[] group = [.. occurrences];
        var first = group[0].Row;
        RepositoryDependencySecurity[] security = [.. group.Where(x => x.Row.Security is not null).DistinctBy(x => (x.Path, x.Row.Security!.Subject))
            .Select(x => x.Row.Security!)];
        return first with
        {
            Files = [.. group.GroupBy(x => x.Path, StringComparer.Ordinal).Select(x => new RepositoryDependencyFile
            {
                Path = x.Key, Kind = x.First().FileKind, Uses = [.. x.Select(u => u.Use)], DeclaredReason = x.First().DeclaredReason
            })],
            Security = first.Security is null ? null : first.Security with
            {
                OpenFindings = security.Sum(x => x.OpenFindings),
                UncertainFindings = security.Sum(x => x.UncertainFindings),
                PartialOverlaps = security.Sum(x => x.PartialOverlaps),
                Severity = security.Select(x => x.Severity).OfType<SecuritySeverity>().Select(x => (SecuritySeverity?)x).MaxBy(Rank)
            }
        };
    }

    // The order of SecurityReadModel.FromRank.
    private static int Rank(SecuritySeverity? severity) => severity switch
    {
        SecuritySeverity.Critical => 5, SecuritySeverity.High => 4, SecuritySeverity.Medium => 3, SecuritySeverity.Low => 2, SecuritySeverity.None => 1, _ => 0
    };

    /// <summary>The unique order of the uses.</summary>
    private static readonly IComparer<Occurrence> Order = Comparer<Occurrence>.Create((x, y) =>
    {
        var c = string.CompareOrdinal(x.Row.CanonicalName, y.Row.CanonicalName);
        if (c == 0) c = x.Row.Ecosystem.CompareTo(y.Row.Ecosystem);
        if (c == 0) c = x.Row.Origin.CompareTo(y.Row.Origin);
        if (c == 0) c = string.CompareOrdinal(x.Row.Text, y.Row.Text);
        if (c == 0) c = string.CompareOrdinal(x.Path, y.Path);
        if (c == 0) c = string.CompareOrdinal(x.Use.Location, y.Use.Location);
        return c != 0 ? c : x.Use.Ordinal.CompareTo(y.Use.Ordinal);
    });
}
