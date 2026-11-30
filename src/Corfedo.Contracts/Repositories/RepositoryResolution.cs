using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using MessagePack;

namespace Corfedo.Contracts.Repositories;

// Resolves repositories and saved contexts as a caller names them to their identities among those it has metadata and the requested read
// permission on now: code read unless Permission names dependencies or security read. Every selector of Selection must match at least one
// repository and every selector of Addresses exactly one; an unmatched selector is RepositoryNotFound and an ambiguous name
// AmbiguousRepository, both with candidate names. The result grants nothing: an operation given the identities checks access again.
[Operation("catalog.repositories.resolve", PlatformRole.Gateway)]
[Expose(PlatformRole.Api, PlatformRole.Mcp, PlatformRole.AiExecutor, PlatformRole.AiScripts)]
[RequiresRepositories(RepositoryPermissions.MetadataRead)]
[ReadAdmitted]
[MessagePackObject]
public sealed record ResolveRepositoriesRequest : IOperation<ResolveRepositoriesResponse>
{
    public const int MaximumSelection = ResourceKindSelection.MaximumResources, MaximumContexts = 100, MaximumAddresses = 32;

    // Identifier, name and glob selectors; a glob may match several repositories.
    [Key(0)] public IReadOnlyList<RepositorySelector> Selection { get; init; } = [];
    [Key(1)] public IReadOnlyList<SavedContextSelector> Contexts { get; init; } = [];
    // Identifier and name selectors, resolved in order.
    [Key(2)] public IReadOnlyList<RepositorySelector> Addresses { get; init; } = [];
    // CodeRead, DependenciesRead or SecurityRead.
    [Key(3)] public RepositoryPermissions Permission { get; init; } = RepositoryPermissions.CodeRead;

    public void Validate()
    {
        if (Permission is not (RepositoryPermissions.CodeRead or RepositoryPermissions.DependenciesRead or RepositoryPermissions.SecurityRead))
            throw new OperationFailure(FailureCode.InvalidArgument, "Resolve repositories by code, dependencies or security read permission.");
        if (Selection is null || Contexts is null || Addresses is null || Selection.Count > MaximumSelection || Contexts.Count > MaximumContexts
            || Addresses.Count > MaximumAddresses || Selection.Any(x => x is null || x is RepositoryRegexSelector)
            || Contexts.Any(x => x is null || (x.ContextId is null) == (x.Name is null) || x.ContextId == Guid.Empty)
            || Addresses.Any(x => x is not (RepositoryIdSelector or RepositoryNameSelector)))
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"Resolve at most {MaximumSelection} identifier, name or glob selectors, {MaximumContexts} saved contexts by identifier or name, and "
                + $"{MaximumAddresses} repositories by identifier or name.");
    }
}

// A saved context by exactly one of its identifier or its name.
[MessagePackObject]
public sealed record SavedContextSelector
{
    [Key(0)] public Guid? ContextId { get; init; }
    [Key(1)] public string? Name { get; init; }
}

[MessagePackObject]
public sealed record ResolveRepositoriesResponse
{
    // The repositories Selection matched, in identifier order.
    [Key(0)] public IReadOnlyList<ResolvedRepository> Selection { get; init; } = [];
    // The contexts in request order, without repeats.
    [Key(1)] public IReadOnlyList<Guid> ContextIds { get; init; } = [];
    // One repository per address, in request order.
    [Key(2)] public IReadOnlyList<ResolvedRepository> Addresses { get; init; } = [];
}

[MessagePackObject]
public sealed record ResolvedRepository
{
    [Key(0)] public required long RepositoryId { get; init; }
    // The canonical name.
    [Key(1)] public required string Name { get; init; }
}

// Finds the repository a name in a page address means among those the caller has metadata read on: a canonical name or its trailing whole
// segments, such as owner/name. An exact canonical name wins; otherwise the name must end exactly one canonical name. An ambiguous name
// returns its candidates; a name that matches nothing is RepositoryNotFound.
[Operation("catalog.repositories.find", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepositories(RepositoryPermissions.MetadataRead)]
[ReadAdmitted]
[MessagePackObject]
public sealed record FindRepositoryRequest : IOperation<FindRepositoryResponse>
{
    public const int MaximumNameLength = 1024;

    [Key(0)] public required string Name { get; init; }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > MaximumNameLength || Name.Any(char.IsControl))
            throw new OperationFailure(FailureCode.InvalidArgument, $"A repository name requires 1–{MaximumNameLength} characters without control characters.");
    }
}

[MessagePackObject]
public sealed record FindRepositoryResponse
{
    // The repository the name means; absent when the name is ambiguous.
    [Key(0)] public ResolvedRepository? Repository { get; init; }
    // The repositories an ambiguous name matches, at most ten in name order. Canonical names can repeat: the catalogue identifies a
    // repository by its forge ID, so a repository recreated under the same name is a second one.
    [Key(1)] public IReadOnlyList<ResolvedRepository> Candidates { get; init; } = [];
}
