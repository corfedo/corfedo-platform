using Corfedo.Contracts.Configuration;
using System.Net;
using Corfedo.Contracts.Access;

namespace Corfedo.Runtime.Hosting;

public enum HostingMode { SingleTenant, MultiTenant }

/// <summary>
/// Public addressing (<c>Hosting</c>). <see cref="HostingMode.SingleTenant"/> serves the default workspace on
/// <see cref="PublicOrigin"/>. <see cref="HostingMode.MultiTenant"/> serves every workspace on
/// <c>https://{slug}.{BaseDomain}[:Port]</c> and the workspace finder on <see cref="FinderOrigin"/>; the base domain itself is
/// not served. OAuth issuers and resources derive from these origins.
/// </summary>
public sealed class HostingOptions : ISettings
{
    public static string Section => "Hosting";

    public HostingMode Mode { get; set; }
    public Uri? PublicOrigin { get; set; }
    public string? BaseDomain { get; set; }
    /// <summary>The public HTTPS port of workspace hosts; omitted for 443.</summary>
    public int? Port { get; set; }
    public Uri? FinderOrigin { get; set; }
    /// <summary>Names under the base domain with their own DNS records, in addition to <see cref="TenantSlugs.Reserved"/>.</summary>
    public IReadOnlyList<string> ReservedSlugs { get; set; } = [];
    /// <summary>
    /// Reverse proxies allowed to assert the original client address and scheme, as IP addresses or CIDR networks. Proxies preserve
    /// the original <c>Host</c> header; forwarded host headers are never read.
    /// </summary>
    public IReadOnlyList<string> TrustedProxies { get; set; } = [];
    /// <summary>The number of trusted proxy hops in front of the platform, such as a load balancer and an ingress controller.</summary>
    public int ProxyHops { get; set; } = 1;

    public bool IsReserved(string slug) => TenantSlugs.Reserved.Contains(slug) || ReservedSlugs.Contains(slug, StringComparer.Ordinal);

    /// <summary>The origin of a workspace with the given canonical slug or alias.</summary>
    public Uri WorkspaceOrigin(string slug) => Mode == HostingMode.SingleTenant ? PublicOrigin!
        : new($"https://{slug}.{BaseDomain}{(Port is null or 443 ? "" : ":" + Port.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))}/");

    /// <summary>The workspace label of a host name under the base domain, or null.</summary>
    public string? Label(string host)
    {
        if (Mode != HostingMode.MultiTenant || !host.EndsWith("." + BaseDomain, StringComparison.Ordinal))
            return null;
        var label = host[..^(BaseDomain!.Length + 1)];
        return label.Contains('.', StringComparison.Ordinal) ? null : label;
    }

    /// <summary>
    /// Whether the installation serves a host name: the public or finder host, or a workspace label under the base domain that no name
    /// with its own DNS record reserves.
    /// </summary>
    public bool Serves(string host)
    {
        host = host.ToLowerInvariant();
        return Mode == HostingMode.SingleTenant ? host == PublicOrigin!.IdnHost
            : host == FinderOrigin!.IdnHost || (Label(host) is { } label && !IsReserved(label));
    }

    public void Validate()
    {
        if (TrustedProxies.Count > 32 || TrustedProxies.Any(x => x is null || x.Length > 64 || (!IPAddress.TryParse(x, out _) && !IPNetwork.TryParse(x, out _))))
            throw new InvalidOperationException("Hosting:TrustedProxies requires at most 32 IP addresses or CIDR networks.");
        if (ProxyHops is < 1 or > 5)
            throw new InvalidOperationException("Hosting:ProxyHops must be between 1 and 5.");
        if (ReservedSlugs.Count > 1000 || ReservedSlugs.Any(x => !TenantSlugs.IsWellFormed(x)))
            throw new InvalidOperationException("Hosting:ReservedSlugs must be well-formed slugs.");
        if (Mode == HostingMode.SingleTenant)
        {
            RequireOrigin(PublicOrigin, "PublicOrigin");
            if (BaseDomain is not null || Port is not null || FinderOrigin is not null)
                throw new InvalidOperationException("A single-tenant installation takes only Hosting:PublicOrigin.");
            return;
        }

        if (Mode != HostingMode.MultiTenant)
            throw new InvalidOperationException("Hosting:Mode must be SingleTenant or MultiTenant.");
        if (PublicOrigin is not null)
            throw new InvalidOperationException("A multi-tenant installation derives workspace origins from Hosting:BaseDomain.");
        if (BaseDomain is not { Length: > 0 and <= 200 } || BaseDomain != BaseDomain.ToLowerInvariant()
            || Uri.CheckHostName(BaseDomain) != UriHostNameType.Dns || !BaseDomain.Contains('.', StringComparison.Ordinal))
            throw new InvalidOperationException("Hosting:BaseDomain must be a lowercase DNS name with at least two labels.");
        if (Port is < 1 or > 65535)
            throw new InvalidOperationException("Hosting:Port must be a valid TCP port.");
        RequireOrigin(FinderOrigin, "FinderOrigin");
        // The finder must not shadow a workspace host: under the base domain it is the domain itself or a reserved label.
        var finder = FinderOrigin!.IdnHost;
        if (finder != BaseDomain && Label(finder) is { } label && !IsReserved(label))
            throw new InvalidOperationException($"The finder host label '{label}' must be a reserved slug.");
        if (finder != BaseDomain && finder.EndsWith("." + BaseDomain, StringComparison.Ordinal) && Label(finder) is null)
            throw new InvalidOperationException("The finder host must be the base domain or one label below it.");
    }

    private static void RequireOrigin(Uri? origin, string name)
    {
        if (origin is not { IsAbsoluteUri: true, Scheme: "https", AbsolutePath: "/", UserInfo.Length: 0, Query.Length: 0, Fragment.Length: 0 }
            || origin.HostNameType != UriHostNameType.Dns || origin.IdnHost != origin.Host.ToLowerInvariant())
            throw new InvalidOperationException($"Hosting:{name} must be an HTTPS origin with a lowercase DNS host and no path, credentials, query or fragment.");
    }
}
