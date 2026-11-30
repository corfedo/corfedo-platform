using Corfedo.Contracts.Authorization;
using System.Text.Json.Serialization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Search;

public enum SearchHistoryRecording { Disabled, ExplicitSubmission }

[MessagePackObject]
public sealed record SearchHistorySelection
{
    // Null include lists preserve omitted scope; empty lists preserve an explicitly empty selection.
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [Key(0)] public IReadOnlyList<long>? RepositoryIds { get; init; }
    [Key(1)] public IReadOnlyList<Guid>? ContextIds { get; init; }
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [Key(2)] public IReadOnlyList<long> ExcludedRepositoryIds { get; init; } = [];
    [Key(3)] public RepositoryDirectoryScope? Directory { get; init; }
}
[Operation("search.history.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SearchHistoryRead)]
[MessagePackObject]
public sealed record ListSearchHistoryRequest : IOperation<ListSearchHistoryResponse>;
[MessagePackObject]
public sealed record ListSearchHistoryResponse
{
    [Key(0)] public bool KeepSearchHistory { get; init; }
    [Key(1)] public IReadOnlyList<SearchHistoryItem> Entries { get; init; } = [];
}
[MessagePackObject]
public sealed record SearchHistoryItem
{
    [Key(0)] public required Guid EntryId { get; init; }
    [Key(1)] public required string Query { get; init; }
    [Key(3)] public CodeCaseMode CaseMode { get; init; }
    [Key(4)] public CodeResultType ResultType { get; init; } = CodeResultType.File;
    [Key(5)] public required SearchHistorySelection Scope { get; init; }
    [Key(6)] public required DateTimeOffset LastSubmittedAt { get; init; }
}
[Operation("search.history.remove", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SearchHistoryWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record RemoveSearchHistoryRequest : IOperation<RemoveSearchHistoryResponse>
{
    [Key(0)] public required Guid EntryId { get; init; }
    public void Validate()
    {
        if (EntryId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A history entry identifier is required.");
    }
}
[Operation("search.history.clear", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SearchHistoryWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record ClearSearchHistoryRequest : IOperation<ClearSearchHistoryResponse>;
[MessagePackObject]
public sealed record RemoveSearchHistoryResponse { [Key(0)] public int Removed { get; init; } }
[MessagePackObject]
public sealed record ClearSearchHistoryResponse { [Key(0)] public int Removed { get; init; } }
[Operation("search.history.set_preference", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SearchHistoryWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record SetSearchHistoryPreferenceRequest : IOperation<SetSearchHistoryPreferenceResponse> { [Key(0)] public bool KeepSearchHistory { get; init; } }
[MessagePackObject]
public sealed record SetSearchHistoryPreferenceResponse { [Key(0)] public bool KeepSearchHistory { get; init; } }
