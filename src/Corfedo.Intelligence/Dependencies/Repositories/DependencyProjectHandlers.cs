using System.Data;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Vulnerabilities;
using Corfedo.Data.Context;
using Corfedo.Intelligence.Vulnerabilities;
using Corfedo.Intelligence.Dependencies.Lockfiles;
using Corfedo.Intelligence.Vulnerabilities.Reads;
using Microsoft.EntityFrameworkCore;
using Evidence = Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Intelligence.Dependencies.Repositories;

/// <summary>The repository a Dependencies tab read is about, with the caller's access and its serving build.</summary>
internal sealed record DependencyTabRepository
{
    public required DependencyScope Scope { get; init; }
    public required ScopedRepository Repository { get; init; }
    public required bool Security { get; init; }
    public required bool CodeReadable { get; init; }

    public static async Task<DependencyTabRepository> LoadAsync(CorfedoDbContext db, IApplicationAccess access, Guid tenantId, long repositoryId,
        CancellationToken cancellationToken)
    {
        var scope = await DependencyScope.LoadAsync(db, access, tenantId, RepositoryPermissions.DependenciesRead, cancellationToken, repositoryId);
        var repository = scope.Repositories[repositoryId];
        return new()
        {
            Scope = scope, Repository = repository, Security = repository.Permissions.HasFlag(RepositoryPermissions.SecurityRead),
            CodeReadable = repository.Permissions.HasFlag(RepositoryPermissions.CodeRead)
        };
    }

    /// <summary>The applied serving build the revision names, or Conflict.</summary>
    public Guid Build(string? revision)
    {
        if (!Repository.Applied) throw new OperationFailure(FailureCode.Conflict, "The serving build has no dependency evidence. Reload the dependencies.");
        var build = Repository.ServingBuildId!.Value;
        DependencyProjectModel.Check(revision, build);
        return build;
    }

    public async Task<DependencyTreeRows> RowsAsync(CorfedoDbContext db, CancellationToken cancellationToken) =>
        new(Security ? await RepositoryFindings.LoadAsync(db, Repository.RepositoryId, cancellationToken) : null);

    public static Task<string?> CommitAsync(CorfedoDbContext db, long repositoryId, Guid build, CancellationToken cancellationToken) =>
        db.IndexBuilds.AsNoTracking().Where(x => x.RepositoryId == repositoryId && x.BuildId == build).Select(x => x.PinnedCommit).SingleOrDefaultAsync(cancellationToken);
}

/// <summary>The projects of a repository's serving build with their counts, paged in outline order (root first).</summary>
public sealed class ListDependencyProjectsHandler(CorfedoDbContext db, IApplicationAccess access, ICurrentActor actor, DependencyGraphCache graphs)
    : IOperationHandler<ListDependencyProjectsRequest, ListDependencyProjectsResponse>
{
    public async ValueTask<ListDependencyProjectsResponse> Handle(ListDependencyProjectsRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var tab = await DependencyTabRepository.LoadAsync(db, access, actor.TenantId, request.RepositoryId, cancellationToken);
        RepositorySecurityState? securityState = null;
        if (tab.Security)
            securityState = (await SecurityReadModel.StatesAsync(db, actor.TenantId, [request.RepositoryId], cancellationToken))
                .TryGetValue(request.RepositoryId, out var current) ? current : RepositorySecurityState.NotIndexed;
        if (!tab.Repository.Applied)
            return new() { State = tab.Repository.State, SecurityState = securityState, CodeReadable = tab.CodeReadable, Projects = [], Total = 0, Packages = 0 };

        var build = tab.Repository.ServingBuildId!.Value;
        var model = await DependencyProjectModel.LoadAsync(db, build, cancellationToken, graphs);
        await model.LoadGraphsAsync(null, cancellationToken);
        await model.LoadDeclaredAsync(null, cancellationToken);
        var rows = await tab.RowsAsync(db, cancellationToken);
        var layouts = model.Outline().Select(model.Layout).ToArray();
        var projects = layouts.Select(x => rows.Project(x, model)).ToArray();
        var (packages, withFindings) = rows.Distinct(layouts, model);
        var pin = ListCursor.Pin(projects.Select(x => $"{x.Kind}\0{x.Path}"));
        var start = ListCursor.Position(request.Cursor, DependencyListing.DependencyProjects, pin, projects.Length);
        var unparsed = (await tab.Scope.UnparsedFilesAsync(db, [request.RepositoryId], cancellationToken)).ContainsKey(request.RepositoryId);
        return new()
        {
            State = unparsed ? DependencyCoverageState.Partial : DependencyCoverageState.Scanned, SecurityState = securityState,
            Revision = DependencyProjectModel.Revision(build), Commit = await DependencyTabRepository.CommitAsync(db, request.RepositoryId, build, cancellationToken),
            CodeReadable = tab.CodeReadable,
            Projects = [.. projects.Skip(start).Take(request.Limit)],
            NextCursor = ListCursor.Next(DependencyListing.DependencyProjects, pin, start + request.Limit, projects.Length),
            Total = projects.Length, Packages = packages, WithFindings = withFindings
        };
    }
}

/// <summary>One level of a project's tree, paged in name order.</summary>
public sealed class ListDependencyTreeHandler(CorfedoDbContext db, IApplicationAccess access, ICurrentActor actor, DependencyGraphCache graphs)
    : IOperationHandler<ListDependencyTreeRequest, ListDependencyTreeResponse>
{
    public async ValueTask<ListDependencyTreeResponse> Handle(ListDependencyTreeRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var tab = await DependencyTabRepository.LoadAsync(db, access, actor.TenantId, request.RepositoryId, cancellationToken);
        var model = await DependencyProjectModel.LoadAsync(db, tab.Build(request.Revision), cancellationToken, graphs);
        var project = model.Find(request.Project, request.Path);
        var rows = await tab.RowsAsync(db, cancellationToken);
        DependencyTreeRow[] level;
        if (request.Project is DependencyProjectKind.Manifest or DependencyProjectKind.Workflows)
        {
            await model.LoadDeclaredAsync(project.Files, cancellationToken);
            var requirements = project.Files.SelectMany(file => model.Listed(file).Select(x => rows.Requirement(model.Files[file], model.Contexts(file), x)));
            level = request.Project == DependencyProjectKind.Workflows ? [.. DependencyTreeRows.Actions(requirements)]
                : [.. requirements.OrderBy(x => x.CanonicalName, StringComparer.Ordinal).ThenBy(x => x.Path, StringComparer.Ordinal).ThenBy(x => x.Ordinal)];
        }
        else
        {
            await model.LoadGraphsAsync([project.Files[0]], cancellationToken);
            await model.LoadDeclaredAsync(project.Files, cancellationToken);
            var layout = model.Layout(project);
            var graph = layout.Graph!;
            if (request.Group is { } group) level = [.. layout.Grouped(group).Select(x => rows.Instance(graph, x))];
            else if (request.Parent is { } parent)
            {
                if (!graph.Packages.ContainsKey(parent)) throw new OperationFailure(FailureCode.NotFound, "The lockfile has no such package.");
                // The path's contexts limit the requirements listed, so a level never mixes edges of two contexts.
                IReadOnlyList<int> path = [.. request.Ancestors, parent];
                level = [.. DependencyProjectModel.Ordered(graph, graph.Children(parent, graph.Along(path))).Select(x => rows.Instance(graph, x, path))];
            }
            else level = [.. DependencyProjectModel.Ordered(graph, layout.TopLevel).Select(x => rows.Instance(graph, x)),
                .. model.DeclaredRows(layout).Select(x => rows.Requirement(x.File, model.Contexts(x.File.FileOrdinal), x.Requirement))];
        }
        var pin = ListCursor.Pin(level.Select(x => $"{x.Kind}\0{x.Path}\0{x.Ordinal}"));
        var start = ListCursor.Position(request.Cursor, DependencyListing.DependencyTree, pin, level.Length);
        return new() { Rows = [.. level.Skip(start).Take(request.Limit)],
            NextCursor = ListCursor.Next(DependencyListing.DependencyTree, pin, start + request.Limit, level.Length),
            Total = level.Length };
    }
}

/// <summary>
/// Rows matching a filter in every project, each with the shortest path from its project's top level. A filter matches
/// packages only; without one (Expand all) every row a level lists is a match, local ones included.
/// </summary>
public sealed class ListDependencyMatchesHandler(CorfedoDbContext db, IApplicationAccess access, ICurrentActor actor, DependencyGraphCache graphs)
    : IOperationHandler<ListDependencyMatchesRequest, ListDependencyMatchesResponse>
{
    private const int Limit = 500;

    public async ValueTask<ListDependencyMatchesResponse> Handle(ListDependencyMatchesRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var tab = await DependencyTabRepository.LoadAsync(db, access, actor.TenantId, request.RepositoryId, cancellationToken);
        if (request.Vulnerable && !tab.Security)
            throw new OperationFailure(FailureCode.PermissionDenied, "Filtering by vulnerability needs security read access to the repository.");
        var model = await DependencyProjectModel.LoadAsync(db, tab.Build(request.Revision), cancellationToken, graphs);
        await model.LoadGraphsAsync(null, cancellationToken);
        await model.LoadDeclaredAsync(null, cancellationToken);
        var rows = await tab.RowsAsync(db, cancellationToken);
        var query = request.Query?.Trim();
        var filtered = query is not null || request.Ecosystem is not null || request.Vulnerable;
        bool Matches(DependencyTreeRow row) => (query is null || row.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            && (request.Ecosystem is not { } ecosystem || row.Ecosystem == ecosystem)
            && (!request.Vulnerable || row.Security is { } s && s.OpenFindings + s.UncertainFindings > 0);

        var matches = new List<DependencyMatch>();
        var truncated = false;
        foreach (var outline in model.Outline())
        {
            var layout = model.Layout(outline);
            if (layout.Graph is not { } graph)
            {
                var requirements = layout.Declaring.SelectMany(file => (filtered ? model.Declared(file.FileOrdinal) : model.Listed(file.FileOrdinal))
                    .Select(x => rows.Requirement(file, model.Contexts(file.FileOrdinal), x)));
                var listed = layout.Kind == DependencyProjectKind.Workflows ? DependencyTreeRows.Actions(requirements)
                    : requirements.OrderBy(x => x.CanonicalName, StringComparer.Ordinal).ThenBy(x => x.Ordinal);
                foreach (var row in listed.Where(Matches).Take(Limit + 1 - matches.Count))
                    matches.Add(new() { Project = layout.Kind, ProjectPath = layout.Path, Path = [], Row = row });
            }
            else
            {
                var tree = graph.ShortestTree(layout.Sources);
                // Without a filter, the instances the levels list: those on a chain from a top, and the unreached ones (the groups, or the
                // top level of a lockfile without direct packages).
                var instances = filtered ? DependencyProjectModel.Shown(graph, graph.Packages.Keys)
                    : DependencyProjectModel.Ordered(graph, tree.Keys.Concat(layout.Unchained));
                foreach (var instance in instances)
                {
                    if (matches.Count > Limit) break;
                    var row = rows.Instance(graph, instance);
                    if (!Matches(row)) continue;
                    if (!tree.TryGetValue(instance, out var step))
                    {
                        matches.Add(new() { Project = layout.Kind, ProjectPath = layout.Path, Path = [], Row = row, Group = layout.Group(instance) });
                        continue;
                    }
                    var above = new List<int>();
                    var path = new List<DependencyTreeRow>();
                    foreach (var at in step.Chain())
                    {
                        path.Add(rows.Instance(graph, at, above));
                        above.Add(at);
                    }
                    matches.Add(new() { Project = layout.Kind, ProjectPath = layout.Path, Path = path, Row = rows.Instance(graph, instance, above) });
                }
                // The declared rows follow the packages, as on the project's top level.
                foreach (var row in model.DeclaredRows(layout).Select(x => rows.Requirement(x.File, model.Contexts(x.File.FileOrdinal), x.Requirement))
                    .Where(Matches).Take(Math.Max(0, Limit + 1 - matches.Count)))
                    matches.Add(new() { Project = layout.Kind, ProjectPath = layout.Path, Path = [], Row = row });
            }
            if (matches.Count > Limit)
            {
                truncated = true;
                break;
            }
        }
        return new() { Matches = [.. matches.Take(Limit)], Truncated = truncated || matches.Count > Limit };
    }
}

/// <summary>One use of a package for its preview: its row, project, chains, neighbours and declarations.</summary>
public sealed class GetDependencyUseHandler(CorfedoDbContext db, IApplicationAccess access, ICurrentActor actor)
    : IOperationHandler<GetDependencyUseRequest, GetDependencyUseResponse>
{
    private const int DeclarationLimit = 20;

    public async ValueTask<GetDependencyUseResponse> Handle(GetDependencyUseRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var tab = await DependencyTabRepository.LoadAsync(db, access, actor.TenantId, request.RepositoryId, cancellationToken);
        var build = tab.Build(null);
        var revision = DependencyProjectModel.Revision(build);
        var commit = await DependencyTabRepository.CommitAsync(db, request.RepositoryId, build, cancellationToken);
        var empty = new GetDependencyUseResponse { Revision = revision, Commit = commit, CodeReadable = tab.CodeReadable };
        var model = await DependencyProjectModel.LoadAsync(db, build, cancellationToken);
        if (model.Files.Values.FirstOrDefault(x => x.Path == request.Path) is not { } file || model.ProjectOf(file.FileOrdinal) is not { } outline) return empty;
        var rows = await tab.RowsAsync(db, cancellationToken);
        var ecosystem = (Evidence.DependencyEcosystem)request.Ecosystem;
        var name = PackageEcosystems.CanonicalName(ecosystem, request.Name);

        if (request.Origin != PackageOrigin.Installed)
        {
            if (outline.Kind is DependencyProjectKind.Locked or DependencyProjectKind.Lockfile) await model.LoadGraphsAsync([outline.Files[0]], cancellationToken);
            await model.LoadDeclaredAsync(outline.Files, cancellationToken);
            var layout = model.Layout(outline);
            var requirement = model.Declared(file.FileOrdinal).Where(x => x.Ecosystem == ecosystem && x.CanonicalName == name
                && DependencyRows.Origin(x) == request.Origin && (x.EffectiveConstraint == request.Text || VulnerabilitySubjects.Of(file, x).Subject?.Subject == request.Text)
                && (request.Revision != revision || request.Ordinal is not { } ordinal || x.RequirementOrdinal == ordinal)).MinBy(x => x.RequirementOrdinal);
            if (requirement is null) return empty;
            return empty with
            {
                Row = rows.Requirement(file, model.Contexts(file.FileOrdinal), requirement), Project = rows.Project(layout, model),
                Declarations = [new()
                {
                    Path = file.Path, Constraint = requirement.Constraint, Scope = (DependencyKind?)requirement.Kind,
                    Specification = DependencyReads.Specification(requirement)
                }]
            };
        }

        if (file.Kind != Evidence.DependencyFileKind.Lockfile) return empty;
        await model.LoadGraphsAsync([file.FileOrdinal], cancellationToken);
        await model.LoadDeclaredAsync(outline.Files, cancellationToken);
        var project = model.Layout(outline);
        var graph = project.Graph!;
        var candidates = graph.Packages.Values.Where(x => DependencyRows.Inventory(x.SourceKind) && x.Ecosystem == ecosystem && x.CanonicalName == name
            && (x.Version == request.Text || VulnerabilitySubjects.Of(file, x).Subject?.Subject == request.Text)
            && (request.Location is null || x.Location == request.Location)).Select(x => x.PackageOrdinal).ToArray();
        if (candidates.Length == 0) return empty;
        var tree = graph.ShortestTree(project.Sources);
        var instance = request.Revision == revision && request.Ordinal is { } chosen && candidates.Contains(chosen) ? chosen
            : candidates.OrderBy(x => tree.TryGetValue(x, out var step) ? step.Depth : int.MaxValue).ThenBy(x => x).First();

        var (chains, count) = graph.Shortest(project.Sources, new HashSet<int> { instance }, 3);
        DependencyChain Chain(int[] steps, ContextSet? contexts)
        {
            var above = new List<int>();
            var path = new List<DependencyTreeRow>();
            foreach (var step in steps)
            {
                path.Add(rows.Instance(graph, step, above));
                above.Add(step);
            }
            return new() { Steps = path, Contexts = graph.Names(contexts) };
        }
        // A direct package names its declarations in the manifests the lockfile covers.
        var declarations = project.Tops.Contains(instance)
            ? outline.Files.Skip(1).Select(x => model.Files[x]).SelectMany(x => model.Declared(x.FileOrdinal)
                    .Where(r => r.Ecosystem == ecosystem && r.CanonicalName == name)
                    .Select(r => new DependencyDeclaration
                    {
                        Path = x.Path, Constraint = r.Constraint, Scope = (DependencyKind?)r.Kind, Specification = DependencyReads.Specification(r)
                    }))
                .Take(DeclarationLimit).ToArray()
            : [];
        return empty with
        {
            Row = rows.Instance(graph, instance), Project = rows.Project(project, model), Chains = [.. chains.Select(x => Chain(x.Steps, x.Contexts))],
            OtherChains = Math.Max(0, count - chains.Count), Declarations = declarations,
            Directness = (DependencyDirectness)graph.Packages[instance].Directness,
            DependsOn = [.. DependencyProjectModel.Ordered(graph, graph.Children(instance)).Select(x => rows.Instance(graph, x, [instance]))],
            RequiredBy = [.. DependencyProjectModel.Ordered(graph, graph.Parents(instance)).Select(x => rows.Instance(graph, x))]
        };
    }
}
