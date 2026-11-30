namespace Corfedo.Contracts.Execution;

/// <summary>
/// The direct HTTP request that starts a chain: its server-assigned correlation, user agent and trusted network address. Invocation
/// provenance and audit entries of the request record these values.
/// </summary>
public sealed record RequestOrigin
{
    public const int UserAgentLimit = 512;
    public required Guid CorrelationId { get; init; }
    public string? UserAgent { get; init; }
    public System.Net.IPAddress? NetworkAddress { get; init; }
}
