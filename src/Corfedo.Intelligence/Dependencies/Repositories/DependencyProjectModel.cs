using System.Buffers.Text;
using System.Security.Cryptography;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Intelligence.Dependencies.Lockfiles;
using Microsoft.EntityFrameworkCore;
using Evidence = Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Intelligence.Dependencies.Repositories;

/// <summary>
/// One dependency project of a build. A lockfile project's tree starts at the lockfile's direct packages (every package when it
/// has none), followed by the declared rows of the lockfile and the manifests it covers; each package expands to what it
/// requires in that lockfile, and the packages no direct package reaches follow in their groups.
/// Manifest and workflow projects list their root requirements.
/// </summary>
internal sealed class DependencyProjectLayout
{
    public required DependencyProjectKind Kind { get; init; }
    public string? Path { get; init; }
    public required DependencyEcosystem Ecosystem { get; init; }
    public required string Name { get; init; }
    public required string Directory { get; init; }
    public required IReadOnlyList<DependencyProjectFile> Files { get; init; }
    public LockfileGraph? Graph { get; init; }
    // The files whose root requirements the project lists: a lockfile project's lockfile and covered manifests (their declared
    // rows), a Manifest project's manifest, the workflows.
    public IReadOnlyList<Evidence.DependencyFile> Declaring { get; init; } = [];
    // Why a Manifest project's declarations are declared.
    public DeclaredReason? DeclaredReason { get; init; }

    private IReadOnlyList<int>? _tops;

    /// <summary>The direct packages of a lockfile project (<see cref="LockfileGraph.Roots"/>).</summary>
    public IReadOnlyList<int> Tops => _tops ??= Graph is { } graph ? [.. graph.Roots] : [];

    /// <summary>The instances the top level lists: the direct packages, or every package of a lockfile without one.</summary>
    public IEnumerable<int> TopLevel => Tops.Count > 0 ? Tops : Graph?.Packages.Keys ?? [];

    /// <summary>The instances listed outside a chain from a top: the unreached ones, or the top level of a lockfile without tops.</summary>
    public IEnumerable<int> Unchained => Tops.Count > 0 ? Unreached : TopLevel;

    /// <summary>The tops chains start at.</summary>
    public IReadOnlyList<IReadOnlyCollection<int>> Sources => [Tops];

    private HashSet<int>? _reached;

    /// <summary>The instances the tops reach.</summary>
    public HashSet<int> Reached => _reached ??= Graph is { } graph ? graph.Reach(Tops) : [];

    /// <summary>Package instances (<see cref="DependencyProjectModel.Shown"/>) no top reaches, in name order.</summary>
    public IEnumerable<int> Unreached => Graph is { } graph ? DependencyProjectModel.Shown(graph, graph.Packages.Keys.Where(x => !Reached.Contains(x))) : [];

    /// <summary>
    /// The group of an instance no top reaches in a lockfile with tops, by its stored directness: stated not direct is
    /// <see cref="DependencyTreeGroup.PathNotRecorded"/>, anything else <see cref="DependencyTreeGroup.DirectnessUnknown"/>.
    /// Null for a reached instance and in a lockfile without tops, whose top level lists every package.
    /// </summary>
    public DependencyTreeGroup? Group(int instance) => Graph is not { } graph || Tops.Count == 0 || Reached.Contains(instance) ? null
        : graph.Packages[instance].Directness == Evidence.DependencyDirectness.Transitive ? DependencyTreeGroup.PathNotRecorded
        : DependencyTreeGroup.DirectnessUnknown;

    /// <summary>The unreached instances of one group, in name order.</summary>
    public IEnumerable<int> Grouped(DependencyTreeGroup group) => Tops.Count == 0 ? [] : Unreached.Where(x => Group(x) == group);
}

/// <summary>
/// The dependency evidence of one serving build arranged in projects.
/// Files and their coverage are read once; lockfile graphs are read whole when a project needs them.
/// </summary>
internal sealed class DependencyProjectModel
{
    private readonly CorfedoDbContext _db;
    private readonly DependencyGraphCache? _cache;
    public required Guid Build { get; init; }
    public required IReadOnlyDictionary<int, Evidence.DependencyFile> Files { get; init; }
    private ILookup<int, string> _published = Array.Empty<string>().ToLookup(x => 0);
    private readonly Dictionary<int, LockfileGraph> _graphs = [];
    private readonly Dictionary<int, (Evidence.DependencyRequirement[] All, Evidence.DependencyRequirement[] Inventory)> _declared = [];
    private readonly Dictionary<int, FileContexts> _contexts = [];

    private DependencyProjectModel(CorfedoDbContext db, DependencyGraphCache? cache) => (_db, _cache) = (db, cache);

    /// <summary>The revision a projects read hands to tree, match and use reads: a digest of the serving build.</summary>
    public static string Revision(Guid build) => Base64Url.EncodeToString(SHA256.HashData(build.ToByteArray()).AsSpan(0, 12));

    public static void Check(string? revision, Guid build)
    {
        if (revision is not null && revision != Revision(build))
            throw new OperationFailure(FailureCode.Conflict, "Another build now serves the repository. Reload the dependencies.");
    }

    /// <summary>The model of a build; with <paramref name="cache"/>, its lockfile graphs come from and go to the cache.</summary>
    public static async Task<DependencyProjectModel> LoadAsync(CorfedoDbContext db, Guid build, CancellationToken cancellationToken,
        DependencyGraphCache? cache = null)
    {
        var files = await db.DependencyFiles.AsNoTracking().Where(x => x.BuildId == build && x.Outcome == Evidence.DependencyFileOutcome.Parsed)
            .ToDictionaryAsync(x => x.FileOrdinal, cancellationToken);
        var published = await db.PublishedDependencyPackages.AsNoTracking().Where(x => x.BuildId == build).OrderBy(x => x.PackageOrdinal)
            .ToArrayAsync(cancellationToken);
        return new DependencyProjectModel(db, cache) { Build = build, Files = files, _published = published.ToLookup(x => x.FileOrdinal, x => x.Name) };
    }

    /// <summary>Reads the graphs of the lockfiles, all of them without an argument, in two statements.</summary>
    public async Task LoadGraphsAsync(IEnumerable<int>? lockfiles, CancellationToken cancellationToken)
    {
        int[] wanted = [.. (lockfiles ?? Files.Values.Where(x => x.Kind == Evidence.DependencyFileKind.Lockfile).Select(x => x.FileOrdinal))
            .Distinct().Where(x => !_graphs.ContainsKey(x))];
        foreach (var file in wanted)
            if (_cache?.Get(Build, file) is { } cached)
            {
                _graphs[file] = cached;
                _contexts.TryAdd(file, cached.Contexts);
            }
        wanted = [.. wanted.Where(x => !_graphs.ContainsKey(x))];
        if (wanted.Length == 0) return;
        var packages = (await _db.DependencyPackages.AsNoTracking().Where(x => x.BuildId == Build && wanted.Contains(x.FileOrdinal))
            .ToArrayAsync(cancellationToken)).ToLookup(x => x.FileOrdinal);
        var edges = (await _db.DependencyRequirements.AsNoTracking().Where(x => x.BuildId == Build && wanted.Contains(x.FileOrdinal) && x.ResolvedPackageOrdinal != null)
            .Select(x => new { x.FileOrdinal, x.FromPackageOrdinal, x.ResolvedPackageOrdinal, x.RequirementOrdinal, x.ContextOrdinal }).ToArrayAsync(cancellationToken))
            .ToLookup(x => x.FileOrdinal, x => new LockfileEdge
            {
                From = x.FromPackageOrdinal,
                To = x.ResolvedPackageOrdinal!.Value,
                Requirement = x.RequirementOrdinal,
                Context = x.ContextOrdinal,
            });
        await LoadContextsAsync(wanted, cancellationToken);
        foreach (var file in wanted)
        {
            _graphs[file] = LockfileGraph.Of(Files[file], Contexts(file), packages[file], edges[file]);
            _cache?.Add(Build, file, _graphs[file], packages[file].Count(), edges[file].Count());
        }
    }

    /// <summary>Reads the root requirements of manifests, workflows and lockfiles, all of them without an argument.</summary>
    public async Task LoadDeclaredAsync(IEnumerable<int>? files, CancellationToken cancellationToken)
    {
        int[] wanted = [.. (files ?? Files.Values.Where(x => x.Kind is Evidence.DependencyFileKind.Manifest or Evidence.DependencyFileKind.Lockfile)
                .Select(x => x.FileOrdinal))
            .Distinct().Where(x => !_declared.ContainsKey(x))];
        if (wanted.Length == 0) return;
        var rows = (await _db.DependencyRequirements.AsNoTracking().Where(x => x.BuildId == Build && wanted.Contains(x.FileOrdinal) && x.FromPackageOrdinal == null)
            .OrderBy(x => x.RequirementOrdinal).ToArrayAsync(cancellationToken)).ToLookup(x => x.FileOrdinal);
        await LoadContextsAsync(wanted, cancellationToken);
        foreach (var file in wanted) _declared[file] = ([.. rows[file]], [.. rows[file].Where(x => DependencyRows.Inventory(x.SourceKind))]);
    }

    private async Task LoadContextsAsync(int[] files, CancellationToken cancellationToken)
    {
        int[] wanted = [.. files.Where(x => !_contexts.ContainsKey(x))];
        if (wanted.Length == 0) return;
        var loaded = await FileContexts.LoadAsync(_db, Build, wanted, cancellationToken);
        foreach (var file in wanted) _contexts[file] = loaded.GetValueOrDefault(file, FileContexts.None);
    }

    /// <summary>The contexts of a file whose graph or declarations are loaded.</summary>
    public FileContexts Contexts(int file) => _contexts[file];

    /// <summary>The loaded root requirements of a file that are inventory (<see cref="DependencyRows.Inventory"/>): counted and matched by
    /// name.</summary>
    public IReadOnlyList<Evidence.DependencyRequirement> Declared(int file) => _declared.TryGetValue(file, out var rows) ? rows.Inventory : [];

    /// <summary>The loaded root requirements of a manifest listed as tree rows: every one as written, local ones included.</summary>
    public IReadOnlyList<Evidence.DependencyRequirement> Listed(int manifest) => _declared.TryGetValue(manifest, out var rows) ? rows.All : [];

    /// <summary>
    /// The build's projects without their graphs: each parsed lockfile with the manifests it covers, each manifest no lockfile
    /// covers, and the workflows; in order of their directory, then path, so the repository root comes first, with workflows last.
    /// </summary>
    public IReadOnlyList<(DependencyProjectKind Kind, string? Path, int[] Files)> Outline()
    {
        var covered = Files.Values.Where(x => x.CoveringLockfileOrdinal is not null).OrderBy(x => x.Path, StringComparer.Ordinal)
            .ToLookup(x => x.CoveringLockfileOrdinal!.Value, x => x.FileOrdinal);
        var projects = new List<(DependencyProjectKind, string?, int[])>();
        foreach (var file in Files.Values.OrderBy(x => LockfileCoverage.Directory(x.Path), StringComparer.Ordinal).ThenBy(x => x.Path, StringComparer.Ordinal))
        {
            if (file.Kind == Evidence.DependencyFileKind.Lockfile)
            {
                int[] manifests = [.. covered[file.FileOrdinal]];
                projects.Add((manifests.Length > 0 ? DependencyProjectKind.Locked : DependencyProjectKind.Lockfile, file.Path, [file.FileOrdinal, .. manifests]));
            }
            else if (file.Kind == Evidence.DependencyFileKind.Manifest && file.Ecosystem != Evidence.DependencyEcosystem.GithubActions && file.CoveringLockfileOrdinal is null)
                projects.Add((DependencyProjectKind.Manifest, file.Path, [file.FileOrdinal]));
        }
        int[] workflows = [.. Files.Values.Where(x => x.Kind == Evidence.DependencyFileKind.Manifest && x.Ecosystem == Evidence.DependencyEcosystem.GithubActions)
            .OrderBy(x => x.Path, StringComparer.Ordinal).Select(x => x.FileOrdinal)];
        if (workflows.Length > 0) projects.Add((DependencyProjectKind.Workflows, null, workflows));
        return projects;
    }

    /// <summary>The project a request names, or NotFound.</summary>
    public (DependencyProjectKind Kind, string? Path, int[] Files) Find(DependencyProjectKind kind, string? path) =>
        Outline().FirstOrDefault(x => x.Kind == kind && x.Path == path) is { Files: not null } found ? found
            : throw new OperationFailure(FailureCode.NotFound, "The serving build has no such dependency project.");

    /// <summary>The project of a lockfile, manifest or workflow file, if any.</summary>
    public (DependencyProjectKind Kind, string? Path, int[] Files)? ProjectOf(int file) => Outline().Where(x => x.Files.Contains(file))
        .Select(x => ((DependencyProjectKind, string?, int[])?)x).FirstOrDefault();

    /// <summary>
    /// The project with its graph; the graph must be loaded, and the declarations for its files. A lockfile project lists the
    /// manifests it covers in its own directory (of several, the ones that declare a requirement) and the lockfile.
    /// </summary>
    public DependencyProjectLayout Layout((DependencyProjectKind Kind, string? Path, int[] Files) project)
    {
        if (project.Kind == DependencyProjectKind.Workflows)
        {
            var workflows = project.Files.Select(x => Files[x]).ToArray();
            return new()
            {
                Kind = project.Kind, Ecosystem = DependencyEcosystem.GithubActions, Name = "", Directory = CommonDirectory(workflows.Select(x => x.Path)),
                Files = [.. workflows.Select(x => new DependencyProjectFile { Path = x.Path, Kind = DependencyFileKind.Manifest })], Declaring = workflows
            };
        }
        var main = Files[project.Files[0]];
        var directory = LockfileCoverage.Directory(main.Path);
        if (project.Kind == DependencyProjectKind.Manifest)
        {
            var checksums = DependencyReads.GoLinks([.. Files.Values]).Where(x => x.ModFile == main.FileOrdinal).Select(x => Files[x.SumFile]);
            return new()
            {
                Kind = project.Kind,
                Path = main.Path,
                Ecosystem = (DependencyEcosystem)main.Ecosystem,
                Name = NameOf(main),
                Directory = directory,
                Files =
                [
                    new() { Path = main.Path, Kind = DependencyFileKind.Manifest },
                    .. checksums.Select(x => new DependencyProjectFile { Path = x.Path, Kind = DependencyFileKind.Checksums }),
                ],
                Declaring = [main],
                DeclaredReason = DependencyRows.Reason(main),
            };
        }
        var manifests = project.Files.Skip(1).Select(x => Files[x]).ToArray();
        var beside = manifests.Where(x => LockfileCoverage.Directory(x.Path) == directory).ToArray();
        return new()
        {
            Kind = project.Kind, Path = main.Path, Ecosystem = (DependencyEcosystem)main.Ecosystem, Graph = _graphs[main.FileOrdinal],
            Name = beside.Length > 0 ? NameOf(beside[0]) : LastSegment(directory), Directory = directory, Declaring = [main, .. manifests],
            Files = [.. (beside.Length == 1 ? beside : beside.Where(x => Declared(x.FileOrdinal).Count > 0))
                    .Select(x => new DependencyProjectFile { Path = x.Path, Kind = DependencyFileKind.Manifest }),
                new() { Path = main.Path, Kind = DependencyFileKind.Lockfile }]
        };
    }

    /// <summary>
    /// The declared rows a project lists after its packages: its files' root requirements shown as declared or action rows
    /// (<see cref="DependencyRows.Origin"/>), in name, path and ordinal order; the declarations must be loaded.
    /// </summary>
    public IEnumerable<(Evidence.DependencyFile File, Evidence.DependencyRequirement Requirement)> DeclaredRows(DependencyProjectLayout layout) =>
        layout.Declaring.SelectMany(file => Declared(file.FileOrdinal).Where(x => DependencyRows.Origin(x) is not null).Select(x => (File: file, Requirement: x)))
            .OrderBy(x => x.Requirement.CanonicalName, StringComparer.Ordinal).ThenBy(x => x.File.Path, StringComparer.Ordinal).ThenBy(x => x.Requirement.RequirementOrdinal);

    public LockfileGraph Graph(int lockfile) => _graphs[lockfile];

    /// <summary>
    /// The instances that are packages (<see cref="DependencyRows.Inventory"/>) in name, version and ordinal order: those counted and
    /// matched by name. Tree levels list every instance (<see cref="Ordered"/>), local ones as written.
    /// </summary>
    public static IEnumerable<int> Shown(LockfileGraph graph, IEnumerable<int> instances) =>
        Ordered(graph, instances).Where(x => DependencyRows.Inventory(graph.Packages[x].SourceKind));

    /// <summary>Instances in name, version and ordinal order.</summary>
    public static IEnumerable<int> Ordered(LockfileGraph graph, IEnumerable<int> instances) =>
        instances.Distinct().OrderBy(x => graph.Packages[x].CanonicalName, StringComparer.Ordinal).ThenBy(x => graph.Packages[x].Version, StringComparer.Ordinal).ThenBy(x => x);

    // The package a manifest publishes, or its directory's last segment.
    private string NameOf(Evidence.DependencyFile manifest) => _published[manifest.FileOrdinal].FirstOrDefault() ?? LastSegment(LockfileCoverage.Directory(manifest.Path));

    private static string LastSegment(string directory) => directory[(directory.LastIndexOf('/') + 1)..];

    private static string CommonDirectory(IEnumerable<string> paths) => paths.Select(LockfileCoverage.Directory)
        .Aggregate((string?)null, (common, x) => common is null ? x : LockfileCoverage.IsWithin(x, common) ? common
            : string.Join('/', common.Split('/').Zip(x.Split('/')).TakeWhile(p => p.First == p.Second).Select(p => p.First))) ?? "";
}
