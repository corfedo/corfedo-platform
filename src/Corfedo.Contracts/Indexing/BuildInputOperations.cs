using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Indexing;

/// <summary>
/// The workspace's repositories with a serving build, each counted once by the first state that applies: built with the workspace's current
/// build inputs, paused, failed at the current inputs, or pending.
/// </summary>
[Operation("indexing.build_inputs.progress", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SettingsRead)]
[MessagePackObject]
public sealed record GetBuildInputProgressRequest : IOperation<GetBuildInputProgressResponse>;

[MessagePackObject]
public sealed record GetBuildInputProgressResponse
{
    // The serving build has the workspace's current inputs.
    [Key(0)] public required int Current { get; init; }
    // Indexing disabled, no eligible connection, or no live indexer can run the build.
    [Key(1)] public required int Paused { get; init; }
    // The desired build failed at the current inputs.
    [Key(2)] public required int Failed { get; init; }
    // Waiting for admission or an indexer, running, or accepted and waiting for publication.
    [Key(3)] public required int Pending { get; init; }
    [Key(4)] public required int Total { get; init; }
}
