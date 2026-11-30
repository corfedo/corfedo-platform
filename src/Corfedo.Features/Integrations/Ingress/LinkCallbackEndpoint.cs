using Corfedo.Contracts.Hosting;
using Corfedo.Features.Integrations.Links;
using Corfedo.Runtime.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Corfedo.Features.Integrations.Ingress;

/// <summary>
/// The finder host's account link callback of a multi-tenant deployment, where deployment apps' link redirect URLs point, for every provider:
/// it forwards the browser to the same path on the workspace named in the state, whose page completes the link in its session. Workspace hosts
/// serve the path as a page.
/// </summary>
public static class LinkCallbackEndpoint
{
    public static void Map(IEndpointRouteBuilder app, HostingOptions hosting)
    {
        if (hosting.Mode != HostingMode.MultiTenant) return;
        app.MapGet(LinkAddresses.CallbackPath, (HttpContext http, IWorkspaceOrigins workspaces) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var query = http.Request.Query.SelectMany(x => x.Value.Select(value => KeyValuePair.Create(x.Key, value ?? "")));
            return CallbackForwarding.Forward(workspaces, LinkAddresses.CallbackPath, query) is { } target ? Results.Redirect(target.AbsoluteUri) : Results.NotFound();
        }).RequireHost(hosting.FinderOrigin!.IdnHost);
    }
}
