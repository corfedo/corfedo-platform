using Corfedo.Contracts.Fleet;
using Corfedo.Contracts.Indexing;
using Corfedo.Contracts.Repositories;
using Corfedo.Features.Indexing.Composition;
using Corfedo.Intelligence.Dependencies;
using Corfedo.Intelligence.Vulnerabilities;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling;
using Corfedo.Runtime.Scheduling.Composition;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Troupe;
using Corfedo.Intelligence.Dependencies.Projection;
using Corfedo.Intelligence.Vulnerabilities.Analysis;
using Corfedo.Intelligence.Dependencies.Packages;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Intelligence.Composition;

/// <summary>
/// The Worker's dependency, package directory, security overview, vulnerability and upgrade jobs, which read accepted dependency artifacts,
/// and the subscriptions to repository events that request and cancel a repository's dependency projection.
/// </summary>
public sealed class IntelligenceJobs : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<WorkerScheduling>().Requires<EngineArtifacts>().Requires<ProductDatabase>().Requires<OperationInvocation>();
        component.Services(services => services.AddSingleton(new DependencyCleanupLimits()).AddSingleton(new VulnerabilityAnalysisLimits())
            .AddSingleton(new UpgradeEvaluationLimits()));
        component.Contribute<PlatformWork>(work => work
            .AddJob<ProjectRepositoryDependencies, DependencyProjectionExecutor>(DependencyProjection.Definition, job => job
                .Capacity(2).Lease(TimeSpan.FromMinutes(5)))
            .AddPeriodicJob<ReconcileDependencyProjections, DependencyReconciliationExecutor>(DependencyProjection.ReconciliationDefinition,
                TimeSpan.FromMinutes(15), job => job.Lease(TimeSpan.FromMinutes(5)))
            .AddJob<UpdatePackageDirectory, PackageDirectoryExecutor>(PackageDirectoryRollup.Definition, job => job
                .Capacity(2).Lease(TimeSpan.FromMinutes(5)))
            .AddJob<RebuildPackageDirectory, PackageDirectoryRebuildExecutor>(PackageDirectoryRollup.RebuildDefinition, job => job
                .Capacity(1).Lease(TimeSpan.FromMinutes(5)))
            .AddPeriodicJob<ReconcilePackageDirectory, PackageDirectoryReconciliationExecutor>(PackageDirectoryRollup.ReconciliationDefinition,
                TimeSpan.FromMinutes(15), job => job.Lease(TimeSpan.FromMinutes(5)))
            .AddJob<UpdateSecurityOverview, SecurityOverviewExecutor>(SecurityOverviewReadModel.Definition, job => job
                .Capacity(2).Lease(TimeSpan.FromMinutes(5)))
            .AddJob<RebuildSecurityOverview, SecurityOverviewRebuildExecutor>(SecurityOverviewReadModel.RebuildDefinition, job => job
                .Capacity(1).Lease(TimeSpan.FromMinutes(5)))
            .AddPeriodicJob<ReconcileSecurityOverview, SecurityOverviewReconciliationExecutor>(SecurityOverviewReadModel.ReconciliationDefinition,
                SecurityOverviewReadModel.ReconciliationInterval, job => job.Lease(TimeSpan.FromMinutes(5)))
            .AddPeriodicJob<CleanUpDependencyProjections, DependencyCleanupExecutor>(DependencyCleanup.Definition, TimeSpan.FromMinutes(10), job => job
                .Lease(TimeSpan.FromMinutes(5)))
            .AddJob<CleanUpTenantDependencyProjections, TenantDependencyCleanupExecutor>(DependencyCleanup.TenantDefinition, job => job
                .Capacity(2).Lease(TimeSpan.FromMinutes(5)))
            .AddJob<AnalyzeTenantVulnerabilities, VulnerabilityAnalysisExecutor>(VulnerabilityAnalysis.Definition, job => job
                .Capacity(4).Lease(TimeSpan.FromMinutes(5)))
            .AddJob<FanOutVulnerabilityAnalysis, VulnerabilityFanOutExecutor>(VulnerabilityAnalysis.FanOutDefinition, job => job
                .Lease(TimeSpan.FromMinutes(5)))
            .AddPeriodicJob<ReconcileVulnerabilityAnalysis, VulnerabilityReconciliationExecutor>(VulnerabilityAnalysis.ReconciliationDefinition,
                TimeSpan.FromMinutes(15), job => job.Lease(TimeSpan.FromMinutes(5)))
            .AddJob<EvaluateUpgrades, UpgradeEvaluationExecutor>(UpgradeEvaluationJob.Definition, job => job
                .Lease(TimeSpan.FromMinutes(5)))
            .AddSubscription<IndexBuildAccepted, IntelligenceEventHandler>(IntelligenceSubscriptions.BuildAccepted)
            .AddSubscription<RepositoryBuildPublished, IntelligenceEventHandler>(IntelligenceSubscriptions.BuildPublished)
            .AddSubscription<RepositoryDeletionRequested, IntelligenceEventHandler>(IntelligenceSubscriptions.DeletionRequested));
    }
}
