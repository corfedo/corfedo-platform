using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Hosting;
using Corfedo.Contracts.Identity;
using Corfedo.Runtime.Changes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Corfedo.Runtime.Hosting;

/// <summary>
/// Public request addressing for every role that accepts public requests. The <c>Host</c> header selects a workspace, an alias
/// or the finder; any other host receives 404. Only configured proxies may assert the original client address and scheme, and
/// they must overwrite client-supplied forwarding headers.
/// </summary>
public static class PublicHosting
{
    // Credential and protocol surfaces stay served on alias hosts so credentials issued under them keep working; a directory's SCIM URL is
    // configured in its identity provider, so it keeps working after the workspace's slug changes.
    private static readonly string[] CredentialPaths = ["/api", "/mcp", .. IssuerPaths.Protocol, "/.well-known", "/scim"];
    // Provider request URLs are configured in the provider, so they keep working on alias hosts and are also served on the finder host.
    private const string ProviderPath = "/webhooks";
    // Neither pages nor workspace content: a finder host never serves them, an alias host never redirects them.
    private static readonly string[] WorkspacePaths = [.. CredentialPaths, "/web-api", IssuerPaths.Prefix];
    // The one Web API route of the finder host.
    private const string FinderPath = "/web-api/finder";
    // Installation setup starts on the base host: the finder host, or the single-tenant host before setup has created its workspace.
    private const string SetupPath = "/web-api/setup";
    private const string CorrelationHeader = "X-Correlation-ID";
    // The request item that marks a request a trusted proxy forwarded.
    private static readonly object TrustedForwarding = new();

    /// <summary>
    /// Registers the host snapshot as a change-feed subscriber over the registered <see cref="HostingOptions"/>. The caller composes the
    /// change-feed listener.
    /// </summary>
    internal static IServiceCollection AddWorkspaceHosts(this IServiceCollection services)
    {
        if (services.Any(x => x.ServiceType == typeof(WorkspaceHosts))) return services;
        services.AddSingleton<WorkspaceHosts>();
        services.AddSingleton<IWorkspaceOrigins>(provider => provider.GetRequiredService<WorkspaceHosts>());
        services.AddSingleton<IChangeFeedSubscriber>(provider => provider.GetRequiredService<WorkspaceHosts>());
        services.AddHostedService(provider => provider.GetRequiredService<WorkspaceHosts>());
        services.AddOptions<ForwardedHeadersOptions>().Configure<HostingOptions>((forwarded, options) =>
        {
            forwarded.ForwardedHeaders = options.TrustedProxies.Count == 0 ? ForwardedHeaders.None
                : ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            forwarded.ForwardLimit = options.ProxyHops;
            forwarded.KnownIPNetworks.Clear();
            forwarded.KnownProxies.Clear();
            foreach (var proxy in options.TrustedProxies)
                if (System.Net.IPAddress.TryParse(proxy, out var address))
                    forwarded.KnownProxies.Add(address);
                else forwarded.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(proxy));
        });
        return services;
    }

    /// <summary>
    /// Applies trusted forwarding, request correlation and host resolution once, before authentication. Health probes and internal gRPC
    /// calls are not addressed by host. Every public request receives a server-generated correlation, returned as <c>X-Correlation-ID</c>, and
    /// its <see cref="RequestOrigin"/> as a request feature. A request that a trusted proxy forwarded is marked as such
    /// (<see cref="ForwardedByTrustedProxy(HttpContext)"/>).
    /// </summary>
    internal static IApplicationBuilder UseWorkspaceHosts(this IApplicationBuilder app, Func<HttpContext, string, int, Task>? failure = null)
    {
        var forwarding = app.ApplicationServices.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
        // Forwarding replaces the connection address and consumes the headers, so the request is classified before it applies.
        app.Use((context, next) =>
        {
            if (CarriesTrustedForwarding(context, forwarding)) context.Items[TrustedForwarding] = true;
            return next(context);
        });
        return app.UseForwardedHeaders().Use(async (context, next) =>
        {
            var request = context.Request;
            var workspacePath = WorkspacePaths.Any(x => request.Path.StartsWithSegments(x, StringComparison.OrdinalIgnoreCase));
            // The content type is client-supplied, so it never exempts a public path.
            if (request.Path.StartsWithSegments("/health")
                || (!workspacePath && request.ContentType?.StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase) == true))
            {
                await next(context);
                return;
            }

            var correlation = Guid.NewGuid();
            context.TraceIdentifier = correlation.ToString("D");
            context.Response.Headers[CorrelationHeader] = context.TraceIdentifier;
            var userAgent = request.Headers.UserAgent.ToString();
            // Forwarding has already applied: only a trusted proxy may have replaced the connection address.
            context.Features.Set(new RequestOrigin
            {
                CorrelationId = correlation,
                UserAgent = userAgent.Length == 0 ? null : userAgent[..Math.Min(Contracts.Execution.RequestOrigin.UserAgentLimit, userAgent.Length)],
                NetworkAddress = context.Connection.RemoteIpAddress
            });
            var resolved = context.RequestServices.GetRequiredService<WorkspaceHosts>().Resolve(request.Host.Host);
            if (resolved is null || (resolved.Kind is RequestHostKind.Finder or RequestHostKind.Setup && workspacePath
                && !(resolved.Kind == RequestHostKind.Finder && request.Path.Equals(FinderPath, StringComparison.OrdinalIgnoreCase))
                && !request.Path.StartsWithSegments(SetupPath, StringComparison.OrdinalIgnoreCase)))
            {
                await Fail(context, failure, "not_found", StatusCodes.Status404NotFound);
                return;
            }

            if (resolved.Kind == RequestHostKind.Alias && !CredentialPaths.Any(x => request.Path.StartsWithSegments(x, StringComparison.OrdinalIgnoreCase))
                && !request.Path.StartsWithSegments(ProviderPath, StringComparison.OrdinalIgnoreCase))
            {
                if (workspacePath || (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)))
                    await Fail(context, failure, "not_found", StatusCodes.Status404NotFound);
                else
                {
                    context.Response.Headers.CacheControl = "no-store";
                    context.Response.Redirect(resolved.CanonicalOrigin!.GetLeftPart(UriPartial.Authority) + request.Path.ToUriComponent()
                        + request.QueryString.ToUriComponent(), permanent: true, preserveMethod: true);
                }

                return;
            }

            context.Features.Set(resolved);
            await next(context);
        });
    }

    /// <summary>
    /// Whether a trusted proxy forwarded the request: its connection comes from an address of <see cref="HostingOptions.TrustedProxies"/> and
    /// it carries a forwarding header: <c>Forwarded</c>, <c>X-Real-IP</c> or any <c>X-Forwarded-*</c>, whether or not the platform reads it
    /// for the client address and scheme. A request from such an address without one reached the process directly, as does every request
    /// from another address, whatever its headers, and every request of a process without public ingress.
    /// </summary>
    public static bool ForwardedByTrustedProxy(this HttpContext context) => context.Items.ContainsKey(TrustedForwarding);

    private static bool CarriesTrustedForwarding(HttpContext context, ForwardedHeadersOptions forwarding)
    {
        if (context.Connection.RemoteIpAddress is not { } address) return false;
        // A dual-stack listener reports an IPv4 peer as an IPv4-mapped IPv6 address.
        if (!Trusted(address) && !(address.IsIPv4MappedToIPv6 && Trusted(address.MapToIPv4()))) return false;
        var headers = context.Request.Headers;
        if (headers.ContainsKey("X-Forwarded-For") || headers.ContainsKey("Forwarded") || headers.ContainsKey("X-Real-IP"))
            return true;
        foreach (var header in headers)
            if (header.Key.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
        bool Trusted(System.Net.IPAddress peer) => forwarding.KnownProxies.Contains(peer) || forwarding.KnownIPNetworks.Any(network => network.Contains(peer));
    }

    /// <summary>The origin of a public request, recorded at ingress.</summary>
    public static RequestOrigin RequestOrigin(this HttpContext context) =>
        context.Features.Get<RequestOrigin>() ?? throw new InvalidOperationException("Public requests receive their origin at ingress.");

    /// <summary>The resolved host of a public request.</summary>
    public static RequestHost RequestHost(this HttpContext context) =>
        context.Features.Get<RequestHost>() ?? throw new InvalidOperationException("Public requests are resolved by host before routing.");

    private static Task Fail(HttpContext context, Func<HttpContext, string, int, Task>? failure, string code, int status)
    {
        context.Response.StatusCode = status;
        context.Response.Headers.CacheControl = "no-store";
        return failure is not null ? failure(context, code, status) : context.Response.WriteAsJsonAsync(new { error = code }, context.RequestAborted);
    }
}
