using Corfedo.Ai.Conversations;
using Corfedo.Ai.Execution.Leases;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;

namespace Corfedo.Ai.Execution.Tools;

/// <summary>
/// Assigns the ordinals of one tool result's evidence in the run's conversation before the result is sent: a thing returned earlier in the
/// conversation keeps its ordinal, a new thing gets the next one. Returns the ordinals in the order of <see cref="Items"/>, or null when the
/// run is no longer open. Assignments of one conversation serialize on its row; a thing whose result never commits keeps its ordinal.
/// </summary>
[Operation("ai.evidence.assign", PlatformRole.AiExecutor)]
public sealed record AssignEvidence : ITenantSystemOperation<IReadOnlyList<int>?>
{
    public Guid TenantId => Fence.TenantId;
    public required AgentFence Fence { get; init; }
    public required IReadOnlyList<EvidenceIdentity> Items { get; init; }

    public void Validate()
    {
        if (Items.Count is < 1 or > 1000) throw new OperationFailure(FailureCode.InvalidArgument, "Between 1 and 1000 evidence items are assigned at once.");
    }
}

public sealed class AssignEvidenceHandler(CorfedoDbContext db, AgentExecutionOptions options) : IOperationHandler<AssignEvidence, IReadOnlyList<int>?>
{
    public async ValueTask<IReadOnlyList<int>?> Handle(AssignEvidence request, CancellationToken cancellationToken) =>
        await EvidenceAssignment.AssignAsync(db, options.TransactionTimeout, request.Fence.TenantId, request.Fence.RunId, request.Items, cancellationToken);
}
