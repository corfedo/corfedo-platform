using Corfedo.Channel.Integrations.Deliveries;
using Corfedo.Channel.Integrations.Deliveries.Composition;
using Corfedo.Channel.Integrations.Inbound.Processing;
using Corfedo.Channel.Integrations.Installations;
using Corfedo.Channel.Integrations.Links.Composition;
using Corfedo.Channel.Integrations.Providers;
using Corfedo.Channel.Integrations.Sessions;
using Corfedo.Runtime.Changes.Composition;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Runtime.Hosting.Composition;
using Corfedo.Contracts.Ai;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling.Composition;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Runtime.Security.Composition;
using Corfedo.Runtime.Snapshots.Composition;
using Corfedo.Troupe;
using Corfedo.Work;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Integrations.Runs.Composition;

/// <summary>
/// The integrations role's processing of recorded inbound requests, claimed from the inbound lease source (<see cref="InboundRequestHandler"/>),
/// the link prompt updates (<see cref="IntegrationLinkPrompts"/>), the withdrawal of deleted conversations' deliveries, and the integration runs
/// it starts within the invocation lifetimes, over the installations' credential snapshot; an uninstall publishes the installation's
/// revocation. It opens and withdraws deliveries on the delivery lease source (<see cref="DeliveryLeases"/>). Each provider's component
/// registers its <see cref="IIntegrationProvider"/>; a request of a provider no component registered fails.
/// </summary>
public sealed class IntegrationsInbound : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<HostingSettings>().Requires<ChangeFeed>().Requires<ProductDatabase>().Requires<ProductSecrets>()
            .Requires<DurableEvents>().Requires<OperationInvocation>().Requires<IntegrationDeliveries>()
            .Requires<IntegrationLinkPrompts>();
        component.Services(services => services.AddSingleton<IntegrationRuns>()
            .AddSingleton<IIntegrationAgentRuns>(provider => provider.GetRequiredService<IntegrationRuns>()));
        SnapshotStores.Add<Guid, IntegrationCredential, IntegrationCredentialSource>(component);
        component.Contribute<PlatformWork>(work =>
        {
            work.Services.AddLeaseHandler<Guid, InboundRequestHandler>(InboundRequestSource.Source, handler => handler.Capacity(InboundRequestSource.Capacity));
            work.AddSubscription<ConversationDeleted, DeliveryEventHandler>(DeliverySubscriptions.ConversationDeleted);
        });
    }
}
