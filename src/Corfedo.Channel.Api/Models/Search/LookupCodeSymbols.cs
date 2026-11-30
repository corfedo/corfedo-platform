namespace Corfedo.Channel.Api;

public sealed record LookupCodeSymbols
{
    public required string Name { get; init; }
    public SymbolNameMatch Match { get; init; }
    public bool CaseSensitive { get; init; } = true;
    public CodeDeclarationKind? Kind { get; init; }
    public SearchScope? Scope { get; init; }
    public CodeSearchOptions Options { get; init; } = new();
}
