using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Channel.Integrations.Inbound.Inbox;
using Corfedo.Contracts.Integrations;
using Corfedo.Work;

namespace Corfedo.Channel.Integrations.Slack.SocketMode;

/// <summary>
/// Records a request that arrived on a Socket Mode connection (<see cref="IntegrationInbox.RecordAsync"/>), only while the connection's slot
/// lease is held and its app is ready with the app-level token it was opened with (<see cref="SlackSocketLeases.RequireAsync"/>); otherwise it
/// throws <see cref="SlackSocketLeaseLost"/> and records nothing. An installation operation, as every inbox record is. Returns whether the request was new.
/// </summary>
[Operation("integrations.slack_socket_requests.record", PlatformRole.Integrations)]
public sealed record RecordSlackSocketRequest : IInstallationOperation<bool>
{
    public required InboundRequest Request { get; init; }
    public required SlackSocketSlotLease Lease { get; init; }
    public required Guid Owner { get; init; }
    public required Guid AppTokenSecretId { get; init; }
}

public sealed class RecordSlackSocketRequestHandler(CorfedoDbContext db, IWorkSignals signals, TimeProvider time) : IOperationHandler<RecordSlackSocketRequest, bool>
{
    public async ValueTask<bool> Handle(RecordSlackSocketRequest request, CancellationToken cancellationToken) =>
        await IntegrationInbox.RecordAsync(db, signals, request.Request, time.GetUtcNow(), cancellationToken,
            (transaction, ct) => SlackSocketLeases.RequireAsync(transaction, request.Lease, request.Owner, request.AppTokenSecretId, ct));
}
