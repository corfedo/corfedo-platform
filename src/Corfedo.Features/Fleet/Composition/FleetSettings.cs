using Corfedo.Runtime.Configuration;
using Corfedo.Troupe;

namespace Corfedo.Features.Fleet.Composition;

/// <summary>The serving policy (<c>Fleet:Policy</c>): Control's placement, reconciliation and health loops and the Gateway's routing and warmup.</summary>
public sealed class FleetSettings : IComponent
{
    public void Compose(IComponentBuilder component) => component.Settings<FleetPolicy>();
}
