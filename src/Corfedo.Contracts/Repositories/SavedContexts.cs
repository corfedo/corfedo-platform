using System.Text.Json.Serialization;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Repositories;

// Who a saved context belongs to: the calling member, or the workspace, whose contexts every member can use.
public enum SavedContextOwner { Personal, Workspace }

public static class SavedContextRules
{
    public const int MaximumNameLength = 200;
    public const int MaximumDescriptionLength = 500;
    public const int MaximumRepositories = 1000;
    public const int MaximumPersonal = 100;
    public const int MaximumWorkspace = 100;
    // context:global in search text selects every repository, as in Sourcegraph, so no saved context takes the name in any letter case.
    public const string Global = "global";

    public static void Name(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaximumNameLength || name != name.Trim() || name.Any(char.IsControl))
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"A context name has 1–{MaximumNameLength} characters without surrounding spaces or control characters.");
        if (name.Equals(Global, StringComparison.OrdinalIgnoreCase))
            throw new OperationFailure(FailureCode.InvalidArgument, "\"global\" is reserved: context:global searches every repository. Choose another name.");
    }

    public static void Description(string? description)
    {
        if (description is not null && (description.Length is 0 or > MaximumDescriptionLength || description != description.Trim()))
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"A context description has 1–{MaximumDescriptionLength} characters without surrounding spaces, or is omitted.");
    }

    public static void Context(Guid contextId)
    {
        if (contextId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A context is required.");
    }

    public static void Revision(long revision)
    {
        if (revision < 1)
            throw new OperationFailure(FailureCode.InvalidArgument, "A positive context revision is required.");
    }

    public static void Repositories(IReadOnlyList<long> ids, string field)
    {
        if (ids is null || ids.Count > MaximumRepositories || ids.Any(x => x <= 0) || ids.Distinct().Count() != ids.Count)
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"{field} names at most {MaximumRepositories} distinct repositories, each by a positive identifier.");
    }
}

/// <summary>The caller's personal contexts, then the workspace contexts, each ordered by name.</summary>
[Operation("catalog.contexts.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web, PlatformRole.Api)]
[RequiresTenant(TenantPermissions.SavedContextsRead)]
[MessagePackObject]
public sealed record ListSavedContextsRequest : IOperation<ListSavedContextsResponse>;

[MessagePackObject]
public sealed record ListSavedContextsResponse { [Key(0)] public IReadOnlyList<SavedContextSummary> Contexts { get; init; } = []; }

/// <summary>
/// A usable context. Counts cover repositories the caller can read; <see cref="InaccessibleCount"/> counts the other members and is given
/// only to a caller who may manage the context.
/// </summary>
[MessagePackObject]
public sealed record SavedContextSummary
{
    [Key(0)] public required Guid ContextId { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public string? Description { get; init; }
    [Key(3)] public required SavedContextOwner Owner { get; init; }
    [Key(4)] public required long Revision { get; init; }
    [Key(5)] public required DateTimeOffset CreatedAt { get; init; }
    [Key(6)] public required DateTimeOffset ChangedAt { get; init; }
    [Key(7)] public required int RepositoryCount { get; init; }
    [Key(8)] public int? InaccessibleCount { get; init; }
    [Key(9)] public required bool Manageable { get; init; }
}

/// <summary>One usable context with its repositories the caller can read, ordered by name.</summary>
[Operation("catalog.contexts.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web, PlatformRole.Api)]
[RequiresTenant(TenantPermissions.SavedContextsRead)]
[MessagePackObject]
public sealed record GetSavedContextRequest : IOperation<GetSavedContextResponse>
{
    [Key(0)] public required Guid ContextId { get; init; }
    public void Validate() => SavedContextRules.Context(ContextId);
}

[MessagePackObject]
public sealed record GetSavedContextResponse
{
    [Key(0)] public required SavedContextSummary Context { get; init; }
    [Key(1)] public IReadOnlyList<SavedContextRepositoryEntry> Repositories { get; init; } = [];
}

[MessagePackObject]
public sealed record SavedContextRepositoryEntry
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public required string Provider { get; init; }
    [Key(3)] public required string ForgeHost { get; init; }
    [Key(4)] public required RepositoryStatus Status { get; init; }
}

/// <summary>
/// Creates a context of the caller (<c>SavedContextsWrite</c>) or of the workspace (<c>WorkspaceContextsWrite</c>). Every repository must be
/// active and readable by the caller. A member holds at most 100 personal contexts and a workspace at most 100 workspace contexts.
/// </summary>
[Operation("catalog.contexts.create", PlatformRole.Gateway)]
[Expose(PlatformRole.Web, PlatformRole.Api)]
[RequiresTenant(TenantPermissions.SavedContextsRead)]
[MessagePackObject]
public sealed record CreateSavedContextRequest : IOperation<CreateSavedContextResponse>
{
    [Key(0)] public required string Name { get; init; }
    [Key(1)] public string? Description { get; init; }
    [Key(2)] public SavedContextOwner Owner { get; init; }
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [Key(3)] public IReadOnlyList<long> RepositoryIds { get; init; } = [];
    public void Validate()
    {
        SavedContextRules.Name(Name);
        SavedContextRules.Description(Description);
        if (!Enum.IsDefined(Owner))
            throw new OperationFailure(FailureCode.InvalidArgument, "A context belongs to the caller or the workspace.");
        SavedContextRules.Repositories(RepositoryIds, "A context");
    }
}

[MessagePackObject]
public sealed record CreateSavedContextResponse { [Key(0)] public required SavedContextSummary Context { get; init; } }

/// <summary>
/// Changes a context at its current revision, with the permission that creates contexts of its owner. Added repositories must be active and
/// readable by the caller; removed ones need not be. <see cref="RemoveInaccessible"/> removes every member the caller cannot read.
/// </summary>
[Operation("catalog.contexts.change", PlatformRole.Gateway)]
[Expose(PlatformRole.Web, PlatformRole.Api)]
[RequiresTenant(TenantPermissions.SavedContextsRead)]
[MessagePackObject]
public sealed record ChangeSavedContextRequest : IOperation<ChangeSavedContextResponse>
{
    [Key(0)] public required Guid ContextId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    [Key(2)] public string? Name { get; init; }
    // Null keeps the description; an empty string removes it.
    [Key(3)] public string? Description { get; init; }
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [Key(4)] public IReadOnlyList<long> Add { get; init; } = [];
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [Key(5)] public IReadOnlyList<long> Remove { get; init; } = [];
    [Key(6)] public bool RemoveInaccessible { get; init; }
    public void Validate()
    {
        SavedContextRules.Context(ContextId);
        SavedContextRules.Revision(Revision);
        if (Name is not null) SavedContextRules.Name(Name);
        if (Description is { Length: > 0 }) SavedContextRules.Description(Description);
        SavedContextRules.Repositories(Add, "A change");
        SavedContextRules.Repositories(Remove, "A change");
        if (Add.Intersect(Remove).Any())
            throw new OperationFailure(FailureCode.InvalidArgument, "A repository is either added or removed.");
    }
}

[MessagePackObject]
public sealed record ChangeSavedContextResponse { [Key(0)] public required SavedContextSummary Context { get; init; } }

/// <summary>Deletes a context at its current revision, with the permission that creates contexts of its owner.</summary>
[Operation("catalog.contexts.delete", PlatformRole.Gateway)]
[Expose(PlatformRole.Web, PlatformRole.Api)]
[RequiresTenant(TenantPermissions.SavedContextsRead)]
[MessagePackObject]
public sealed record DeleteSavedContextRequest : IOperation<DeleteSavedContextResponse>
{
    [Key(0)] public required Guid ContextId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    public void Validate()
    {
        SavedContextRules.Context(ContextId);
        SavedContextRules.Revision(Revision);
    }
}

[MessagePackObject]
public sealed record DeleteSavedContextResponse { [Key(0)] public required Guid ContextId { get; init; } }
