using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Context;
using Corfedo.Work;

namespace Corfedo.Channel.Integrations.Inbound.Inbox;

/// <summary>Records a request that reached a request URL of the webhooks role (<see cref="IntegrationInbox.RecordAsync"/>).</summary>
public sealed class RecordInboundRequestHandler(CorfedoDbContext db, IWorkSignals signals, TimeProvider time) : IOperationHandler<RecordInboundRequest, bool>
{
    public async ValueTask<bool> Handle(RecordInboundRequest request, CancellationToken cancellationToken) =>
        await IntegrationInbox.RecordAsync(db, signals, request.Request, time.GetUtcNow(), cancellationToken);
}
