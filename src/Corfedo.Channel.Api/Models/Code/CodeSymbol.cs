namespace Corfedo.Channel.Api;

// Id and ParentId are file-local and valid only within one response's revision.
public sealed record CodeSymbol
{
    public required uint Id { get; init; }
    public required string Name { get; init; }
    public required CodeSymbolKind Kind { get; init; }
    public required CodeByteRange Bytes { get; init; }
    public required CodeLineRange Lines { get; init; }
    public uint? ParentId { get; init; }
}
