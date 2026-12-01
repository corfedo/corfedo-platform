using App = Corfedo.Contracts.Search;

namespace Corfedo.Channel.Api;

internal static partial class ApiMapping
{
    public static App.SearchScope ToApplication(SearchScope value) =>
        value is null ? throw ApiNumbers.Invalid() : new()
        {
            Repositories = value.Repositories is { } repositoriesValues ? repositoriesValues.Select(item => ToApplication(item)).ToArray() : null,
            ContextIds = value.ContextIds is { } contextIdsValues ? contextIdsValues : null,
            ExcludedRepositories = value.ExcludedRepositories.Select(item => ToApplication(item)).ToArray(),
            Directory = value.Directory is { } directoryValue ? ToApplication(directoryValue) : null,
        };
    public static SearchScope ToPublic(App.SearchScope value) =>
        new()
        {
            Repositories = value.Repositories is { } repositoriesValues ? repositoriesValues.Select(item => ToPublic(item)).ToArray() : null,
            ContextIds = value.ContextIds is { } contextIdsValues ? contextIdsValues : null,
            ExcludedRepositories = value.ExcludedRepositories.Select(item => ToPublic(item)).ToArray(),
            Directory = value.Directory is { } directoryValue ? ToPublic(directoryValue) : null,
        };
    public static App.RepositoryDirectoryScope ToApplication(RepositoryDirectoryScope value) =>
        value is null ? throw ApiNumbers.Invalid() : new()
        {
            RepositoryId = ApiNumbers.Int64(value.RepositoryId),
            Prefix = value.Prefix,
        };
    public static RepositoryDirectoryScope ToPublic(App.RepositoryDirectoryScope value) =>
        new()
        {
            RepositoryId = ApiNumbers.Format(value.RepositoryId),
            Prefix = value.Prefix,
        };
    public static ResolvedSearchScope ToPublic(App.ResolvedSearchScope value) =>
        new()
        {
            IncludedCount = value.IncludedCount,
            ExcludedCount = value.ExcludedCount,
            Ignored = value.Ignored.Select(item => ToPublic(item)).ToArray(),
            Exclusions = value.Exclusions.Select(item => new ScopeExclusion
            {
                Qualifier = item.Qualifier,
                Value = item.Value,
                Negated = item.Negated,
                Reason = ToPublic(item.Reason),
                Repositories = item.Repositories,
            }).ToArray(),
            Contexts = value.Contexts.Select(item => new ResolvedScopeContext { ContextId = item.ContextId, Name = item.Name, Owner = ToPublic(item.Owner) }).ToArray(),
            ExclusionTotals = value.ExclusionTotals.Select(item => new ScopeExclusionTotal { Qualifier = item.Qualifier, Reason = ToPublic(item.Reason), Repositories = item.Repositories }).ToArray(),
        };
    public static IgnoredScopeEntry ToPublic(App.IgnoredScopeEntry value) =>
        value switch
        {
            App.IgnoredRepositorySelection item => ToPublic(item),
            App.IgnoredContextSelection item => ToPublic(item),
            App.IgnoredOrganizationSelection item => ToPublic(item),
            _ => throw ApiNumbers.Invalid(),
        };
    public static IgnoredRepositorySelection ToPublic(App.IgnoredRepositorySelection value) =>
        new()
        {
            Selector = ToPublic(value.Selector),
            Excluded = value.Excluded,
        };
    public static IgnoredContextSelection ToPublic(App.IgnoredContextSelection value) =>
        new()
        {
            ContextId = value.ContextId,
            Name = value.Name,
            Excluded = value.Excluded,
        };
    public static IgnoredOrganizationSelection ToPublic(App.IgnoredOrganizationSelection value) =>
        new()
        {
            Namespace = value.Namespace,
            Excluded = value.Excluded,
        };
    public static App.RepositorySelector ToApplication(RepositorySelector value) =>
        value is null ? throw ApiNumbers.Invalid() : value switch
        {
            RepositoryIdSelector item => ToApplication(item),
            RepositoryNameSelector item => ToApplication(item),
            RepositoryGlobSelector item => ToApplication(item),
            _ => throw ApiNumbers.Invalid(),
        };
    public static RepositorySelector ToPublic(App.RepositorySelector value) =>
        value switch
        {
            App.RepositoryIdSelector item => ToPublic(item),
            App.RepositoryNameSelector item => ToPublic(item),
            App.RepositoryGlobSelector item => ToPublic(item),
            App.RepositoryRegexSelector item => new RepositoryRegexSelector { Pattern = item.Pattern },
            _ => throw ApiNumbers.Invalid(),
        };
    public static App.RepositoryIdSelector ToApplication(RepositoryIdSelector value) =>
        value is null ? throw ApiNumbers.Invalid() : new()
        {
            RepositoryId = ApiNumbers.Int64(value.RepositoryId),
        };
    public static RepositoryIdSelector ToPublic(App.RepositoryIdSelector value) =>
        new()
        {
            RepositoryId = ApiNumbers.Format(value.RepositoryId),
        };
    public static App.RepositoryNameSelector ToApplication(RepositoryNameSelector value) =>
        value is null ? throw ApiNumbers.Invalid() : new()
        {
            Provider = value.Provider,
            ForgeOrigin = value.ForgeOrigin,
            Name = value.Name,
        };
    public static RepositoryNameSelector ToPublic(App.RepositoryNameSelector value) =>
        new()
        {
            Provider = value.Provider,
            ForgeOrigin = value.ForgeOrigin,
            Name = value.Name,
        };
    public static App.RepositoryGlobSelector ToApplication(RepositoryGlobSelector value) =>
        value is null ? throw ApiNumbers.Invalid() : new()
        {
            Pattern = value.Pattern,
            Provider = value.Provider,
            ForgeOrigin = value.ForgeOrigin,
        };
    public static RepositoryGlobSelector ToPublic(App.RepositoryGlobSelector value) =>
        new()
        {
            Pattern = value.Pattern,
            Provider = value.Provider,
            ForgeOrigin = value.ForgeOrigin,
        };
    private static ScopeExclusionReason ToPublic(App.ScopeExclusionReason value) => value switch
    {
        App.ScopeExclusionReason.NotAnalysed => ScopeExclusionReason.NotAnalysed,
        App.ScopeExclusionReason.Uncertain => ScopeExclusionReason.Uncertain,
        App.ScopeExclusionReason.NoAccess => ScopeExclusionReason.NoAccess,
        _ => throw ApiNumbers.Invalid(),
    };
}
