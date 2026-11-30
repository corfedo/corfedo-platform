using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Runtime.Scheduling.Composition;

/// <summary>
/// The Worker's jobs on Corfedo Work: areas contribute their jobs to <see cref="PlatformWork"/>, and this process runs Corfedo Work's own
/// retention job and monitoring, logs its incidents (<see cref="WorkIncidentLog"/>) and reports in readiness the jobs that no process serves
/// (<see cref="UnservedIncidents"/>) and the failed subscription jobs (<see cref="FailedEventCount"/>), which the subscription list of
/// <see cref="DurableEvents"/> names.
/// </summary>
public sealed class WorkerScheduling : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<DurableEvents>();
        component.MultipleAllowed<IReadinessContribution>();
        component.Contribute<PlatformWork>(work => work.Configure(builder => builder.AddRetention().AddMonitoring().OnIncident<WorkIncidentLog>()));
        component.Services(services => services.AddSingleton<IReadinessContribution, UnservedIncidents>().AddSingleton<FailedEvents>()
            .AddSingleton<FailedEventCount>().AddHostedService(provider => provider.GetRequiredService<FailedEventCount>())
            .AddSingleton<IReadinessContribution>(provider => provider.GetRequiredService<FailedEventCount>()));
    }
}
