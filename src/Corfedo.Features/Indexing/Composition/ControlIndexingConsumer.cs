using Corfedo.Contracts.Repositories;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Troupe;
using Corfedo.Features.Indexing.Revocation;

namespace Corfedo.Features.Indexing.Composition;

/// <summary>The subscription to repository deletions, which revokes a deleted repository's builds through Control's indexing (<see cref="ControlIndexing"/>).</summary>
public sealed class ControlIndexingConsumer : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<ControlIndexing>().Requires<DurableWork>();
        component.Contribute<PlatformWork>(work =>
            work.AddSubscription<RepositoryDeletionRequested, IndexingEventHandler>(IndexingSubscriptions.DeletionRequested));
    }
}
