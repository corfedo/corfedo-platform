using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Runs.Tools;

/// <summary>
/// Accepts the caller's results of client tool calls of one run, in one transaction under the run's lock. The run is resolved from the calls:
/// a call is found only as a client wait of one of the actor's runs started on the caller's connection, in the named conversation or run, so
/// any other call is not disclosed; found calls of more than one run reject the request. Each result is accepted while its wait is open and its
/// deadline has not passed: it is stored as client-provided, enters the waiting instance's transcript as the call's result, and the resolution
/// of the instance's last open wait makes it due. A wait resolves once, so a result racing the wait's expiry either resolves it or finds it
/// expired.
/// </summary>
public sealed class SubmitClientToolResultsHandler(CorfedoDbContext db, ICurrentActor invocation, RunProvenance provenance, TimeProvider time,
    AgentRunWork work) : IOperationHandler<SubmitClientToolResultsRequest, SubmitClientToolResultsResponse>
{
    private static readonly TimeSpan TransactionTimeout = TimeSpan.FromSeconds(5);

    private sealed class LockedWait
    {
        public Guid WaitId { get; set; }
        public Guid ToolInvocationId { get; set; }
        public AgentWaitState State { get; set; }
        public AgentWaitOutcome? Outcome { get; set; }
        public byte[]? ResultHash { get; set; }
        public bool Expired { get; set; }
    }

    public async ValueTask<SubmitClientToolResultsResponse> Handle(SubmitClientToolResultsRequest request, CancellationToken cancellationToken)
    {
        var (tenant, actor, continuity) = (invocation.TenantId, invocation.ActorId, provenance.ContinuityId);
        var calls = request.Results.Select(x => x.ToolInvocationId).ToArray();
        var runs = await db.AgentWaits.OfType<ClientToolWait>().AsNoTracking().Where(x => calls.Contains(x.ToolInvocationId))
            .Join(db.AgentRuns, x => x.RunId, x => x.Id, (wait, run) => run)
            .Where(x => x.EffectiveActorId == actor && x.ContinuityId == continuity
                && (request.RunId == null || x.Id == request.RunId) && (request.ConversationId == null || x.ConversationId == request.ConversationId))
            .Select(x => x.Id).Distinct().ToListAsync(cancellationToken);
        if (runs.Count > 1) throw new OperationFailure(FailureCode.InvalidArgument, "Client tool results of one request belong to one run.");
        if (runs is not [var runId]) return Outcomes(null, request, _ => SubmitClientToolResultOutcome.NotFound);

        await using var transaction = await RunTransitions.BeginAsync(db, TransactionTimeout, cancellationToken);
        var run = await RunTransitions.LockRunAsync(db, tenant, runId, cancellationToken) ?? throw new InvalidOperationException("The run disappeared.");
        var waits = (await db.Database.SqlQuery<LockedWait>($"""
            SELECT "WaitId", "ToolInvocationId", "State", "Outcome", "ResultHash", "Deadline" <= clock_timestamp() AS "Expired" FROM ai.waits
            WHERE "TenantId" = {tenant} AND "RunId" = {runId} AND "ToolInvocationId" = ANY({calls}) AND "Kind" = {RunWaits.ClientKind}
            ORDER BY "WaitId" FOR UPDATE
            """).ToListAsync(cancellationToken)).ToDictionary(x => x.ToolInvocationId);
        var now = time.GetUtcNow();
        var outcomes = new Dictionary<Guid, SubmitClientToolResultOutcome>();
        foreach (var result in request.Results)
            outcomes[result.ToolInvocationId] = waits.TryGetValue(result.ToolInvocationId, out var wait)
                ? await SubmitAsync(tenant, runId, run.Open, wait, result, now, cancellationToken) : SubmitClientToolResultOutcome.NotFound;
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Outcomes(runId, request, call => outcomes[call]);
    }

    private async Task<SubmitClientToolResultOutcome> SubmitAsync(Guid tenant, Guid run, bool open, LockedWait wait, AiClientToolResult result,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!Valid(result.Result)) return SubmitClientToolResultOutcome.Invalid;
        var hash = Hash(result);
        if (wait.State == AgentWaitState.Resolved)
            return wait.Outcome switch
            {
                AgentWaitOutcome.Result => wait.ResultHash is { } stored && CryptographicOperations.FixedTimeEquals(stored, hash)
                    ? SubmitClientToolResultOutcome.AlreadyResolved : SubmitClientToolResultOutcome.Conflict,
                AgentWaitOutcome.TimedOut => SubmitClientToolResultOutcome.Expired,
                AgentWaitOutcome.Cancelled => SubmitClientToolResultOutcome.Cancelled,
                _ => SubmitClientToolResultOutcome.Conflict
            };
        // An open wait past its deadline is expired by the recovery sweep.
        if (wait.Expired) return SubmitClientToolResultOutcome.Expired;
        if (!open) return SubmitClientToolResultOutcome.Cancelled;
        await RunWaits.ResolveAsync(db, work, tenant, run, wait.WaitId, AgentWaitOutcome.Result, result.Result,
            result.IsError ? RunWaits.ClientError : null, now, cancellationToken, result.Result, hash);
        return SubmitClientToolResultOutcome.Accepted;
    }

    private static SubmitClientToolResultsResponse Outcomes(Guid? run, SubmitClientToolResultsRequest request, Func<Guid, SubmitClientToolResultOutcome> outcome) =>
        new() { RunId = run, Outcomes = [.. request.Results.Select(x => new AiClientToolResultOutcome { ToolInvocationId = x.ToolInvocationId, Outcome = outcome(x.ToolInvocationId) })] };

    private static bool Valid(string result)
    {
        if (Encoding.UTF8.GetByteCount(result) > AiClientToolResult.MaximumResultBytes) return false;
        try
        {
            using var document = JsonDocument.Parse(result);
            return true;
        }
        catch (JsonException) { return false; }
    }

    // The SHA-256 of the error flag and the result's UTF-8, so an error result never matches a successful one with the same text.
    private static byte[] Hash(AiClientToolResult result) =>
        SHA256.HashData([result.IsError ? (byte)1 : (byte)0, .. Encoding.UTF8.GetBytes(result.Result)]);
}
