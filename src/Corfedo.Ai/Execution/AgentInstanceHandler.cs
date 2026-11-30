using Corfedo.Ai.Execution.Claims;
using Corfedo.Ai.Execution.Loop;
using Corfedo.Runtime.Execution;
using Corfedo.Work;

namespace Corfedo.Ai.Execution;

/// <summary>
/// Runs a claimed agent instance: the first guarded transaction (<see cref="ClaimAgentInstance"/>) starts its attempt, then the instance's
/// loop runs with the hold's token. Executors keep no authoritative state: an instance whose holder is lost stays due and is taken over once
/// its lease expires, and stopping the host releases every running instance for another executor.
/// </summary>
public sealed class AgentInstanceHandler(OperationInvoker invoker, AgentLoop loop) : ILeaseHandler<Guid>
{
    public async ValueTask RunAsync(LeaseRun<Guid> run, CancellationToken cancellationToken)
    {
        var tenant = Guid.Parse(run.Partition!);
        // A claim whose instance was asked to stop starts with its token cancelled; its first transaction still runs and ends the instance,
        // bounded by the transaction timeout.
        var claiming = run.Hold.StopReason == LeaseStopReason.CancelRequested ? CancellationToken.None : cancellationToken;
        var claim = await invoker.InvokeSystemAsync(new ClaimAgentInstance { TenantId = tenant, Lease = run.Lease }, claiming);
        if (claim is not null) await loop.RunAsync(claim, run.Hold);
    }

    // The source sets no maximum takeovers: the recovery count is the domain's, and the first guarded transaction applies it.
    public ValueTask ExhaustedAsync(LeaseRun<Guid> run, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Agent instances are never exhausted by Corfedo Work.");
}
