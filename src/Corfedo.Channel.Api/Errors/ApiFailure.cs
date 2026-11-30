namespace Corfedo.Channel.Api;

public sealed record ApiFailure
{
    public required string Code { get; init; }
    public required string Message { get; init; }
    public required string CorrelationId { get; init; }
    public int? RetryAfterSeconds { get; init; }
    // Authorized canonical names the caller may mean, at most 10: matches of an ambiguous_repository name, or similar names of a
    // repository_not_found name.
    public IReadOnlyList<string>? Candidates { get; init; }
    // The scope a missing_scope failure requires.
    public string? Scope { get; init; }
    // The spending limit a limit_exceeded failure reached.
    public ApiSpendingLimit? Limit { get; init; }
}

public enum ApiSpendingLimitScope { Actor, Tenant }

// A monthly AI spending limit, of the caller or the workspace, and when the month's spend resets.
public sealed record ApiSpendingLimit
{
    public required ApiSpendingLimitScope Scope { get; init; }
    public required DateTimeOffset ResetsAt { get; init; }
}
