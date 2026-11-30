using Corfedo.Features.Integrations.Links;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Runtime.Hosting.Composition;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Corfedo.Features.Integrations.Teams.Composition;

/// <summary>
/// The Gateway's Teams share: the apps' credentials for the checks of saved credentials and of a consenting tenant, the Microsoft sign-in of an
/// account link and the channel lists of an installation's teams, the deployment app rows, and the browser session that a direct binding is
/// bound to.
/// </summary>
public sealed class GatewayTeams : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<TeamsEntra>().Requires<TeamsConnector>().Requires<HostingSettings>().Requires<ProductDatabase>().Requires<OperationInvocation>();
        component.Services(services =>
        {
            services.AddHostedService<TeamsDeploymentAppRows>();
            services.AddScoped<IAccountLinkProvider, TeamsAccountLinkProvider>();
            services.TryAddScoped<LinkSession>();
        });
    }
}
