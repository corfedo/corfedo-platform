using Corfedo.Troupe;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Integrations.Slack.Composition;

/// <summary>
/// The deployment's Slack apps (<c>Integrations:Slack:Apps</c>). Each process holds only the secrets of the <see cref="SlackSecretShare"/>s
/// its components register.
/// </summary>
public sealed class SlackApps : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.ReadsConfiguration("Integrations:Slack:Apps", required: false);
        component.MultipleAllowed<SlackSecretShare>();
        component.Services(services => services.AddSingleton(p =>
            SlackDeploymentApps.Load(p.GetRequiredService<IConfiguration>(), p.GetServices<SlackSecretShare>())));
        component.Check((services, _) => { services.GetRequiredService<SlackDeploymentApps>(); return Task.CompletedTask; });
    }
}
