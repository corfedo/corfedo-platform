using Corfedo.Ai.Journal;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Runs;

/// <summary>Whether a lease still owns its instance: <see cref="Ended"/> when the lease is valid but a run transition ended the instance.</summary>
internal enum AgentOwnership { Owned = 0, Lost = 1, Ended = 2 }

/// <summary>
/// The AI area's Corfedo Work operations inside a run's EF transactions: agent instance leases (<see cref="AgentInstanceLeases"/>), their due
/// times and stop requests, and the signal that wakes the run's journal readers. Each call runs in the caller's transaction after the run row
/// is locked, so it keeps the run, then instance lock order.
/// </summary>
public sealed class AgentRunWork(LeaseOperations operations, IWorkSignals signals)
{
    /// <summary>Wakes the readers of <paramref name="run"/>'s journal in every AI API process when the transaction commits.</summary>
    internal async Task WakeReadersAsync(CorfedoDbContext db, Guid run, CancellationToken cancellationToken) =>
        await signals.SendAsync(db.Database.WorkTransaction(), RunEventSignals.Topic, run.ToString(), cancellationToken);

    /// <summary>
    /// Guards the lease, which locks the instance until the transaction ends, and reads whether the instance is still running. A step commit
    /// marks progress, so Work's takeover count restarts with the domain's recovery count.
    /// </summary>
    internal async Task<AgentOwnership> GuardAsync(CorfedoDbContext db, Guid tenant, Lease<Guid> lease, CancellationToken cancellationToken,
        bool progressed = false)
    {
        try { await operations.GuardAsync(lease, db.Database.WorkTransaction(), progressed, cancellationToken); }
        catch (LeaseLostException) { return AgentOwnership.Lost; }
        var running = await db.Database.SqlQuery<bool>($"""
            SELECT "State" = {(int)AgentInstanceState.Running} AS "Value" FROM ai.agent_instances
            WHERE "TenantId" = {tenant} AND "AgentInstanceId" = {lease.Key}
            """).SingleAsync(cancellationToken);
        return running ? AgentOwnership.Owned : AgentOwnership.Ended;
    }

    /// <summary>
    /// Ends a guarded lease with no run wanted. It clears a cancellation request, so it follows the transaction's instance transitions; a due
    /// time scheduled after it makes the instance run again.
    /// </summary>
    internal async Task EndAsync(CorfedoDbContext db, Lease<Guid> lease, CancellationToken cancellationToken) =>
        await operations.EndAsync(lease, db.Database.WorkTransaction(), cancellationToken: cancellationToken);

    /// <summary>Makes a saved instance due; the commit wakes the executors.</summary>
    internal async Task ScheduleAsync(CorfedoDbContext db, Guid instance, Due due, CancellationToken cancellationToken) =>
        await operations.ScheduleAsync(db.Database.WorkTransaction(), AgentInstanceLeases.Source, instance, due, cancellationToken: cancellationToken);

    /// <summary>
    /// Clears the due times of instances a transition ended and asks the holders of those that were running to stop, which cancels their runs'
    /// tokens at their next renewal. A holder does not ask for its own instance: ending its lease clears both.
    /// </summary>
    internal async Task StopAsync(CorfedoDbContext db, Guid tenant, Guid[] ended, Guid[] running, CancellationToken cancellationToken)
    {
        if (ended.Length > 0)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE ai.agent_instances SET "DueAt" = NULL WHERE "TenantId" = {tenant} AND "AgentInstanceId" = ANY({ended}) AND "DueAt" IS NOT NULL
                """, cancellationToken);
        foreach (var instance in running)
            await operations.RequestCancelAsync(db.Database.WorkTransaction(), AgentInstanceLeases.Source, instance, cancellationToken);
    }
}
