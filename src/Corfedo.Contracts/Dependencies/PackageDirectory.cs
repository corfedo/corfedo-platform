using System.Text.Json.Serialization;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Vulnerabilities;
using MessagePack;

namespace Corfedo.Contracts.Dependencies;

/// <summary>
/// The packages the applied serving builds of repositories with DependenciesRead use: installed instances, declarations no
/// lockfile resolves and action references. Each package has its repository count, its versions in use, and, over
/// repositories where the caller also has SecurityRead, its open and uncertain findings. Packages with findings come
/// first by highest severity, then by repository count and name; pages continue with a cursor.
/// </summary>
[Operation("dependencies.packages.directory", PlatformRole.Gateway)]
[Expose(PlatformRole.Web, PlatformRole.Api, PlatformRole.Mcp, PlatformRole.AiExecutor, PlatformRole.AiScripts)]
[RequiresRepositories(RepositoryPermissions.DependenciesRead)]
[MessagePackObject]
public sealed record ListPackageDirectoryRequest : IOperation<ListPackageDirectoryResponse>
{
    // A prefix or substring of the canonical name, ignoring case.
    [Key(0)] public string? Query { get; init; }
    [Key(1)] public DependencyEcosystem? Ecosystem { get; init; }
    // Only packages with open or uncertain findings.
    [Key(2)] public bool Findings { get; init; }
    [Key(3)] public string? Cursor { get; init; }
    [Key(4)] public int Limit { get; init; } = 50;
    public void Validate()
    {
        if ((Ecosystem is { } ecosystem && !Enum.IsDefined(ecosystem)) || Limit is < 1 or > 100 || Cursor is { Length: 0 or > 4096 })
            throw new OperationFailure(FailureCode.InvalidArgument, "Use a known ecosystem, a page limit of 1–100 and a cursor from a previous page.");
        if (Query is not null && (Query.Length > 256 || Query.Trim().Length == 0))
            throw new OperationFailure(FailureCode.InvalidArgument, "A name filter has 1–256 characters, not counting surrounding spaces.");
    }
}

[MessagePackObject]
public sealed record ListPackageDirectoryResponse
{
    [Key(0)] public required IReadOnlyList<PackageDirectoryRow> Rows { get; init; }
    [Key(1)] public string? NextCursor { get; init; }
    [Key(2)] public required long Total { get; init; }
    // The visible repositories' coverage, with the gaps of the requested ecosystem or of every ecosystem.
    [Key(3)] public required DependencyCoverage Coverage { get; init; }
}

[MessagePackObject]
public sealed record PackageDirectoryRow
{
    [Key(0)] public required DependencyEcosystem Ecosystem { get; init; }
    [Key(1)] public required string CanonicalName { get; init; }
    // A name as an evidence row records it.
    [Key(2)] public required string Name { get; init; }
    [Key(3)] public required long Repositories { get; init; }
    // Installed versions, declared constraints and action refs in use.
    [Key(4)] public required long Versions { get; init; }
    // At most three installed versions, newest first, or the first declared texts when none is installed.
    [Key(5)] public required IReadOnlyList<string> Newest { get; init; }
    // Null without SecurityRead on any using repository.
    [Key(6)] public long? OpenFindings { get; init; }
    [Key(7)] public long? UncertainFindings { get; init; }
    [Key(8)] public SecuritySeverity? Severity { get; init; }
}

/// <summary>
/// The repositories that use a package, or one of its versions, with every use: its file, version, constraint or ref,
/// directness and, for a lockfile instance, the packages between the lockfile's top and it on the shortest evidenced chain.
/// Repositories with SecurityRead carry the open and uncertain findings of each use. Repositories with findings come first
/// by highest severity, then by name; pages hold repositories. A request with the usage revision fails with Conflict when
/// it changed.
/// </summary>
[Operation("dependencies.packages.uses", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepositories(RepositoryPermissions.DependenciesRead)]
[MessagePackObject]
public sealed record ListPackageUsesRequest : IOperation<ListPackageUsesResponse>
{
    [Key(0)] public required DependencyEcosystem Ecosystem { get; init; }
    [Key(1)] public required string Name { get; init; }
    // One version: the usage row's origin and text. Without them, every version.
    [Key(2)] public PackageOrigin? Origin { get; init; }
    [Key(3)] public string? Text { get; init; }
    [Key(4)] public string? Revision { get; init; }
    [Key(5)] public string? Cursor { get; init; }
    [Key(6)] public int Limit { get; init; } = 50;
    public void Validate()
    {
        PackageNames.Validate(Ecosystem, Name);
        if ((Origin is { } origin && !Enum.IsDefined(origin)) || Origin is null != Text is null || Text is { Length: > 1024 } || Limit is < 1 or > 100
            || Cursor is { Length: 0 or > 4096 } || Revision is { Length: 0 or > 64 })
            throw new OperationFailure(FailureCode.InvalidArgument,
                "Use a known origin with a text of at most 1,024 characters or neither, a page limit of 1–100 and a cursor from a previous page.");
    }
}

[MessagePackObject]
public sealed record ListPackageUsesResponse
{
    [Key(0)] public required IReadOnlyList<PackageUseRepository> Repositories { get; init; }
    [Key(1)] public string? NextCursor { get; init; }
    [Key(2)] public required long Total { get; init; }
    [Key(3)] public required string Revision { get; init; }
}

[MessagePackObject]
public sealed record PackageUseRepository
{
    [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public required string RepositoryName { get; init; }
    [Key(2)] public required IReadOnlyList<PackageUse> Uses { get; init; }
    // Whether the caller has SecurityRead on the repository; without it the uses carry no findings.
    [Key(3)] public required bool SecurityReadable { get; init; }
}

[MessagePackObject]
public sealed record PackageUse
{
    [Key(0)] public required string Path { get; init; }
    [Key(1)] public required PackageOrigin Origin { get; init; }
    [Key(2)] public required string Text { get; init; }
    [Key(3)] public required DependencyDirectness Directness { get; init; }
    [Key(4)] public DependencyKind? Kind { get; init; }
    [Key(5)] public string? Location { get; init; }
    // The names between the lockfile's top and the instance on the shortest chain; empty for a direct use or without a chain.
    [Key(6)] public required IReadOnlyList<string> Via { get; init; }
    // Whether an installed use has an evidenced chain from the lockfile's top.
    [Key(7)] public required bool Chained { get; init; }
    [Key(8)] public required long OpenFindings { get; init; }
    [Key(9)] public required long UncertainFindings { get; init; }
    [Key(10)] public SecuritySeverity? Severity { get; init; }
    // Why the use is declared; set exactly for a declared use.
    [Key(11)] public DeclaredReason? DeclaredReason { get; init; }
    // Advisory groups that affect some but not every version a declared range admits.
    [Key(12)] public long PartialOverlaps { get; init; }
}
