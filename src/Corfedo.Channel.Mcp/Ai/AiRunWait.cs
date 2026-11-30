using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;

namespace Corfedo.Channel.Mcp.Ai;

/// <summary>
/// Follows one run's journal for a waiting MCP request until the run ends, while the credential is valid, at most the maximum stream
/// lifetime, and while its client connection stays current. Every tool the run starts, at any depth, is reported.
/// </summary>
internal static class AiRunWait
{
    /// <summary>Completes when the run has ended: its terminal event or snapshot, or the end of its watch, which ends only after the run.</summary>
    public static async Task FollowAsync(IGateway gateway, ClientStreamAdmission admission, InvocationLifetimeOptions lifetime, TimeProvider time,
        Guid run, long after, Func<ValueTask> toolStarted, CancellationToken cancellationToken)
    {
        await foreach (var frame in ChannelStream.RunAsync(admission.Authority, lifetime, time,
            ct => AgentRunWatchResumption.FollowAsync(gateway, new WatchAgentRunRequest { RunId = run, AfterSequence = after }, admission.Authority, time, ct),
            admission.CurrentAsync, cancellationToken))
        {
            if (frame.Snapshot is { Status: AiRunStatus.Terminal }) return;
            if (frame.Event is not { } item) continue;
            if (item.Kind == "run_completed") return;
            if (item.Kind == "tool_started") await toolStarted();
        }
    }
}
