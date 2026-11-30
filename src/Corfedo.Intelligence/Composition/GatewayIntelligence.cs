using Corfedo.Features.Search.Scope;
using Corfedo.Intelligence.Vulnerabilities;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling;
using Corfedo.Troupe;
using Corfedo.Intelligence.Dependencies.Packages;
using Corfedo.Intelligence.Dependencies.Repositories;
using Corfedo.Intelligence.Vulnerabilities.Reads;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Intelligence.Composition;

/// <summary>
/// The projection qualifier resolution that Gateway search reads use for dependency and advisory qualifiers, the lockfile graphs the
/// dependency tab's reads share, and the package directory and
/// security overview updates that finding triage requests from the Worker.
/// </summary>
public sealed class GatewayIntelligence : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<DurableWork>();
        component.Services(services => services.AddSingleton<DependencyGraphCache>().AddScoped<DependencyQualifierResolver>()
            .AddScoped<AdvisoryQualifierResolver>().AddScoped<IProjectionQualifierResolver, ProjectionQualifierResolver>());
        component.Contribute<PlatformWork>(work => work.AddJobDefinition(PackageDirectoryRollup.Definition).AddJobDefinition(SecurityOverviewReadModel.Definition));
    }
}
