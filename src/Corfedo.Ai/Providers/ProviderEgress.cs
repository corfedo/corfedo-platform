using Corfedo.Contracts.Configuration;
using System.Net;
using Corfedo.Contracts.Execution;
using Corfedo.Ai.Providers.Catalog;
using Corfedo.Data.Entities.Ai;
using Corfedo.Runtime.Security;

namespace Corfedo.Ai.Providers;

/// <summary>Which provider endpoints a deployment may call.</summary>
public enum ProviderEgressMode
{
    /// <summary>HTTPS to host names whose every resolved address is public.</summary>
    Strict,
    /// <summary>HTTPS to any address, including loopback and private networks.</summary>
    AllowPrivateNetwork,
    /// <summary>HTTP or HTTPS to any address; for local stacks, mocks and tests.</summary>
    Insecure
}

/// <summary>The identity services whose token endpoints issue access tokens for cloud credentials.</summary>
public enum ProviderIdentityService { Entra, Google }

/// <summary>
/// The deployment's provider egress setting (<c>Ai:ProviderEgress</c>), never a tenant setting: the mode, endpoints that replace the
/// fixed or settings-derived endpoints of services, including a separate model-list endpoint, and identity endpoints that replace the
/// token endpoints' base URL (a mock or a gateway). Overrides obey the mode. Certificates are validated in every mode.
/// </summary>
public sealed class ProviderEgress : ISettings
{
    public static string Section => "Ai:ProviderEgress";

    public ProviderEgressMode Mode { get; set; } = ProviderEgressMode.Strict;
    public Dictionary<AiProviderKind, string> Endpoints { get; set; } = [];
    public Dictionary<ProviderIdentityService, string> IdentityEndpoints { get; set; } = [];

    public void Validate()
    {
        if (!Enum.IsDefined(Mode)) throw new InvalidOperationException("Ai:ProviderEgress:Mode is Strict, AllowPrivateNetwork or Insecure.");
        foreach (var (kind, endpoint) in Endpoints)
        {
            if (!Enum.IsDefined(kind) || ProviderServices.Of(kind).ServiceEndpoint is null)
                throw new InvalidOperationException("Ai:ProviderEgress:Endpoints names provider kinds whose endpoint is not entered in their settings.");
            RequireOverride($"Endpoints:{kind}", endpoint);
        }
        foreach (var (service, endpoint) in IdentityEndpoints)
        {
            if (!Enum.IsDefined(service)) throw new InvalidOperationException("Ai:ProviderEgress:IdentityEndpoints names Entra or Google.");
            RequireOverride($"IdentityEndpoints:{service}", endpoint);
        }
    }

    private void RequireOverride(string key, string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 || uri.Query.Length != 0
            || uri.Fragment.Length != 0 || Rejection(uri) is not null)
            throw new InvalidOperationException($"Ai:ProviderEgress:{key} is not an endpoint the egress mode {Mode} allows.");
    }

    /// <summary>The configured endpoint replacing a provider kind's service endpoints, if any.</summary>
    public string? Endpoint(AiProviderKind kind) => Endpoints.GetValueOrDefault(kind);

    /// <summary>The configured base URL replacing an identity service's token endpoints, if any.</summary>
    public string? IdentityEndpoint(ProviderIdentityService service) => IdentityEndpoints.GetValueOrDefault(service);

    /// <summary>Rejects a base URL the mode does not allow when a connection is saved.</summary>
    public void RequireAllowed(Uri endpoint)
    {
        if (Rejection(endpoint) is { } reason) throw new OperationFailure(FailureCode.InvalidArgument, reason);
    }

    /// <summary>Why the mode does not allow calling this URL before its host is resolved, or null when it may be called.</summary>
    public string? Rejection(Uri endpoint) => Mode switch
    {
        ProviderEgressMode.Insecure => endpoint.Scheme is "http" or "https" ? null : "Provider endpoints use HTTP or HTTPS.",
        _ when endpoint.Scheme != Uri.UriSchemeHttps => "This deployment calls providers over HTTPS only.",
        ProviderEgressMode.Strict when endpoint.HostNameType is not UriHostNameType.Dns => "This deployment calls providers by host name only.",
        _ => null
    };

    /// <summary>Whether the mode allows connecting to a resolved address.</summary>
    public bool Allows(IPAddress address) => Mode != ProviderEgressMode.Strict || PublicAddresses.IsPublic(address);
}
