namespace Corfedo.Channel.Mcp;

public sealed record McpFailure
{
    public required string Code { get; init; }
    public required string Message { get; init; }
    public required string CorrelationId { get; init; }
    public int? RetryAfterSeconds { get; init; }
    // Authorized canonical names the caller may mean, at most 10: matches of an ambiguous_repository name, or similar names of a
    // repository_not_found name.
    public IReadOnlyList<string>? Candidates { get; init; }
    // The short serving revision of a stale_revision failure.
    public string? CurrentRevision { get; init; }
}
