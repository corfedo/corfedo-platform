using Corfedo.Channel.Integrations.Sessions;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using IntegrationInboundKind = Corfedo.Contracts.Integrations.IntegrationInboundKind;
using IntegrationProviderKind = Corfedo.Contracts.Integrations.IntegrationProviderKind;

namespace Corfedo.Channel.Integrations.Inbound.Processing;

/// <summary>
/// A claimed request to process, with the time its processing started: when it entered the session it holds, or when it was received; null
/// while it waits for its session after an earlier request of its thread.
/// </summary>
public sealed record InboundClaim
{
    public required RecordedInboundRequest Request { get; init; }
    public required DateTimeOffset? ProcessingSince { get; init; }
}

/// <summary>A recorded request whose processing has not ended; null when it ended or no longer exists. An installation operation.</summary>
[Operation("integrations.inbound_requests.read", PlatformRole.Integrations)]
public sealed record ReadInboundRequest : IInstallationOperation<InboundClaim?>
{
    public required Guid InboundId { get; init; }
}

/// <summary>
/// Ends the processing of a held request with its lease in one guarded transaction: the request body is cleared and, when processing ended without a
/// result, the failure is recorded with its code; a recorded failure is kept. A request that waits for its session (<see cref="Waits"/>) keeps
/// its place and its body in the session's queue; one whose session was handed to it while the processing ended is due again. Any other end of
/// a request in a session's queue leaves the queue under the session's lock, and a free session is handed to its next waiting request or
/// deleted, so a request woken for its session that ends without entering it does not hold up the requests after it. False when the lease was
/// lost, which changes nothing. An installation operation.
/// </summary>
[Operation("integrations.inbound_requests.end", PlatformRole.Integrations)]
public sealed record EndInboundRequest : IInstallationOperation<bool>
{
    public required Lease<Guid> Lease { get; init; }
    public IntegrationInboundFailure? Failure { get; init; }
    public string? FailureCode { get; init; }
    /// <summary>The processing left the request waiting for its session (<see cref="EnterIntegrationSession"/>).</summary>
    public bool Waits { get; init; }

    public void Validate()
    {
        if (FailureCode is not null && Failure != IntegrationInboundFailure.ProcessingFailed)
            throw new ArgumentException("Only a processing that gave up records a code.", nameof(FailureCode));
        if (Waits && Failure is not null)
            throw new ArgumentException("A request that waits for its session has no failure.", nameof(Waits));
    }
}

public sealed class InboundRequestHandlers(CorfedoDbContext db, LeaseOperations leases)
    : IOperationHandler<ReadInboundRequest, InboundClaim?>, IOperationHandler<EndInboundRequest, bool>
{
    // The request's session belongs to its tenant, which processing does not bind; every part is bounded by the request. A request that waits
    // for its session reads its body from the session's queue.
    public async ValueTask<InboundClaim?> Handle(ReadInboundRequest request, CancellationToken cancellationToken)
    {
        var waiting = db.AcrossTenants(db.IntegrationSessionRequests);
        var sessions = db.AcrossTenants(db.IntegrationSessions);
        return await db.IntegrationInboundRecords.AsNoTracking()
            .Where(x => x.InboundId == request.InboundId && (x.Payload != null || waiting.Any(r => r.InboundId == x.InboundId)))
            .Select(x => new InboundClaim
            {
                ProcessingSince = waiting.Any(r => r.InboundId == x.InboundId) ? null
                    : sessions.Where(session => session.ActiveInboundId == x.InboundId).Select(session => session.ActivatedAt).FirstOrDefault()
                        ?? x.ReceivedAt,
                Request = new()
                {
                    InboundId = x.InboundId, AppId = x.AppId, Provider = (IntegrationProviderKind)x.Provider, Kind = (IntegrationInboundKind)x.Kind, TenantId = x.TenantId, InstallationId = x.InstallationId,
                    Payload = waiting.Where(r => r.InboundId == x.InboundId).Select(r => r.Payload).FirstOrDefault() ?? x.Payload!
                }
            }).SingleOrDefaultAsync(cancellationToken);
    }

    public async ValueTask<bool> Handle(EndInboundRequest request, CancellationToken cancellationToken)
    {
        request.Validate();
        var inboundId = request.Lease.Key;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // The session the request waits in is locked before its lease, in the order a session's handover locks the lease of its next request.
        var waited = await IntegrationSessionLocks.LockWaitedAsync(db, inboundId, cancellationToken);
        if (!await IntegrationSessionLocks.HeldAsync(db, leases, request.Lease, cancellationToken)) return false;
        await db.IntegrationInboundRecords.Where(x => x.InboundId == inboundId)
            .ExecuteUpdateAsync(x => x.SetProperty(r => r.Payload, (string?)null).SetProperty(r => r.Failure, r => request.Failure ?? r.Failure)
                .SetProperty(r => r.FailureCode, r => request.FailureCode ?? r.FailureCode), cancellationToken);
        await leases.EndAsync(request.Lease, db.Database.WorkTransaction(), cancellationToken: cancellationToken);
        if (waited is not null && request.Waits) await IntegrationSessionLocks.KeepWaitingAsync(db, leases, waited, inboundId, cancellationToken);
        else if (waited is not null) await IntegrationSessionLocks.LeaveQueueAsync(db, leases, waited, inboundId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
