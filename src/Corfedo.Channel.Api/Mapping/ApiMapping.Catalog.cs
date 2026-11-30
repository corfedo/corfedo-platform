using Repositories = Corfedo.Contracts.Repositories;
using Search = Corfedo.Contracts.Search;

namespace Corfedo.Channel.Api;

internal static partial class ApiMapping
{
    public static Search.LookupScopeNamesRequest ToApplication(LookupScopeNames value) =>
        value is null ? throw ApiNumbers.Invalid() : new()
        {
            Prefix = value.Prefix,
            Target = ToApplication(value.Target),
            Limit = value.Limit,
        };
    public static LookupScopeNames ToPublic(Search.LookupScopeNamesRequest value) =>
        new()
        {
            Prefix = value.Prefix,
            Target = ToPublic(value.Target),
            Limit = value.Limit,
        };
    public static ScopeNameSuggestions ToPublic(Search.LookupScopeNamesResponse value) =>
        new()
        {
            Matches = value.Matches.Select(item => ToPublic(item)).ToArray(),
        };
    public static ScopeNameSuggestion ToPublic(Search.ScopeNameSuggestion value) =>
        value switch
        {
            Search.RepositoryNameSuggestion item => ToPublic(item),
            Search.ContextNameSuggestion item => ToPublic(item),
            Search.OwnerNameSuggestion item => new OwnerNameSuggestion { Name = item.Name, RepositoryCount = item.RepositoryCount },
            _ => throw ApiNumbers.Invalid(),
        };
    public static RepositoryNameSuggestion ToPublic(Search.RepositoryNameSuggestion value) =>
        new()
        {
            Name = value.Name,
            RepositoryId = ApiNumbers.Format(value.RepositoryId),
            Provider = value.Provider,
            ForgeHost = value.ForgeHost,
        };
    public static ContextNameSuggestion ToPublic(Search.ContextNameSuggestion value) =>
        new()
        {
            Name = value.Name,
            ContextId = value.ContextId,
            Owner = ToPublic(value.Owner),
        };
    public static ContextOwner ToPublic(Repositories.SavedContextOwner value) => value switch
    {
        Repositories.SavedContextOwner.Personal => ContextOwner.Personal,
        Repositories.SavedContextOwner.Workspace => ContextOwner.Workspace,
        _ => throw new InvalidOperationException("Unknown context owner."),
    };
    public static Repositories.SavedContextOwner ToApplication(ContextOwner value) => value switch
    {
        ContextOwner.Personal => Repositories.SavedContextOwner.Personal,
        ContextOwner.Workspace => Repositories.SavedContextOwner.Workspace,
        _ => throw ApiNumbers.Invalid(),
    };
    public static SavedContext ToPublic(Repositories.SavedContextSummary value) =>
        new()
        {
            ContextId = value.ContextId,
            Name = value.Name,
            Description = value.Description,
            Owner = ToPublic(value.Owner),
            Revision = ApiNumbers.Format(value.Revision),
            CreatedAt = value.CreatedAt,
            ChangedAt = value.ChangedAt,
            RepositoryCount = value.RepositoryCount,
            InaccessibleCount = value.InaccessibleCount,
            Manageable = value.Manageable,
        };
    public static SavedContextDetail ToPublic(Repositories.GetSavedContextResponse value) =>
        new()
        {
            Context = ToPublic(value.Context),
            Repositories = value.Repositories.Select(item => new ContextRepository
            {
                RepositoryId = ApiNumbers.Format(item.RepositoryId),
                Name = item.Name,
                Provider = item.Provider,
                ForgeHost = item.ForgeHost,
                Status = Enum<ContextRepositoryStatus>(item.Status),
            }).ToArray(),
        };
    private static Search.ScopeNameTarget ToApplication(ScopeNameTarget value) => value switch
    {
        ScopeNameTarget.Repositories => Search.ScopeNameTarget.Repositories,
        ScopeNameTarget.Contexts => Search.ScopeNameTarget.Contexts,
        ScopeNameTarget.All => Search.ScopeNameTarget.All,
        ScopeNameTarget.Owners => Search.ScopeNameTarget.Owners,
        _ => throw ApiNumbers.Invalid(),
    };
    private static ScopeNameTarget ToPublic(Search.ScopeNameTarget value) => value switch
    {
        Search.ScopeNameTarget.Repositories => ScopeNameTarget.Repositories,
        Search.ScopeNameTarget.Contexts => ScopeNameTarget.Contexts,
        Search.ScopeNameTarget.All => ScopeNameTarget.All,
        Search.ScopeNameTarget.Owners => ScopeNameTarget.Owners,
        _ => throw ApiNumbers.Invalid(),
    };
}
