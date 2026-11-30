using Corfedo.Channel.Integrations.Runs.Composition;
using Corfedo.Channel.Integrations.Sessions;
using Corfedo.Runtime.Changes.Composition;
using Corfedo.Runtime.Configuration;
using Corfedo.Runtime.Hosting.Composition;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling;
using Corfedo.Troupe;
using Corfedo.Work;

namespace Corfedo.Channel.Integrations.Deliveries.Composition;

/// <summary>
/// The relay that delivers runs' answers through their installations' providers (<c>Integrations:Relay</c>), over the runs and credential
/// snapshot of <see cref="IntegrationsInbound"/>: this process registers the delivery lease source (<see cref="DeliverySource"/>) with
/// <see cref="DeliveryHandler"/>, which claims due deliveries up to the relay's maximum, and runs the release of sessions no delivery will end
/// (<see cref="IntegrationSessionRelease"/>). Each provider's relay component composes its part of the delivery.
/// </summary>
public sealed class IntegrationRelay : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<IntegrationsInbound>().Requires<HostingSettings>().Requires<ChangeFeed>().Requires<ProductDatabase>().Requires<DurableWork>();
        component.Settings<IntegrationRelayOptions>();
        // The lease policy and capacity are Corfedo Work settings, read while Corfedo Work is configured.
        component.Contribute<PlatformWork>(work =>
        {
            var options = Settings.Bind<IntegrationRelayOptions>(work.Configuration);
            work.Services.AddLeaseHandler<Guid, DeliveryHandler>(new DeliverySource(options).Source, handler => handler.Capacity(options.MaximumDeliveries));
            work.AddPeriodicJob<ReleaseIntegrationSessions, IntegrationSessionReleaseExecutor>(IntegrationSessionRelease.Definition,
                IntegrationSessionRelease.Interval);
        });
    }
}
