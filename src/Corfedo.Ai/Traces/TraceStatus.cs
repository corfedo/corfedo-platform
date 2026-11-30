using Corfedo.Contracts.Ai;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Traces;

/// <summary>
/// The trace status of each record: a run in progress is running while any instance runs, then queued, then waiting. An attempt that ended
/// to wait for results is completed; its instance, tool calls and waits show the waiting.
/// </summary>
internal static class TraceStatus
{
    public static AiTraceStatus Of(AgentRunOutcome? outcome, bool running, bool runnable, bool awaiting) => outcome switch
    {
        null => running ? AiTraceStatus.Running : runnable ? AiTraceStatus.Queued : awaiting ? AiTraceStatus.Waiting : AiTraceStatus.Running,
        AgentRunOutcome.Cancelled => AiTraceStatus.Cancelled,
        <= AgentRunOutcome.CompletedDeadlineLimited => AiTraceStatus.Completed,
        _ => AiTraceStatus.Failed
    };

    public static AiTraceStatus Of(AgentInstanceState state) => state switch
    {
        AgentInstanceState.Runnable => AiTraceStatus.Queued,
        AgentInstanceState.Running => AiTraceStatus.Running,
        AgentInstanceState.Awaiting => AiTraceStatus.Waiting,
        AgentInstanceState.Completed => AiTraceStatus.Completed,
        AgentInstanceState.Cancelled => AiTraceStatus.Cancelled,
        AgentInstanceState.TimedOut => AiTraceStatus.TimedOut,
        _ => AiTraceStatus.Failed
    };

    public static AiTraceStatus Of(AgentAttemptOutcome? outcome) => outcome switch
    {
        null => AiTraceStatus.Running,
        AgentAttemptOutcome.Completed or AgentAttemptOutcome.Awaiting => AiTraceStatus.Completed,
        AgentAttemptOutcome.Cancelled => AiTraceStatus.Cancelled,
        AgentAttemptOutcome.Interrupted => AiTraceStatus.Interrupted,
        _ => AiTraceStatus.Failed
    };

    public static AiTraceStatus Of(ModelCallState state) => state switch
    {
        ModelCallState.Admitted => AiTraceStatus.Running,
        ModelCallState.Settled => AiTraceStatus.Completed,
        _ => AiTraceStatus.Interrupted
    };

    public static AiTraceStatus Of(ToolInvocationState state, bool waiting) => state switch
    {
        ToolInvocationState.Started => waiting ? AiTraceStatus.Waiting : AiTraceStatus.Running,
        ToolInvocationState.Completed => AiTraceStatus.Completed,
        _ => AiTraceStatus.Failed
    };

    public static AiTraceStatus Of(AgentWaitOutcome? outcome) => outcome switch
    {
        null => AiTraceStatus.Waiting,
        AgentWaitOutcome.Result => AiTraceStatus.Completed,
        AgentWaitOutcome.TimedOut => AiTraceStatus.TimedOut,
        AgentWaitOutcome.Cancelled => AiTraceStatus.Cancelled,
        _ => AiTraceStatus.Failed
    };
}
