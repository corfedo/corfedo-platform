using Corfedo.Runtime.Hosting;
using Corfedo.Troupe;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Corfedo.Runtime.Security.Composition;

/// <summary>
/// The process's workload credentials (<see cref="WorkloadCredentials"/>), for the internal listener and remote calls: the trust domain
/// (<c>Workload:TrustDomain</c>), the CA bundle (<c>Workload:CertificateAuthorities</c>) and the workload certificate and key
/// (<c>Workload:Certificate</c>, <c>Workload:Key</c>). Composition fails when the identity breaks the workload certificate rules, names
/// another trust domain or profile, or is not issued under the bundle; afterwards the same conditions make the process unready.
/// </summary>
public sealed class WorkloadIdentityFiles : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        foreach (var key in new[] { WorkloadSettingKeys.TrustDomain, WorkloadSettingKeys.CertificateAuthorities, WorkloadSettingKeys.Certificate, WorkloadSettingKeys.Key })
            component.ReadsConfiguration(key);
        CertificateFiles.Add(component, CertificateFile.Trusted, WorkloadSettingKeys.CertificateAuthorities);
        component.MultipleAllowed<IReadinessContribution>();
        component.Services(services =>
        {
            services.TryAddSingleton(TimeProvider.System);
            services.AddSingleton(provider =>
            {
                var configuration = provider.GetRequiredService<IConfiguration>();
                return new WorkloadCredentials(new()
                {
                    TrustDomain = configuration[WorkloadSettingKeys.TrustDomain]!,
                    CertificateAuthorities = configuration[WorkloadSettingKeys.CertificateAuthorities]!,
                    Certificate = configuration[WorkloadSettingKeys.Certificate]!,
                    Key = configuration[WorkloadSettingKeys.Key]!,
                    ServedProfile = provider.GetRequiredService<IComposition>().Profile?.Name
                }, provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<ILogger<WorkloadCredentials>>());
            }).AddSingleton<IReadinessContribution>(provider => provider.GetRequiredService<WorkloadCredentials>());
        });
        component.Check((services, _) =>
        {
            services.GetRequiredService<WorkloadCredentials>();
            return Task.CompletedTask;
        });
    }
}
