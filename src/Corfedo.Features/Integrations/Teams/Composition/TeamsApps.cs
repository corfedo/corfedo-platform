using Corfedo.Troupe;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Integrations.Teams.Composition;

/// <summary>
/// The deployment's Teams apps (<c>Integrations:Teams:Apps</c>). Their credentials are read only in a process whose components register
/// <see cref="TeamsCredentialShare"/>.
/// </summary>
public sealed class TeamsApps : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.ReadsConfiguration("Integrations:Teams:Apps", required: false);
        component.MultipleAllowed<TeamsCredentialShare>();
        component.Services(services => services.AddSingleton(p =>
            TeamsDeploymentApps.Load(p.GetRequiredService<IConfiguration>(), p.GetServices<TeamsCredentialShare>().Any())));
        component.Check((services, _) => { services.GetRequiredService<TeamsDeploymentApps>(); return Task.CompletedTask; });
    }
}
