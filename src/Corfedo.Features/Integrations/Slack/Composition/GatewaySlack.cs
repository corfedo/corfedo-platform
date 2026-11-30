using Corfedo.Contracts.Access;
using Corfedo.Contracts.Ai;
using Corfedo.Features.Integrations.Links;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Runtime.Hosting.Composition;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling.Composition;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Runtime.Security.Composition;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Integrations.Slack.Composition;

/// <summary>
/// The Gateway's Slack share: the apps' OAuth client secrets for the install and link exchanges, deployment app rows, the account link
/// session and the Slack link provider, and the subscriptions to access and conversation events that remove a member's links and unbinds deleted
/// conversations.
/// </summary>
public sealed class GatewaySlack : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<SlackWebApi>().Requires<HostingSettings>().Requires<ProductDatabase>().Requires<ProductSecrets>()
            .Requires<DurableEvents>().Requires<OperationInvocation>();
        component.Services(services => services.AddSingleton(SlackSecretShare.ClientSecrets).AddHostedService<SlackDeploymentAppRows>()
            .AddScoped<IAccountLinkProvider, SlackAccountLinkProvider>().AddScoped<LinkSession>());
        component.Contribute<PlatformWork>(work => work
            .AddSubscription<MembershipRemoved, IntegrationsEventHandler>(IntegrationsSubscriptions.MembershipRemoved)
            .AddSubscription<ConversationDeleted, IntegrationsEventHandler>(IntegrationsSubscriptions.ConversationDeleted));
    }
}
