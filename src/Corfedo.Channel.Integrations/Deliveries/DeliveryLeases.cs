using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Channel.Integrations.Deliveries;

/// <summary>Whether a lease still holds its open delivery, and whether the delivery's conversation was deleted.</summary>
public enum DeliveryHold { Held = 0, Withdrawn = 1, Lost = 2 }

/// <summary>
/// Corfedo Work operations on delivery leases (<see cref="IntegrationDeliveryLeases"/>) inside the platform's EF transactions. A delivery is
/// due from the transaction that opens it until a lease holder ends it; ending and scheduling in one guarded transaction gives it back with its
/// domain state.
/// </summary>
public sealed class DeliveryLeases(LeaseOperations operations)
{
    /// <summary>
    /// Guards the lease, which locks the delivery until the transaction ends, and reads whether the delivery is still open and whether its
    /// conversation was deleted. A commit of the delivery's progress marks it, so Work's takeover count restarts.
    /// </summary>
    public async Task<DeliveryHold> GuardAsync(CorfedoDbContext db, Guid tenant, Lease<Guid> lease, CancellationToken cancellationToken,
        bool progressed = false)
    {
        try { await operations.GuardAsync(lease, db.Database.WorkTransaction(), progressed, cancellationToken); }
        catch (LeaseLostException) { return DeliveryHold.Lost; }
        var withdrawn = await db.IntegrationDeliveries.AsNoTracking()
            .Where(x => x.TenantId == tenant && x.RunId == lease.Key && x.State == IntegrationDeliveryState.Open)
            .Select(x => (bool?)(x.WithdrawnAt != null)).SingleOrDefaultAsync(cancellationToken);
        return withdrawn switch { null => DeliveryHold.Lost, true => DeliveryHold.Withdrawn, false => DeliveryHold.Held };
    }

    /// <summary>Ends a guarded lease with no attempt wanted; it clears a cancellation request.</summary>
    public async Task EndAsync(CorfedoDbContext db, Lease<Guid> lease, CancellationToken cancellationToken) =>
        await operations.EndAsync(lease, db.Database.WorkTransaction(), cancellationToken: cancellationToken);

    /// <summary>Makes a delivery due; the commit wakes the relays.</summary>
    public async Task ScheduleAsync(CorfedoDbContext db, Guid runId, Due due, CancellationToken cancellationToken) =>
        await operations.ScheduleAsync(db.Database.WorkTransaction(), IntegrationDeliveryLeases.Source, runId, due, cancellationToken: cancellationToken);

    /// <summary>
    /// Asks the holders of withdrawn deliveries to stop, which they see at their next renewal, and makes the deliveries due at once, so one
    /// waiting for its next attempt is claimed now and its claimant sees the request.
    /// </summary>
    public async Task WithdrawAsync(CorfedoDbContext db, IReadOnlyList<Guid> runIds, CancellationToken cancellationToken)
    {
        foreach (var runId in runIds)
        {
            await operations.RequestCancelAsync(db.Database.WorkTransaction(), IntegrationDeliveryLeases.Source, runId, cancellationToken);
            await operations.ScheduleAsync(db.Database.WorkTransaction(), IntegrationDeliveryLeases.Source, runId, Due.Now, cancellationToken: cancellationToken);
        }
    }
}
