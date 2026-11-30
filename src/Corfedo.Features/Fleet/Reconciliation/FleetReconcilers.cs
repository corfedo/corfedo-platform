using Corfedo.Data.Entities.Fleet;
using Corfedo.Features.Fleet.Publication;
using Corfedo.Runtime.Execution;
using Corfedo.Work;
using Microsoft.Extensions.Logging;

namespace Corfedo.Features.Fleet.Reconciliation;

/// <summary>
/// Converges one repository: its placements, then the publication of its target build, each a step in the tenant's scope that commits
/// under the run's guard. A failed step is recorded at completion and retried after the source's backoff; other repositories continue. A run
/// that lost its record stops at its next guarded write.
/// </summary>
public sealed class RepositoryReconciler(OperationInvoker destination, ILogger<RepositoryReconciler> logger) : IReconciler<FleetRepositoryKey>
{
    public async ValueTask<ReconcileDisposition> ReconcileAsync(ReconcileRun<FleetRepositoryKey> run, CancellationToken ct)
    {
        var tenant = run.Key.TenantId;
        var claim = await destination.InvokeSystemAsync(new StartRepositoryReconciliation
            { TenantId = tenant, RepositoryId = run.Key.RepositoryId, Hold = FleetHold.Of(run) }, ct);
        var failed = false;
        try
        {
            await destination.InvokeSystemAsync(new ReconcileRepositoryPlacements { Run = claim }, ct);
            await destination.InvokeSystemAsync(new PublishRepositoryBuild { Run = claim }, ct);
        }
        catch (Exception error) when (error is not LeaseLostException && !ct.IsCancellationRequested)
        {
            failed = true;
            logger.RepositoryFailed(error, claim.RepositoryId);
        }
        await destination.InvokeSystemAsync(new CompleteRepositoryReconciliation { Run = claim, Failed = failed }, ct);
        return run.Completed;
    }
}

internal static partial class FleetReconcilerLog
{
    [LoggerMessage(Level = LogLevel.Error, Message = "Fleet convergence failed for repository {RepositoryId}; other resources continue.")]
    internal static partial void RepositoryFailed(this ILogger logger, Exception error, long repositoryId);
}
