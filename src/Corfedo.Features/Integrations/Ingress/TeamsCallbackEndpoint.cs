using Corfedo.Contracts.Hosting;
using Corfedo.Features.Integrations.Teams;
using Corfedo.Runtime.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Corfedo.Features.Integrations.Ingress;

/// <summary>
/// The finder host's Teams admin consent callback of a multi-tenant deployment, where deployment apps' consent redirect URL points: it forwards
/// the browser to the same path on the workspace named in the state, whose page completes the binding in its session. Workspace hosts serve the
/// path as a page.
/// </summary>
public static class TeamsCallbackEndpoint
{
    public static void Map(IEndpointRouteBuilder app, HostingOptions hosting)
    {
        if (hosting.Mode != HostingMode.MultiTenant) return;
        app.MapGet(TeamsAddresses.ConsentCallbackPath, (HttpContext http, IWorkspaceOrigins workspaces) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var query = http.Request.Query.SelectMany(x => x.Value.Select(value => KeyValuePair.Create(x.Key, value ?? "")));
            return CallbackForwarding.Forward(workspaces, TeamsAddresses.ConsentCallbackPath, query) is { } target ? Results.Redirect(target.AbsoluteUri) : Results.NotFound();
        }).RequireHost(hosting.FinderOrigin!.IdnHost);
    }
}
