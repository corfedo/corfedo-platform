using Corfedo.Ai.Execution.Leases;
using Corfedo.Ai.Runs;
using Corfedo.Ai.Spending;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Execution.Admission;

// FinalCallSpent: the instance consumed its reserved final call and the call never committed a step, so it cannot call again.
// LimitReached: the actor or tenant reached a monthly spending limit. CostCapReached: the call's estimate would exceed the run's cost cap.
// Repair: the structured-output repair call is admitted; RepairUnavailable: the budget leaves no call for it.
public enum ModelCallDecision
{
    Normal = 0, Final = 1, FinalCallSpent = 2, RunStopped = 3, Lost = 4, LimitReached = 5, CostCapReached = 6, Repair = 7, RepairUnavailable = 8
}

public sealed record ModelCallAdmission
{
    public required ModelCallDecision Decision { get; init; }
    public Guid CallId { get; init; }
}

/// <summary>
/// Admits the instance's next model call. After cancellation and the deadline, the monthly spending limits apply to the committed spend,
/// then the run's cost cap to the committed and reserved cost plus the call's conservative estimate, then the call budget: a normal call
/// while the unreserved budget allows it, otherwise the instance's reserved final call. A repair call is admitted only where a normal call
/// would be, and never takes a final call. An admitted call reserves its estimate on the run.
/// </summary>
[Operation("ai.instances.admit_call", PlatformRole.AiExecutor)]
public sealed record AdmitModelCall : ITenantSystemOperation<ModelCallAdmission>
{
    public Guid TenantId => Fence.TenantId;
    public required AgentFence Fence { get; init; }
    // The step the call is for: one after the instance's last step in this attempt or, at the start of an attempt, its committed transcript.
    public required int StepNumber { get; init; }
    public required string Model { get; init; }
    public required Guid ProviderConnectionId { get; init; }
    public required long EstimatedInputTokens { get; init; }
    public required int MaximumOutputTokens { get; init; }
    // The call repairs a final answer that does not conform to the run's output schema.
    public bool Repair { get; init; }
}

public sealed class AdmitModelCallHandler(CorfedoDbContext db, AgentExecutionOptions options, AgentRunWork work, TimeProvider time)
    : IOperationHandler<AdmitModelCall, ModelCallAdmission>
{
    public async ValueTask<ModelCallAdmission> Handle(AdmitModelCall request, CancellationToken cancellationToken)
    {
        var fence = request.Fence;
        var now = time.GetUtcNow();
        await using var transaction = await RunTransitions.BeginAsync(db, options.TransactionTimeout, cancellationToken);
        var run = await RunTransitions.LockRunAsync(db, fence.TenantId, fence.RunId, cancellationToken);
        if (run is null || run.Terminal) return new() { Decision = ModelCallDecision.Lost };
        if (await work.GuardAsync(db, fence.TenantId, fence.Lease, cancellationToken) != AgentOwnership.Owned) return new() { Decision = ModelCallDecision.Lost };
        if (!run.Open) return new() { Decision = ModelCallDecision.RunStopped };

        if (await SpendingLimits.ReachedAsync(db, run.EffectiveActorId, SpendingLimits.Month(now), cancellationToken) is not null)
            return new() { Decision = ModelCallDecision.LimitReached };
        var tiers = await CallPricing.TiersAsync(db, request.ProviderConnectionId, request.Model, cancellationToken);
        var estimate = CallPricing.Estimate(tiers, request.EstimatedInputTokens, request.MaximumOutputTokens);
        if (run.CostCap is { } cap && run.CostCommitted + run.CostReserved + estimate > cap) return new() { Decision = ModelCallDecision.CostCapReached };

        // A normal call leaves every unfinished instance its reserved final call; otherwise this instance makes its own final call.
        ModelCallKind kind;
        var normal = run.ModelCallsAdmitted + 1 + run.FinalCallsReserved <= run.ModelCallBudget;
        if (request.Repair)
        {
            if (!normal) return new() { Decision = ModelCallDecision.RepairUnavailable };
            kind = ModelCallKind.Repair;
        }
        else if (normal) kind = ModelCallKind.Normal;
        else if (await RunTransitions.ConsumeReservationAsync(db, fence.TenantId, fence.RunId, fence.AgentInstanceId, cancellationToken))
            kind = ModelCallKind.Final;
        else return new() { Decision = ModelCallDecision.FinalCallSpent };
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE ai.runs SET "ModelCallsAdmitted" = "ModelCallsAdmitted" + 1, "CostReserved" = "CostReserved" + {estimate}
            WHERE "TenantId" = {fence.TenantId} AND "Id" = {fence.RunId}
            """, cancellationToken);
        var call = new ModelCall
        {
            CallId = Guid.NewGuid(), TenantId = fence.TenantId, RunId = fence.RunId, AgentInstanceId = fence.AgentInstanceId, AttemptNumber = fence.AttemptNumber,
            ExecutionVersion = fence.ExecutionVersion, StepNumber = request.StepNumber, Kind = kind, State = ModelCallState.Admitted, ProviderConnectionId = request.ProviderConnectionId,
            Model = request.Model, CostEstimate = estimate, AdmittedAt = now
        };
        db.ModelCalls.Add(call);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new()
        {
            Decision = kind switch { ModelCallKind.Final => ModelCallDecision.Final, ModelCallKind.Repair => ModelCallDecision.Repair, _ => ModelCallDecision.Normal },
            CallId = call.CallId
        };
    }
}
