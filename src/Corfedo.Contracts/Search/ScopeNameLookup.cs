using Corfedo.Contracts.Authorization;
using System.Text.Json.Serialization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Repositories;
using MessagePack;

namespace Corfedo.Contracts.Search;

// All covers repositories and saved contexts; owners are looked up on their own.
public enum ScopeNameTarget { Repositories, Contexts, All, Owners }
[Operation("catalog.scope_names.lookup", PlatformRole.Gateway)]
[Expose(PlatformRole.Web, PlatformRole.Api)]
[RequiresRepositories(RepositoryPermissions.MetadataRead)]
[ReadAdmitted]
[MessagePackObject]
public sealed record LookupScopeNamesRequest : IOperation<LookupScopeNamesResponse>
{
    [Key(0)] public string Prefix { get; init; } = "";
    [Key(1)] public ScopeNameTarget Target { get; init; }
    [Key(2)] public int Limit { get; init; } = 20;
    public void Validate()
    {
        if (Prefix is null || Prefix.Length > 256 || Prefix.Any(char.IsControl) || Limit is < 1 or > 50 || !Enum.IsDefined(Target))
            throw new OperationFailure(FailureCode.InvalidArgument, "Scope lookup requires a prefix of at most 256 characters and a limit of 1–50.");
    }
}
[MessagePackObject]
public sealed record LookupScopeNamesResponse { [Key(0)] public IReadOnlyList<ScopeNameSuggestion> Matches { get; init; } = []; }

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(RepositoryNameSuggestion), "repository")]
[JsonDerivedType(typeof(ContextNameSuggestion), "context")]
[JsonDerivedType(typeof(OwnerNameSuggestion), "owner")]
[Union(0, typeof(RepositoryNameSuggestion))]
[Union(1, typeof(ContextNameSuggestion))]
[Union(2, typeof(OwnerNameSuggestion))]
public abstract record ScopeNameSuggestion { [Key(0)] public required string Name { get; init; } }
[MessagePackObject]
public sealed record RepositoryNameSuggestion : ScopeNameSuggestion
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [Key(1)] public required long RepositoryId { get; init; }
    [Key(2)] public required string Provider { get; init; }
    [Key(3)] public required string ForgeHost { get; init; }
}
// The context a name resolves to for the caller: its personal context of that name, else the workspace context.
[MessagePackObject]
public sealed record ContextNameSuggestion : ScopeNameSuggestion
{
    [Key(1)] public required Guid ContextId { get; init; }
    [Key(2)] public required SavedContextOwner Owner { get; init; }
}
// A repository namespace, which org: matches as a whole and case-insensitively, with the number of authorized repositories in it.
[MessagePackObject]
public sealed record OwnerNameSuggestion : ScopeNameSuggestion
{
    [Key(1)] public required int RepositoryCount { get; init; }
}
