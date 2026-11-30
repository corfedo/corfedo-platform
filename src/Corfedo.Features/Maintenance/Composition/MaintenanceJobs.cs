using Corfedo.Runtime.Audit.Composition;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling;
using Corfedo.Runtime.Scheduling.Composition;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Maintenance.Composition;

/// <summary>
/// The Worker's retention and expiry jobs: search history, integration deliveries, expired integration links, and audit rows with the request
/// metadata of AI runs (<c>Audit</c>). Each runs hourly.
/// </summary>
public sealed class MaintenanceJobs : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<WorkerScheduling>().Requires<ProductDatabase>().Requires<AuditSettings>();
        component.Services(services => services.AddSingleton(new SearchHistoryRetentionLimits())
            .AddSingleton(new IntegrationDeliveryRetentionLimits()).AddSingleton(new IntegrationLinkExpiryLimits()));
        component.Contribute<PlatformWork>(work => work
            .AddPeriodicJob<RetainSearchHistory, SearchHistoryRetentionExecutor>(SearchHistoryRetention.Definition, TimeSpan.FromHours(1), job => job
                .Lease(TimeSpan.FromMinutes(5)))
            .AddPeriodicJob<RetainIntegrationDeliveries, IntegrationDeliveryRetentionExecutor>(IntegrationDeliveryRetention.Definition, TimeSpan.FromHours(1),
                job => job.Lease(TimeSpan.FromMinutes(5)))
            .AddPeriodicJob<ExpireIntegrationLinks, IntegrationLinkExpiryExecutor>(IntegrationLinkExpiry.Definition, TimeSpan.FromHours(1), job => job
                .Lease(TimeSpan.FromMinutes(5)))
            .AddPeriodicJob<RetainAudit, AuditRetentionExecutor>(AuditRetention.Definition, TimeSpan.FromHours(1), job => job
                .Lease(TimeSpan.FromMinutes(5))));
    }
}
