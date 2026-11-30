using Corfedo.Contracts.Authorization;
using System.Text.Json.Serialization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Repositories;

[Operation("catalog.repositories.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Api)]
[RequiresRepositories(RepositoryPermissions.MetadataRead)]
[MessagePackObject]
public sealed record ListRepositoriesRequest : IOperation<ListRepositoriesResponse>
{
    [Key(0)] public int Limit { get; init; } = 25;
    [Key(1)] public string? Cursor { get; init; }
    public void Validate()
    {
        if (Limit is < 1 or > 100 || Cursor is { Length: 0 or > 4096 })
            throw new OperationFailure(FailureCode.InvalidArgument, "Use a page limit of 1–100 and an optional valid cursor.");
    }
}

[MessagePackObject]
public sealed record ListRepositoriesResponse
{
    [Key(0)] public required IReadOnlyList<RepositoryListing> Repositories { get; init; }
    [Key(1)] public string? NextCursor { get; init; }
}

[MessagePackObject]
public sealed record RepositoryListing
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [Key(0)] public required long RepositoryId { get; init; }
    // The canonical name: forge host with port and path prefix, "/", current name.
    [Key(1)] public required string Name { get; init; }
    // The serving build's full commit SHA, when one exists.
    [Key(2)] public string? Revision { get; init; }
    // The caller's current permissions on the repository.
    [Key(3)] public required Corfedo.Contracts.Authorization.RepositoryPermissions Permissions { get; init; }
    // Committer date of Revision.
    [Key(4)] public DateTimeOffset? CommittedAt { get; init; }
}

[Operation("catalog.index_configuration.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepository(RepositoryPermissions.IndexingRead)]
[MessagePackObject]
public sealed record GetIndexConfigurationRequest : IOperation<GetIndexConfigurationResponse>
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [RepositoryTarget]
    [Key(0)] public required long RepositoryId { get; init; }
    public void Validate()
    {
        if (RepositoryId <= 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "A positive repository ID is required.");
    }
}

[MessagePackObject]
public sealed record GetIndexConfigurationResponse
{
    [Key(0)] public required IndexConfigurationSnapshot Configuration { get; init; }
}

[Operation("catalog.index_configuration.update", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepository(RepositoryPermissions.IndexingWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record UpdateIndexConfigurationRequest : IOperation<UpdateIndexConfigurationResponse>
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [RepositoryTarget]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    [Key(2)] public required string RefSelector { get; init; }
    [Key(3)] public required RepositoryIndexSettings Settings { get; init; }
    public void Validate() => _ = Canonicalize();
    public UpdateIndexConfigurationRequest Canonicalize()
    {
        if (RepositoryId <= 0 || ExpectedRevision <= 0 || Settings is null)
            throw new OperationFailure(FailureCode.InvalidArgument, "Repository, configuration and positive expected revision are required.");
        RepositoryIndexSettings.ValidateRef(RefSelector);
        return this with { Settings = Settings.Canonicalize() };
    }
}

[MessagePackObject]
public sealed record UpdateIndexConfigurationResponse
{
    [Key(0)] public required IndexConfigurationSnapshot Configuration { get; init; }
}

[MessagePackObject]
public sealed record IndexConfigurationSnapshot
{
    [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    [Key(2)] public required string RefSelector { get; init; }
    [Key(3)] public required RepositoryIndexSettings Settings { get; init; }
    [Key(4)] public required string SettingsHash { get; init; }
}
