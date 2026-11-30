using Corfedo.Runtime.Configuration;
using Corfedo.Troupe;

namespace Corfedo.Runtime.Hosting.Composition;

/// <summary>The required <c>Hosting</c> section: public roles resolve hosts, the Gateway and the integrations role derive workspace origins.</summary>
public sealed class HostingSettings : IComponent
{
    public void Compose(IComponentBuilder component) => component.Settings<HostingOptions>(required: true);
}
