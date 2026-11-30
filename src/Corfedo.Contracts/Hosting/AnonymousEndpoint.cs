namespace Corfedo.Contracts.Hosting;

/// <summary>Endpoint metadata: authentication is not attempted for this endpoint, so no credential a request carries is read.</summary>
public sealed record AnonymousEndpoint
{
    public static readonly AnonymousEndpoint Instance = new();
}
