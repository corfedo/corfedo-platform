using Corfedo.Contracts.Integrations;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Troupe;

namespace Corfedo.Channel.Integrations.Links.Composition;

/// <summary>
/// The link prompt updates (<see cref="LinkPromptUpdates"/>): those of completed links, and those at the link requests' expiry, which the
/// process that records a link prompt requests; and the notices of removed links (<see cref="UnlinkNotices"/>).
/// </summary>
public sealed class IntegrationLinkPrompts : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<DurableWork>();
        component.Contribute<PlatformWork>(work => work.AddSubscription<IntegrationLinkPromptUpdate, LinkPromptUpdateHandler>(LinkPromptUpdates.Definition)
            .AddSubscription<IntegrationAccountUnlinked, UnlinkNoticeHandler>(UnlinkNotices.Definition));
    }
}
