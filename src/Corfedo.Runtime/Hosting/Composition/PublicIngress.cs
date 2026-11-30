using Corfedo.Contracts.Hosting;
using Corfedo.Runtime.Changes.Composition;
using Corfedo.Troupe;
using Corfedo.Troupe.AspNetCore;

namespace Corfedo.Runtime.Hosting.Composition;

/// <summary>
/// The one public ingress of the process, before authentication: trusted forwarding and host resolution. Rejections use the failure format
/// registered for the request path (<see cref="IngressFailureFormats"/>).
/// </summary>
public sealed class PublicIngress : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<Routing>().Requires<HostingSettings>().Requires<ChangeFeed>();
        component.MultipleAllowed<IngressFailureFormat>();
        component.Services(services => services.AddWorkspaceHosts());
        component.Use(Stages.Hosts, application =>
        {
            var failure = IngressFailureFormats.For(application.ApplicationServices);
            application.UseWorkspaceHosts((http, code, _) => failure(http, code));
        });
    }
}
