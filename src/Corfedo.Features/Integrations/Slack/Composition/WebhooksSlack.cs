using Corfedo.Features.Integrations.Ingress;
using Corfedo.Runtime.Changes.Composition;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Runtime.Hosting.Composition;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Security.Composition;
using Corfedo.Runtime.Snapshots.Composition;
using Corfedo.Troupe;
using Corfedo.Troupe.AspNetCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Integrations.Slack.Composition;

/// <summary>
/// The webhooks role's Slack share: the request URLs on the public ingress, verified against a snapshot store of the apps' signing secrets,
/// which record each verified request in Integration delivery's inbox. Recording wakes the integrations processes through Corfedo Work's
/// signals (<see cref="DurableWorkSignals"/>); a <c>webhooks</c> process runs no Corfedo Work store.
/// </summary>
public sealed class WebhooksSlack : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<SlackApps>().Requires<PublicIngress>().Requires<ChangeFeed>().Requires<ProductDatabase>().Requires<ProductSecrets>()
            .Requires<DurableWorkSignals>().Requires<OperationInvocation>();
        component.Services(services => services.AddSingleton(SlackSecretShare.SigningSecrets).AddScoped<SlackIngress>());
        SnapshotStores.Add<Guid, SlackVerificationApp, SlackVerificationSource>(component);
        component.Endpoints(SlackIngressEndpoint.Map);
    }
}
