using Corfedo.Runtime.Configuration;
using Corfedo.Troupe;

namespace Corfedo.Runtime.Changes.Composition;

/// <summary>The <c>ChangeFeed</c> section: polling and staleness of processes that follow the feed, and the retention Control sweeps to.</summary>
public sealed class ChangeFeedSettings : IComponent
{
    public void Compose(IComponentBuilder component) => component.Settings<ChangeFeedOptions>();
}
