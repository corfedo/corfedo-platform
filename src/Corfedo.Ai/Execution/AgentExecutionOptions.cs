using Corfedo.Contracts.Configuration;

namespace Corfedo.Ai.Execution;

/// <summary>Lease, capacity, writer and recovery settings of the agent executor.</summary>
public sealed record AgentExecutionOptions : ISettings
{
    public static string Section => "Ai:Execution";

    public static readonly TimeSpan MaximumClientToolWait = TimeSpan.FromHours(1);

    // Corfedo Work renews the lease every third of it.
    public TimeSpan Lease { get; init; } = TimeSpan.FromSeconds(60);
    // Instances one executor holds at once; further due instances wait for a free slot or another executor.
    public int Capacity { get; init; } = 64;
    // Database lock and statement timeouts of executor transactions; shorter than the renewal interval, a third of the lease.
    public TimeSpan TransactionTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public int MaximumConsecutiveRecoveries { get; init; } = 3;
    // Delay before an instance runs again after its first consecutive recovery, a takeover or a failed attempt; it doubles with each further one.
    public TimeSpan RecoveryBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan DeltaFlush { get; init; } = TimeSpan.FromMilliseconds(200);
    public int DeltaFlushBytes { get; init; } = 8 * 1024;
    public int WriterQueueLength { get; init; } = 64;
    // Tool calls of one response at a time; their reads are admitted under the run's actor (Search:Reads per-actor places).
    public int ToolConcurrency { get; init; } = 4;
    // How long a client tool call waits for the caller's result, and a delegate call for its subagent; the instance's and the run's
    // deadlines can end a wait earlier.
    public TimeSpan ClientToolWait { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan SubagentWait { get; init; } = TimeSpan.FromMinutes(10);

    public void Validate()
    {
        if (Lease < TimeSpan.FromSeconds(3) || Capacity < 1 || TransactionTimeout < TimeSpan.FromMilliseconds(100)
            || TransactionTimeout >= Lease / 3 || MaximumConsecutiveRecoveries is < 1 or > 10
            || RecoveryBackoff < TimeSpan.Zero || RecoveryBackoff > TimeSpan.FromSeconds(60) || DeltaFlush < TimeSpan.FromMilliseconds(1)
            || DeltaFlushBytes < 1 || WriterQueueLength < 1 || ToolConcurrency < 1
            || ClientToolWait < TimeSpan.FromSeconds(1) || ClientToolWait > MaximumClientToolWait || SubagentWait < TimeSpan.FromSeconds(1))
            throw new InvalidOperationException(
                "AI execution needs a lease of at least 3 seconds, transaction timeouts below a third of the lease, a client tool wait of at most an hour and positive bounds.");
    }
}
