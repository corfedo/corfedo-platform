using Corfedo.Host.Roles;
using Corfedo.Host.Transport;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Hosting.Composition;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Security;
using Corfedo.Troupe;

namespace Corfedo.Host.Process;

/// <summary>
/// Every serving process: the public listener, the product database, invocation over the operation catalogue, certificate expiry and
/// readiness. Shutdown waits up to <see cref="ShutdownTimeout"/> for hosted services to stop.
/// </summary>
public sealed class PlatformProcess : IComponent
{
    /// <summary>Longer than Corfedo Work's shutdown grace and shorter than the deployment's stop grace period (30 s in the Compose bundle).</summary>
    public static readonly TimeSpan ShutdownTimeout = DurableWork.ShutdownGrace + TimeSpan.FromSeconds(5);

    public void Compose(IComponentBuilder component)
    {
        component.Requires<Routing>().Requires<PublicListener>().Requires<OperationCatalogueComponent>().Requires<ProductDatabase>()
            .Requires<OperationInvocation>().Requires<Readiness>();
        component.MultipleAllowed<IReadinessContribution>();
        component.Services(services => services
            .Configure<HostOptions>(options => options.ShutdownTimeout = ShutdownTimeout)
            .AddSingleton(p => new CertificateExpiry(string.Join(',', p.GetRequiredService<IComposition>().Roles.Select(r => r.Name)),
                CertificateExpiry.Registered(p.GetServices<CertificateFile>(), p.GetRequiredService<IConfiguration>()), p.GetRequiredService<TimeProvider>(),
                p.GetRequiredService<ILogger<CertificateExpiry>>()))
            .AddHostedService(p => p.GetRequiredService<CertificateExpiry>())
            .AddSingleton<IReadinessContribution>(p => p.GetRequiredService<CertificateExpiry>()));
    }
}
