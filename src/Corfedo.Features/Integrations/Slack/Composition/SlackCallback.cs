using Corfedo.Features.Integrations.Ingress;
using Corfedo.Features.Integrations.Links.Composition;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Hosting.Composition;
using Corfedo.Troupe;
using Corfedo.Troupe.AspNetCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Integrations.Slack.Composition;

/// <summary>
/// The finder host's Slack install callback of a multi-tenant deployment, which forwards the browser to the workspace named in the OAuth state,
/// with the account link callback every provider shares.
/// </summary>
public sealed class SlackCallback : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<PublicIngress>().Requires<HostingSettings>().Requires<LinkCallback>();
        component.Endpoints(endpoints => SlackCallbackEndpoint.Map(endpoints, endpoints.ServiceProvider.GetRequiredService<HostingOptions>()));
    }
}
