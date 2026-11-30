using Corfedo.Features.Integrations.Ingress;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Hosting.Composition;
using Corfedo.Troupe;
using Corfedo.Troupe.AspNetCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Integrations.Links.Composition;

/// <summary>The finder host's account link callback of a multi-tenant deployment, which forwards the browser to the workspace named in the
/// state.</summary>
public sealed class LinkCallback : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<PublicIngress>().Requires<HostingSettings>();
        component.Endpoints(endpoints => LinkCallbackEndpoint.Map(endpoints, endpoints.ServiceProvider.GetRequiredService<HostingOptions>()));
    }
}
