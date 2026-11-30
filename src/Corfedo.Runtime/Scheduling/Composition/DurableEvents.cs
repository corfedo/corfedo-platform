using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Troupe;

namespace Corfedo.Runtime.Scheduling.Composition;

/// <summary>
/// The publish of events between areas (<see cref="PlatformEvents"/>) over the application's subscription list. Components whose operations
/// publish require it; it registers every subscription definition, so publishers request the jobs of every subscriber whichever process runs them.
/// Subscribers register their subscriptions' handlers with <see cref="PlatformSubscriptions.AddSubscription{TEvent, THandler}"/>.
/// </summary>
public sealed class DurableEvents : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<DurableWork>();
        component.Contribute<PlatformWork>(work => work.AddEvents());
    }
}
