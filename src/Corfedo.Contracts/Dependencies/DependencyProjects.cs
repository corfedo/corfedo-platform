using System.Text.Json.Serialization;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Vulnerabilities;
using MessagePack;

namespace Corfedo.Contracts.Dependencies;

// Locked: a lockfile and the manifests it covers. Lockfile: a lockfile that covers no parsed manifest. Manifest: a manifest
// no lockfile covers, including container files. Workflows: every GitHub Actions workflow of the repository.
public enum DependencyProjectKind { Locked, Lockfile, Manifest, Workflows }
// Package: a lockfile instance. Requirement: a declaration, action reference or image no lockfile resolves.
public enum DependencyTreeRowKind { Package, Requirement }
// The instances of a lockfile with direct packages that none of them reaches. PathNotRecorded: stated not direct (the lockfile
// or its manifest names the project's own dependencies) where the lockfile does not record what requires them.
// DirectnessUnknown: nothing states whether they are direct.
public enum DependencyTreeGroup { PathNotRecorded, DirectnessUnknown }

/// <summary>
/// The dependency projects of a repository's serving build: each lockfile with the manifests it covers, each manifest no
/// lockfile covers and the repository's workflows, in file path order with workflows last. Counts are evidence rows:
/// installed instances of a lockfile and its declared rows, or declarations. With SecurityRead, projects carry how many rows
/// have open or uncertain findings.
/// </summary>
[Operation("dependencies.repository.projects", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepository(RepositoryPermissions.DependenciesRead)]
[MessagePackObject]
public sealed record ListDependencyProjectsRequest : IOperation<ListDependencyProjectsResponse>
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [RepositoryTarget]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public string? Cursor { get; init; }
    [Key(2)] public int Limit { get; init; } = 200;
    public void Validate()
    {
        if (RepositoryId <= 0 || Limit is < 1 or > 200 || Cursor is { Length: 0 or > 4096 })
            throw new OperationFailure(FailureCode.InvalidArgument, "Use a positive repository, a page limit of 1–200 and a cursor from a previous page.");
    }
}

[MessagePackObject]
public sealed record ListDependencyProjectsResponse
{
    // The dependency coverage of the serving build; only Scanned and Partial have projects.
    [Key(0)] public required DependencyCoverageState State { get; init; }
    // The repository's security analysis state; null without SecurityRead.
    [Key(1)] public RepositorySecurityState? SecurityState { get; init; }
    // The serving build the projects describe; tree, match and use reads fail with Conflict for another.
    [Key(2)] public string? Revision { get; init; }
    [Key(3)] public string? Commit { get; init; }
    [Key(4)] public required bool CodeReadable { get; init; }
    [Key(5)] public required IReadOnlyList<DependencyProject> Projects { get; init; }
    [Key(6)] public string? NextCursor { get; init; }
    [Key(7)] public required long Total { get; init; }
    // Distinct packages (ecosystem and name) over every project, and with SecurityRead those with open or uncertain findings
    // in any row.
    [Key(8)] public required long Packages { get; init; }
    [Key(9)] public long? WithFindings { get; init; }
}

[MessagePackObject]
public sealed record DependencyProject
{
    [Key(0)] public required DependencyProjectKind Kind { get; init; }
    // The lockfile, or the manifest of a Manifest project; null for workflows. Tree reads name the project by it.
    [Key(1)] public string? Path { get; init; }
    [Key(2)] public required DependencyEcosystem Ecosystem { get; init; }
    // The package the project's manifest publishes, or its directory's last segment; empty at the repository root.
    [Key(3)] public required string Name { get; init; }
    [Key(4)] public required string Directory { get; init; }
    // The project's files: the manifests beside the lockfile, the lockfile, and a go.sum beside a go.mod; every workflow of Workflows.
    [Key(5)] public required IReadOnlyList<DependencyProjectFile> Files { get; init; }
    // Direct dependencies (the lockfile's direct packages and declared rows), and every instance or declaration.
    [Key(7)] public required long Direct { get; init; }
    [Key(8)] public required long Total { get; init; }
    // A lockfile's direct packages, local ones included, without its declared rows; a lockfile with none lists every package at
    // its top level.
    [Key(14)] public required long DirectPackages { get; init; }
    // Lockfile instances no direct package reaches, by group (DependencyTreeGroup); both zero when the lockfile has no direct package.
    [Key(9)] public required long PathNotRecorded { get; init; }
    [Key(13)] public required long DirectnessUnknown { get; init; }
    // Why a Manifest project's declarations are declared; null for other kinds.
    [Key(10)] public DeclaredReason? DeclaredReason { get; init; }
    // Rows with open or uncertain findings, and their highest severity; null without SecurityRead.
    [Key(11)] public long? WithFindings { get; init; }
    [Key(12)] public SecuritySeverity? Severity { get; init; }
}

[MessagePackObject]
public sealed record DependencyProjectFile
{
    [Key(0)] public required string Path { get; init; }
    [Key(1)] public required DependencyFileKind Kind { get; init; }
}

/// <summary>
/// One level of a project's tree in the serving build: a project's direct dependencies (a lockfile's direct packages, or every
/// package of a lockfile without one, then its declared rows), the requirements of one instance, or one group of the instances
/// no direct package reaches. Instance rows carry how many
/// requirements they have in the lockfile and whether they are already on the path (a cycle); with SecurityRead, their
/// findings and the affected packages below them. Rows are in name order and paged.
/// </summary>
[Operation("dependencies.repository.tree", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepository(RepositoryPermissions.DependenciesRead)]
[MessagePackObject]
public sealed record ListDependencyTreeRequest : IOperation<ListDependencyTreeResponse>
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [RepositoryTarget]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public required string Revision { get; init; }
    [Key(2)] public required DependencyProjectKind Project { get; init; }
    [Key(3)] public string? Path { get; init; }
    // An instance of the lockfile: lists its requirements. The ancestors are the instances above it on the row's path.
    [Key(5)] public int? Parent { get; init; }
    [Key(6)] public IReadOnlyList<int> Ancestors { get; init; } = [];
    // Lists one group of the lockfile's instances no direct package reaches.
    [Key(7)] public DependencyTreeGroup? Group { get; init; }
    [Key(8)] public string? Cursor { get; init; }
    [Key(9)] public int Limit { get; init; } = 200;
    public void Validate()
    {
        DependencyProjectRequests.ValidateProject(RepositoryId, Revision, Project, Path);
        if ((Parent is not null && Group is not null) || Parent < 0 || Ancestors.Count > 256 || Ancestors.Any(x => x < 0)
            || (Group is { } group && !Enum.IsDefined(group))
            || Limit is < 1 or > 1000 || Cursor is { Length: 0 or > 4096 } || ((Parent is not null || Group is not null)
                && Project is not (DependencyProjectKind.Locked or DependencyProjectKind.Lockfile)))
            throw new OperationFailure(FailureCode.InvalidArgument,
                "Name one level of a lockfile project (an instance or a group of unreached instances), at most 256 ancestors, a page limit of 1–1000 and a cursor from a previous page.");
    }
}

[MessagePackObject]
public sealed record ListDependencyTreeResponse
{
    [Key(0)] public required IReadOnlyList<DependencyTreeRow> Rows { get; init; }
    [Key(1)] public string? NextCursor { get; init; }
    [Key(2)] public required long Total { get; init; }
}

[MessagePackObject]
public sealed record DependencyTreeRow
{
    [Key(0)] public required DependencyTreeRowKind Kind { get; init; }
    [Key(1)] public required DependencyEcosystem Ecosystem { get; init; }
    // The package name as the file writes it.
    [Key(2)] public required string Name { get; init; }
    [Key(3)] public required string CanonicalName { get; init; }
    // The installed version, declared constraint (the supplied one when another file of the checkout supplies it), action ref or
    // image tag.
    [Key(4)] public required string Text { get; init; }
    [Key(5)] public DependencyReferenceKind? ReferenceKind { get; init; }
    [Key(6)] public DependencyKind? Scope { get; init; }
    [Key(7)] public DependencySourceKind? SourceKind { get; init; }
    // The lockfile of an instance, the file of a requirement.
    [Key(8)] public required string Path { get; init; }
    [Key(9)] public string? Location { get; init; }
    // The package ordinal of an instance, the requirement ordinal of a requirement.
    [Key(10)] public int? Ordinal { get; init; }
    // Resolved requirements: the rows one level below.
    [Key(11)] public required int Requirements { get; init; }
    // The instance is already on the row's path; its requirements are not listed.
    [Key(12)] public required bool Cycle { get; init; }
    // Null without SecurityRead.
    [Key(13)] public DependencyRowSecurity? Security { get; init; }
    // The contexts of its file the row is limited to, in ordinal order: an instance's lockfile contexts (NuGet target
    // sections, Gradle configurations) when it is not in all of them, or a requirement's workflow job or Dockerfile stage.
    // Empty when the row applies to the whole file.
    [Key(14)] public IReadOnlyList<string> Contexts { get; init; } = [];
    // A workflow row stands for every use of its action and ref: the number of uses and of workflow files they are in. Its
    // path and ordinal are its first use's; its contexts are the jobs of its uses when they are in one file, otherwise empty.
    [Key(15)] public int Uses { get; init; } = 1;
    [Key(16)] public int Files { get; init; } = 1;
    // Why a declared requirement row is declared; null for other rows.
    [Key(17)] public DeclaredReason? DeclaredReason { get; init; }
}

/// <summary>
/// The findings of a row and of the affected instances below it. A row advisories are not checked for has no findings
/// and is never clean; its check names the reason.
/// </summary>
[MessagePackObject]
public sealed record DependencyRowSecurity
{
    [Key(0)] public AdvisoryCheck? Check { get; init; }
    [Key(1)] public required long OpenFindings { get; init; }
    [Key(2)] public required long UncertainFindings { get; init; }
    [Key(3)] public SecuritySeverity? Severity { get; init; }
    // The subject findings of the row carry (the findings version filter); null when not checked.
    [Key(4)] public string? Subject { get; init; }
    // Distinct instances below the row, through any requirement, with open or uncertain findings, and their highest severity.
    [Key(5)] public required long Below { get; init; }
    [Key(6)] public SecuritySeverity? BelowSeverity { get; init; }
    // Advisory groups that affect some but not every version the row's declared range admits.
    [Key(7)] public long PartialOverlaps { get; init; }
}

/// <summary>
/// The rows of a repository's serving build that match a filter, or every row without one, each with the shortest path from
/// its project's top level, so the tree can show them expanded. A match no direct package reaches has an empty path and
/// its group.
/// At most 500 matches.
/// </summary>
[Operation("dependencies.repository.matches", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepository(RepositoryPermissions.DependenciesRead)]
[MessagePackObject]
public sealed record ListDependencyMatchesRequest : IOperation<ListDependencyMatchesResponse>
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [RepositoryTarget]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public required string Revision { get; init; }
    // A substring of the package name, ignoring case.
    [Key(2)] public string? Query { get; init; }
    [Key(3)] public DependencyEcosystem? Ecosystem { get; init; }
    // Only rows with open or uncertain findings; requires SecurityRead.
    [Key(4)] public bool Vulnerable { get; init; }
    public void Validate()
    {
        if (RepositoryId <= 0 || Revision.Length is 0 or > 64 || (Ecosystem is { } ecosystem && !Enum.IsDefined(ecosystem)))
            throw new OperationFailure(FailureCode.InvalidArgument, "Use a positive repository, the projects' revision and a known ecosystem.");
        if (Query is not null && (Query.Length > 256 || Query.Trim().Length == 0))
            throw new OperationFailure(FailureCode.InvalidArgument, "A name filter has 1–256 characters, not counting surrounding spaces.");
    }
}

[MessagePackObject]
public sealed record ListDependencyMatchesResponse
{
    [Key(0)] public required IReadOnlyList<DependencyMatch> Matches { get; init; }
    // More rows matched than were returned.
    [Key(1)] public required bool Truncated { get; init; }
}

[MessagePackObject]
public sealed record DependencyMatch
{
    [Key(0)] public required DependencyProjectKind Project { get; init; }
    [Key(1)] public string? ProjectPath { get; init; }
    // The instances above the match, from the top level of its project.
    [Key(2)] public required IReadOnlyList<DependencyTreeRow> Path { get; init; }
    [Key(3)] public required DependencyTreeRow Row { get; init; }
    // The group of an instance no direct package reaches; null for any other match.
    [Key(4)] public DependencyTreeGroup? Group { get; init; }
}

/// <summary>
/// One use of a package in a repository's serving build, for its preview: the row, its project, how the lockfile brings
/// it in (up to three shortest evidenced chains from the lockfile's direct packages and how many others of that length), the
/// instances it requires and that require it, and for a direct dependency the manifests that declare it. The use is a
/// file, package and version, constraint or ref, with a location or ordinal when the file has several such rows; an
/// instance is chosen by its shortest chain.
/// </summary>
[Operation("dependencies.repository.use", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepository(RepositoryPermissions.DependenciesRead)]
[MessagePackObject]
public sealed record GetDependencyUseRequest : IOperation<GetDependencyUseResponse>
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [RepositoryTarget]
    [Key(0)] public required long RepositoryId { get; init; }
    // The lockfile, manifest or workflow file.
    [Key(1)] public required string Path { get; init; }
    [Key(2)] public required DependencyEcosystem Ecosystem { get; init; }
    // The package name, compared after the ecosystem's canonical form.
    [Key(3)] public required string Name { get; init; }
    [Key(4)] public required PackageOrigin Origin { get; init; }
    // The installed version, declared constraint or action ref, or the finding subject of any of them.
    [Key(5)] public required string Text { get; init; }
    [Key(6)] public string? Location { get; init; }
    // The row's ordinal in the build the revision names; ignored for another revision.
    [Key(7)] public int? Ordinal { get; init; }
    [Key(8)] public string? Revision { get; init; }
    public void Validate()
    {
        PackageNames.Validate(Ecosystem, Name);
        if (RepositoryId <= 0 || Path.Length is 0 or > 4096 || !Enum.IsDefined(Origin) || Text.Length > 1024 || Location is { Length: 0 or > 4096 }
            || Ordinal < 0 || Revision is { Length: 0 or > 64 })
            throw new OperationFailure(FailureCode.InvalidArgument, "Name a file, a known origin, a text of at most 1,024 characters and an optional location and ordinal.");
    }
}

[MessagePackObject]
public sealed record GetDependencyUseResponse
{
    [Key(0)] public required string Revision { get; init; }
    [Key(1)] public string? Commit { get; init; }
    [Key(2)] public required bool CodeReadable { get; init; }
    // Null when the serving build has no such use.
    [Key(3)] public DependencyTreeRow? Row { get; init; }
    [Key(4)] public DependencyProject? Project { get; init; }
    [Key(5)] public IReadOnlyList<DependencyChain> Chains { get; init; } = [];
    // Other chains of the shortest length (saturating).
    [Key(6)] public long OtherChains { get; init; }
    [Key(7)] public IReadOnlyList<DependencyTreeRow> DependsOn { get; init; } = [];
    [Key(8)] public IReadOnlyList<DependencyTreeRow> RequiredBy { get; init; } = [];
    [Key(9)] public IReadOnlyList<DependencyDeclaration> Declarations { get; init; } = [];
    // The instance's directness in its lockfile, which says how a use without chains is used; null for a requirement row.
    [Key(10)] public DependencyDirectness? Directness { get; init; }
}

/// <summary>An evidenced chain inside one lockfile: instances from a direct package down to the use.</summary>
[MessagePackObject]
public sealed record DependencyChain
{
    [Key(1)] public required IReadOnlyList<DependencyTreeRow> Steps { get; init; }
    // The lockfile contexts in which every step of the chain holds, in ordinal order; empty for a lockfile without contexts.
    [Key(2)] public IReadOnlyList<string> Contexts { get; init; } = [];
}

[MessagePackObject]
public sealed record DependencyDeclaration
{
    [Key(0)] public required string Path { get; init; }
    // The constraint as written in Path.
    [Key(1)] public required string Constraint { get; init; }
    [Key(2)] public DependencyKind? Scope { get; init; }
    [Key(3)] public required DependencySpecification Specification { get; init; }
}

internal static class DependencyProjectRequests
{
    public static void ValidateProject(long repositoryId, string revision, DependencyProjectKind project, string? path)
    {
        if (repositoryId <= 0 || revision.Length is 0 or > 64 || !Enum.IsDefined(project) || path is { Length: 0 or > 4096 }
            || (project == DependencyProjectKind.Workflows) != (path is null))
            throw new OperationFailure(FailureCode.InvalidArgument, "Use a positive repository, the projects' revision and a project with its path (none for workflows).");
    }
}
