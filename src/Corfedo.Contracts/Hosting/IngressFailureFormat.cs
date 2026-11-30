namespace Corfedo.Contracts.Hosting;

/// <summary>
/// The ingress rejection body of requests under <see cref="PathPrefix"/>, registered by the channel that owns those paths. Ingress rejects
/// before a request reaches its channel: host resolution answers <c>not_found</c> and plain HTTP answers <c>https_required</c>.
/// </summary>
public sealed record IngressFailureFormat
{
    public required string PathPrefix { get; init; }
    /// <summary>The response for a rejection code and the request's correlation identifier.</summary>
    public required Func<string, string, IngressRejection> Rejection { get; init; }
}

/// <summary>A complete ingress rejection response.</summary>
public sealed record IngressRejection
{
    public required int Status { get; init; }
    public required string ContentType { get; init; }
    public required ReadOnlyMemory<byte> Body { get; init; }
}
