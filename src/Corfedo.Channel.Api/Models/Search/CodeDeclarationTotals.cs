namespace Corfedo.Channel.Api;

// The declarations a symbol search matches in its whole scope, in total, per repository and per language. Incomplete totals are lower
// bounds: a repository was not searched, the deadline or work allowance was reached, or the scope lost a repository during the lookup.
public sealed record CodeDeclarationTotals
{
    public required string Declarations { get; init; }
    // Repositories with a matching declaration, by descending count, then repository ID.
    public IReadOnlyList<CodeDeclarationRepository> Repositories { get; init; } = [];
    // File language labels with a matching declaration, by descending count, then label.
    public IReadOnlyList<CodeDeclarationLanguage> Languages { get; init; } = [];
    public bool Complete { get; init; }
}
public sealed record CodeDeclarationRepository
{
    public required string RepositoryId { get; init; }
    // The canonical name.
    public required string Repository { get; init; }
    public required string Declarations { get; init; }
}
public sealed record CodeDeclarationLanguage
{
    // The language label, as on symbol results.
    public required string Language { get; init; }
    public required string Declarations { get; init; }
}
