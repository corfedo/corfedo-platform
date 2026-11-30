using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Search;

// Uses of one identifier: files in which the engine's parser finds the name as an identifier in code, outside comments and strings and
// other than the name of a declaration, in repository and file order. Files in languages the engine does not parse have no uses. With
// the declarations of the name, so a caller sees when several repositories declare their own symbol of that name.
[Operation("search.usages.find", PlatformRole.Gateway)]
[Expose(PlatformRole.Mcp, PlatformRole.AiExecutor, PlatformRole.AiScripts)]
[RequiresRepositories(RepositoryPermissions.CodeRead)]
[ReadAdmitted]
[MessagePackObject]
public sealed record FindCodeUsagesRequest : IOperation<FindCodeUsagesResponse>
{
    // Case-sensitive; letters, digits, _ and $, not starting with a digit; at most 256 bytes.
    [Key(0)] public required string Name { get; init; }
    [Key(1)] public SearchScope? Scope { get; init; }
    // Scope qualifiers in the search syntax and nothing else, such as depends_on:npm/lodash or affected_by:GHSA-xxxx-xxxx-xxxx.
    [Key(2)] public string? ScopeQuery { get; init; }
    // A language name or alias, as lang: takes it.
    [Key(3)] public string? Language { get; init; }
    // A path regular expression, matched case-sensitively; at most 256 bytes.
    [Key(4)] public string? PathRegex { get; init; }
    // Page, snippet, range and file bounds and the execution budget, which the declaration lookup shares; result types and symbol
    // snippets are not available.
    [Key(5)] public CodeSearchOptions Options { get; init; } = new();
    [Key(6)] public string? Continuation { get; init; }
}

[MessagePackObject]
public sealed record FindCodeUsagesResponse
{
    // File results with the uses as ranges and excerpts, without a count. A partial page continues only when a group stopped at a
    // full page.
    [Key(0)] public required CodeSearchPage Page { get; init; }
    // First page only: the most relevant declarations of the name in the scope, at most MaximumDeclarations.
    [Key(1)] public IReadOnlyList<CodeSymbolMatch> Declarations { get; init; } = [];
    // First page only: the repositories that declare the name, from the first DeclarationLookupLimit declarations; a lower bound
    // unless DeclaringRepositoriesExact.
    [Key(2)] public int? DeclaringRepositories { get; init; }
    [Key(3)] public bool DeclaringRepositoriesExact { get; init; }
    // The repositories of the page's results that declare the name.
    [Key(4)] public IReadOnlyList<long> DeclaringPageRepositories { get; init; } = [];
    // False when the lookup behind DeclaringPageRepositories was partial or found more declarations than it reads, so other
    // repositories of the page may declare the name too.
    [Key(5)] public bool DeclaringPageRepositoriesExact { get; init; }

    public const int MaximumDeclarations = 10, DeclarationLookupLimit = 100;
}
