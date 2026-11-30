using Corfedo.Contracts.Hosting;
using Corfedo.Features.Integrations.Slack;
using Corfedo.Runtime.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Corfedo.Features.Integrations.Ingress;

/// <summary>
/// The finder host's Slack install callback of a multi-tenant deployment, where deployment apps' install redirect URL points: it forwards the
/// browser to the same path on the workspace named in the OAuth state, whose page completes the install in its session. Workspace hosts serve
/// the path as a page.
/// </summary>
public static class SlackCallbackEndpoint
{
    public static void Map(IEndpointRouteBuilder app, HostingOptions hosting)
    {
        if (hosting.Mode != HostingMode.MultiTenant) return;
        app.MapGet(SlackAddresses.InstallCallbackPath, (HttpContext http, IWorkspaceOrigins workspaces) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var query = http.Request.Query.SelectMany(x => x.Value.Select(value => KeyValuePair.Create(x.Key, value ?? "")));
            return SlackAddresses.ForwardInstall(workspaces, query) is { } target ? Results.Redirect(target.AbsoluteUri) : Results.NotFound();
        }).RequireHost(hosting.FinderOrigin!.IdnHost);
    }
}
