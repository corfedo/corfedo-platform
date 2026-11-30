using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Sources;

public enum SourceSyncKind { Discovery, ChangeCheck }
public enum SourceSyncTrigger { Scheduled, Manual }
/// <summary>A run's state. LimitReached ends a discovery run at its page bound; Cancelled ends a run whose rule or connection changed.</summary>
public enum SourceSyncStatus { Active, Completed, LimitReached, Cancelled }

/// <summary>
/// Changes a connection's synchronization schedule. Intervals are minutes or null for manual only: change checks every 15, 60, 360
/// or 1440 minutes, discovery every 60, 360 or 1440. Intervals below the installation's minimum for the provider are rejected.
/// </summary>
[Operation("catalog.forge_connections.save_sync", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SourcesWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record SaveForgeConnectionSyncRequest : IOperation<SaveForgeConnectionSyncResponse>
{
    public static readonly IReadOnlyList<int> ChangeCheckIntervals = [15, 60, 360, 1440];
    public static readonly IReadOnlyList<int> DiscoveryIntervals = [60, 360, 1440];
    [Key(0)] public required Guid ForgeConnectionId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    [Key(2)] public int? ChangeCheckMinutes { get; init; }
    [Key(3)] public int? DiscoveryMinutes { get; init; }
    public void Validate()
    {
        ForgeConnectionRules.Connection(ForgeConnectionId);
        if (ExpectedRevision <= 0 || (ChangeCheckMinutes is { } check && !ChangeCheckIntervals.Contains(check))
            || (DiscoveryMinutes is { } discovery && !DiscoveryIntervals.Contains(discovery)))
            throw new OperationFailure(FailureCode.InvalidArgument,
                "Check for changes every 15, 60, 360 or 1440 minutes and find new repositories every 60, 360 or 1440 minutes, or manually only.");
    }
}
[MessagePackObject]
public sealed record SaveForgeConnectionSyncResponse
{
    [Key(0)] public required ForgeConnectionSnapshot Connection { get; init; }
}

/// <summary>
/// Requests discovery (all enabled rules, or one rule) or a change check of an enabled connection. The Worker runs it; the
/// response is the run to follow. A request while the same work is active returns that run.
/// </summary>
[Operation("catalog.forge_connections.request_sync", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SourcesWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record RequestForgeSyncRequest : IOperation<RequestForgeSyncResponse>
{
    [Key(0)] public required Guid ForgeConnectionId { get; init; }
    [Key(1)] public required SourceSyncKind Kind { get; init; }
    /// <summary>Discovery of one rule of the connection; null discovers with every enabled rule.</summary>
    [Key(2)] public Guid? RuleId { get; init; }
    public void Validate()
    {
        ForgeConnectionRules.Connection(ForgeConnectionId);
        if (!Enum.IsDefined(Kind) || RuleId == Guid.Empty || (RuleId is not null && Kind != SourceSyncKind.Discovery))
            throw new OperationFailure(FailureCode.InvalidArgument, "Request discovery, optionally of one rule, or a change check.");
    }
}
[MessagePackObject]
public sealed record RequestForgeSyncResponse
{
    /// <summary>The run that carries the request; for discovery of several rules, the first rule's run.</summary>
    [Key(0)] public required SyncActivitySnapshot Run { get; init; }
}

/// <summary>Discovery and change-check runs newest first, optionally of one connection, one rule or one kind.</summary>
[Operation("catalog.sync_activity.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SourcesRead)]
[MessagePackObject]
public sealed record ListSyncActivityRequest : IOperation<ListSyncActivityResponse>
{
    [Key(0)] public Guid? ForgeConnectionId { get; init; }
    [Key(1)] public Guid? RuleId { get; init; }
    [Key(2)] public SourceSyncKind? Kind { get; init; }
    [Key(3)] public string? Cursor { get; init; }
    [Key(4)] public int Limit { get; init; } = 20;
    public void Validate()
    {
        if (ForgeConnectionId == Guid.Empty || RuleId == Guid.Empty || (Kind is { } kind && !Enum.IsDefined(kind))
            || (RuleId is not null && Kind == SourceSyncKind.ChangeCheck) || Limit is < 1 or > 100 || Cursor is { Length: 0 or > 128 })
            throw new OperationFailure(FailureCode.InvalidArgument, "Use a page limit of 1–100 and a cursor from a previous page.");
    }
}
[MessagePackObject]
public sealed record ListSyncActivityResponse
{
    [Key(0)] public required IReadOnlyList<SyncActivitySnapshot> Runs { get; init; }
    [Key(1)] public string? NextCursor { get; init; }
}

[Operation("catalog.sync_activity.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SourcesRead)]
[MessagePackObject]
public sealed record GetSyncActivityRequest : IOperation<GetSyncActivityResponse>
{
    [Key(0)] public required Guid RunId { get; init; }
    public void Validate()
    {
        if (RunId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A run identity is required.");
    }
}
[MessagePackObject]
public sealed record GetSyncActivityResponse
{
    [Key(0)] public required SyncActivitySnapshot Run { get; init; }
}

/// <summary>A discovery or change-check run. Discovery counts apply to discovery runs and check counts to change checks.</summary>
[MessagePackObject]
public sealed record SyncActivitySnapshot
{
    [Key(0)] public required Guid RunId { get; init; }
    [Key(1)] public required SourceSyncKind Kind { get; init; }
    [Key(2)] public required Guid ForgeConnectionId { get; init; }
    [Key(3)] public Guid? RuleId { get; init; }
    [Key(4)] public string? RuleName { get; init; }
    [Key(5)] public required SourceSyncTrigger Trigger { get; init; }
    /// <summary>The member who requested a manual run, with their directory name when known.</summary>
    [Key(6)] public Guid? RequestedBy { get; init; }
    [Key(7)] public string? RequestedByName { get; init; }
    [Key(8)] public required SourceSyncStatus Status { get; init; }
    [Key(9)] public required DateTimeOffset StartedAt { get; init; }
    [Key(10)] public DateTimeOffset? CompletedAt { get; init; }
    /// <summary>The last provider failure: of the latest discovery page (cleared by a later accepted page) or the one that ended a check.</summary>
    [Key(11)] public SourceErrorCategory? FailureCategory { get; init; }
    /// <summary>An active run waits for the connection's provider limit until this time.</summary>
    [Key(12)] public DateTimeOffset? WaitingUntil { get; init; }
    [Key(13)] public int NextPage { get; init; }
    [Key(14)] public int RepositoriesSeen { get; init; }
    [Key(15)] public int RepositoriesSelected { get; init; }
    [Key(16)] public int RepositoriesAdded { get; init; }
    [Key(17)] public int RepositoriesNoLongerMatched { get; init; }
    [Key(18)] public int RepositoriesUnavailable { get; init; }
    [Key(19)] public int RepositoriesChecked { get; init; }
    /// <summary>The repositories a change check covers, counted when it starts.</summary>
    [Key(20)] public int RepositoriesToCheck { get; init; }
    [Key(21)] public int RepositoriesChanged { get; init; }
    [Key(22)] public int BuildsRequested { get; init; }
    [Key(23)] public int RepositoriesFailed { get; init; }
}
