using Corfedo.Contracts.Hosting;
using Corfedo.Runtime.Hosting;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Http;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;
using static OpenIddict.Server.OpenIddictServerHandlers;

namespace Corfedo.Identity.OAuth.Issuer;

/// <summary>
/// Binds the issuer to the request's workspace host. The configured origin of that host is the issuer and the base of every
/// endpoint; authorization codes and refresh tokens validate under any host of the same workspace, so credentials issued under an
/// alias keep working after a slug change. Requests name exactly the host's own API or MCP resource. New authorizations and API-key
/// tokens are issued only on the canonical host, and an authorization request on an alias shows the browser the new address;
/// refresh is served on every host of the workspace.
/// </summary>
internal sealed class WorkspaceIssuer(WorkspaceHosts hosts) :
    IOpenIddictServerHandler<ProcessRequestContext>, IOpenIddictServerHandler<ValidateAuthorizationRequestContext>,
    IOpenIddictServerHandler<ValidateTokenRequestContext>, IOpenIddictServerHandler<ValidateTokenContext>
{
    public static void Register(Microsoft.Extensions.DependencyInjection.OpenIddictServerBuilder server)
    {
        server.AddEventHandler<ProcessRequestContext>(builder => builder.UseSingletonHandler<WorkspaceIssuer>()
            .SetOrder(OpenIddictServerAspNetCoreHandlers.ResolveRequestUri.Descriptor.Order + 1));
        server.AddEventHandler<ValidateAuthorizationRequestContext>(builder => builder.UseSingletonHandler<WorkspaceIssuer>()
            .SetOrder(Authentication.ValidateResources.Descriptor.Order));
        server.AddEventHandler<ValidateTokenRequestContext>(builder => builder.UseSingletonHandler<WorkspaceIssuer>()
            .SetOrder(Exchange.ValidateResources.Descriptor.Order));
        server.AddEventHandler<ValidateTokenContext>(builder => builder.UseSingletonHandler<WorkspaceIssuer>()
            .SetOrder(Protection.ResolveTokenValidationParameters.Descriptor.Order + 50));
    }

    /// <summary>The workspace host of a protocol request; host resolution has already rejected every other host.</summary>
    internal static RequestHost? Host(OpenIddictServerTransaction transaction) =>
        transaction.GetHttpRequest()?.HttpContext.Features.Get<RequestHost>() is { IsWorkspace: true } host ? host : null;

    public ValueTask HandleAsync(ProcessRequestContext context)
    {
        // Requests that are not addressed by host (health probes, internal calls) are never protocol endpoints.
        var request = context.Transaction.GetHttpRequest();
        if (Host(context.Transaction) is not { } host || request is null) return ValueTask.CompletedTask;
        // The configured origin contributes scheme, host and port; the request contributes only path and query.
        context.BaseUri = host.Origin;
        context.RequestUri = new Uri(host.Origin.GetLeftPart(UriPartial.Authority) + request.Path.ToUriComponent() + request.QueryString.ToUriComponent());
        return ValueTask.CompletedTask;
    }

    public async ValueTask HandleAsync(ValidateAuthorizationRequestContext context)
    {
        var host = Host(context.Transaction);
        if (host is { Kind: RequestHostKind.Alias } && context.Transaction.GetHttpRequest()?.HttpContext.Response is { } response)
        {
            // The browser shows where the workspace moved; the client keeps its previous issuer, so a redirect could not complete.
            await WriteMovedAsync(response, host, context.Request.GetResources());
            context.HandleRequest();
        }
        else if (host is not { Kind: RequestHostKind.Workspace }) context.Reject(Errors.InvalidRequest);
        else if (!OwnResource(context.Request.GetResources(), host)) context.Reject(Errors.InvalidTarget);
    }

    private static Task WriteMovedAsync(HttpResponse response, RequestHost host, IReadOnlyCollection<string> resources)
    {
        var canonical = host.CanonicalOrigin!;
        var address = resources.Contains(WorkspaceResources.Mcp(host.Origin).AbsoluteUri) ? WorkspaceResources.Mcp(canonical) : canonical;
        var encode = System.Text.Encodings.Web.HtmlEncoder.Default;
        response.StatusCode = StatusCodes.Status400BadRequest;
        response.ContentType = "text/html; charset=utf-8";
        response.Headers.CacheControl = "no-store";
        return response.WriteAsync($"""
            <!DOCTYPE html>
            <html lang="en">
            <head><meta charset="utf-8" /><meta name="viewport" content="width=device-width, initial-scale=1" /><title>Workspace moved</title></head>
            <body>
            <main>
            <h1>This workspace has moved</h1>
            <p>The workspace is now at <strong>{encode.Encode(canonical.Host)}</strong>. Connections set up with {encode.Encode(host.Origin.Host)} keep working,
            but new connections use the new address.</p>
            <p>Change the server address in the application you are connecting to <strong>{encode.Encode(address.AbsoluteUri)}</strong> and connect again.</p>
            </main>
            </body>
            </html>
            """, response.HttpContext.RequestAborted);
    }

    public ValueTask HandleAsync(ValidateTokenRequestContext context)
    {
        var host = Host(context.Transaction);
        var resources = context.Request.GetResources();
        if (host is null) context.Reject(Errors.InvalidRequest);
        else if (context.Request.IsClientCredentialsGrantType())
        {
            if (host.Kind != RequestHostKind.Workspace) context.Reject(Errors.UnauthorizedClient, "Request tokens on the workspace's current host.");
            else if (resources.Any(x => x != WorkspaceResources.Api(host.Origin).AbsoluteUri)) context.Reject(Errors.InvalidTarget);
        }
        else if (resources.Length > 0 && !OwnResource(resources, host)) context.Reject(Errors.InvalidTarget);
        return ValueTask.CompletedTask;
    }

    public ValueTask HandleAsync(ValidateTokenContext context)
    {
        // Client assertions are audience-bound to this host's issuer by the framework; protocol tokens may come from any host of
        // the workspace.
        if (context.ValidTokenTypes.Contains(TokenTypeIdentifiers.Private.ClientAssertion)) return ValueTask.CompletedTask;
        if (Host(context.Transaction) is not { } host)
        {
            context.Reject(Errors.InvalidToken);
            return ValueTask.CompletedTask;
        }
        context.TokenValidationParameters.ValidIssuers = hosts.Origins(host.Tenant)
            .SelectMany(x => new[] { x.AbsoluteUri, x.AbsoluteUri.TrimEnd('/') }).ToArray();
        return ValueTask.CompletedTask;
    }

    // Exactly one resource, the host's API or MCP resource.
    private static bool OwnResource(IReadOnlyCollection<string> resources, RequestHost host) =>
        resources.Count == 1 && resources.All(x => x == WorkspaceResources.Api(host.Origin).AbsoluteUri
            || x == WorkspaceResources.Mcp(host.Origin).AbsoluteUri);
}
