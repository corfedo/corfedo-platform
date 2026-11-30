using Corfedo.Features.Indexing.Composition;
using Corfedo.Features.Maintenance.Composition;
using Corfedo.Features.Sources.Composition;
using Corfedo.Host.Process;
using Corfedo.Intelligence.Composition;
using Corfedo.Runtime.Scheduling.Composition;
using Corfedo.Troupe;

namespace Corfedo.Host.Roles;

/// <summary>The Worker owner and its scheduled jobs.</summary>
public sealed class WorkerRole : IRole
{
    public static string Name => "worker";
    public void Compose(IRoleBuilder role) =>
        role.Requires<PlatformProcess>().Requires<WorkerHost>().Requires<WorkerScheduling>().Requires<IntelligenceJobs>()
            .Requires<AdvisoryJobs>().Requires<WeaknessJobs>().Requires<MaintenanceJobs>().Requires<SourceJobs>()
            .Requires<IndexingJobs>();
}
