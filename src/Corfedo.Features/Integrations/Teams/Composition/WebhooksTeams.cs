using Corfedo.Features.Integrations.Ingress;
using Corfedo.Features.Integrations.Teams.Client;
using Corfedo.Runtime.Changes.Composition;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Runtime.Hosting.Composition;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Snapshots.Composition;
using Corfedo.Troupe;
using Corfedo.Troupe.AspNetCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Integrations.Teams.Composition;

/// <summary>
/// The webhooks role's Teams share: the messaging endpoints on the public ingress, which verify the Bot Connector's tokens against the Bot
/// Framework's signing keys and a snapshot store of the apps' Entra application IDs, and record each verified activity in Integration
/// delivery's inbox; and the forwarded consent link with its callback. This role holds no Teams credential.
/// </summary>
public sealed class WebhooksTeams : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<TeamsApps>().Requires<PublicIngress>().Requires<HostingSettings>().Requires<ChangeFeed>().Requires<ProductDatabase>()
            .Requires<DurableWorkSignals>().Requires<OperationInvocation>();
        component.Services(services =>
        {
            services.AddHttpClient(nameof(TeamsTokenVerifier), client => client.Timeout = TeamsHttp.Timeout).ConfigurePrimaryHttpMessageHandler(TeamsHttp.Handler);
            services.AddSingleton<TeamsTokenVerifier>().AddScoped<TeamsIngress>();
        });
        SnapshotStores.Add<Guid, TeamsVerificationApp, TeamsVerificationSource>(component);
        component.Endpoints(endpoints =>
        {
            TeamsIngressEndpoint.Map(endpoints);
            TeamsConsentEndpoint.Map(endpoints);
        });
    }
}
