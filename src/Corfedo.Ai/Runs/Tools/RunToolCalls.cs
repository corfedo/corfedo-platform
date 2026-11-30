using Corfedo.Contracts.Ai;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Runs.Tools;

/// <summary>
/// The tool invocations of runs as the thread and the run snapshot show them: in the order of the root agent's steps, with the model's
/// arguments shortened for display. A subagent's call belongs to the root step whose delegate call started that subagent.
/// </summary>
internal static class RunToolCalls
{
    /// <summary>Arguments shortened to <see cref="AiRunTool.MaximumArgumentsLength"/>, ending with an ellipsis when cut.</summary>
    public static string Shorten(string arguments) => arguments.Length > AiRunTool.MaximumArgumentsLength
        ? arguments[..(AiRunTool.MaximumArgumentsLength - 1)] + "…" : arguments;

    public static async Task<ILookup<Guid, AiRunTool>> ReadAsync(CorfedoDbContext db, IReadOnlyCollection<Guid> runs, CancellationToken cancellationToken)
    {
        var tools = await db.ToolInvocations.AsNoTracking().Where(x => runs.Contains(x.RunId)).OrderBy(x => x.StartedAt).ThenBy(x => x.StepNumber)
            .ThenBy(x => x.Ordinal).ToListAsync(cancellationToken);
        // Replayed calls at step 0 keep their invocation IDs, so only the calls of each run's own steps are read.
        var arguments = await db.AgentTranscript.AsNoTracking().OfType<TranscriptToolCall>().Where(x => runs.Contains(x.RunId) && x.StepNumber > 0)
            .Select(x => new { x.ToolInvocationId, Arguments = x.Arguments.Substring(0, AiRunTool.MaximumArgumentsLength + 1) })
            .ToDictionaryAsync(x => x.ToolInvocationId, x => x.Arguments, cancellationToken);
        var byId = tools.ToDictionary(x => x.ToolInvocationId);
        int RootStep(ToolInvocation tool)
        {
            while (tool.ParentInvocationId is { } parent && byId.TryGetValue(parent, out var delegated)) tool = delegated;
            return tool.StepNumber;
        }
        return tools.Select(x => (Tool: x, Step: RootStep(x))).OrderBy(x => x.Step).ToLookup(x => x.Tool.RunId, x => new AiRunTool
        {
            ToolInvocationId = x.Tool.ToolInvocationId, Name = x.Tool.Name, Kind = (AiRunToolKind)x.Tool.Kind, State = (AiRunToolState)x.Tool.State,
            ErrorCode = x.Tool.ErrorCode, ResultCount = x.Tool.ResultCount, StartedAt = x.Tool.StartedAt, CompletedAt = x.Tool.CompletedAt,
            Subagent = x.Tool.ParentInvocationId is not null, StepNumber = x.Step,
            Arguments = arguments.GetValueOrDefault(x.Tool.ToolInvocationId) is { } text ? Shorten(text) : null
        });
    }
}
