using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Integrations.Deliveries.Composition;

/// <summary>
/// The delivery lease operations (<see cref="DeliveryLeases"/>) of the integrations role's operations, which open, withdraw, commit and end
/// deliveries over Corfedo Work. Only the relay registers the lease source, with its handler; scheduling and cancellation requests need no
/// registration, so any other process claims nothing.
/// </summary>
public sealed class IntegrationDeliveries : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<DurableWork>();
        component.Services(services => services.AddSingleton<DeliveryLeases>());
    }
}
