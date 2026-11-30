using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Runs;

/// <summary>The budgets a run freezes: the profile's, lowered by the run request.</summary>
internal sealed record RunBudgets
{
    public required int ModelCallBudget { get; init; }
    public required int ToolCallsPerResponse { get; init; }
    public required int ScriptCallsPerRun { get; init; }
    public required int OutputTokensPerCall { get; init; }
    public required int DeadlineSeconds { get; init; }
    public decimal? CostCap { get; init; }
    public required int MaximumDepth { get; init; }
    public required int MaximumFanOut { get; init; }

    /// <summary>A requested value above the profile's is rejected.</summary>
    public static RunBudgets For(AgentProfileSettings profile, AiRunLimits? limits)
    {
        static int Lower(int ceiling, int? requested, string name) => requested is not { } value ? ceiling
            : value <= ceiling ? value : throw new OperationFailure(FailureCode.InvalidArgument, $"The {name} exceeds the profile's.");
        var cap = limits?.CostCap is not { } requested ? profile.CostCap
            : profile.CostCap is null || requested <= profile.CostCap ? requested
            : throw new OperationFailure(FailureCode.InvalidArgument, "The cost cap exceeds the profile's.");
        return new()
        {
            ModelCallBudget = Lower(profile.ModelCallBudget, limits?.ModelCallBudget, "model call budget"),
            ToolCallsPerResponse = Lower(profile.ToolCallsPerResponse, limits?.ToolCallsPerResponse, "tool call limit per response"),
            ScriptCallsPerRun = Lower(profile.ScriptCallsPerRun, limits?.ScriptCallsPerRun, "script call limit per run"),
            OutputTokensPerCall = Lower(profile.OutputTokensPerCall, limits?.OutputTokensPerCall, "output token limit per call"),
            DeadlineSeconds = Lower(profile.RunDeadlineSeconds, limits?.DeadlineSeconds, "deadline"), CostCap = cap,
            MaximumDepth = Lower(profile.MaximumDepth, limits?.MaximumSubagentDepth, "subagent depth"),
            MaximumFanOut = Lower(profile.MaximumFanOut, limits?.MaximumSubagentFanOut, "subagent fan-out")
        };
    }
}
