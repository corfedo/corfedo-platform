using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Authorization;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Conversations;

/// <summary>
/// The completions of ended runs, read from what the runs stored: the answer is the committed text of the root agent's last step that wrote
/// any when no later root step called tools, and exists only for the completed outcomes; citations are the evidence the answer cites; usage
/// sums the runs' model calls.
/// </summary>
internal static class RunCompletions
{
    private static readonly AgentRunOutcome[] Answered =
        [AgentRunOutcome.Completed, AgentRunOutcome.CompletedBudgetLimited, AgentRunOutcome.CompletedTruncated, AgentRunOutcome.CompletedDeadlineLimited];

    public static async Task<IReadOnlyDictionary<Guid, AiRunCompletion>> ReadAsync(CorfedoDbContext db, IApplicationAccess access,
        IReadOnlyCollection<Guid> runs, CancellationToken cancellationToken)
    {
        var ended = await db.AgentRuns.AsNoTracking()
            .Where(x => runs.Contains(x.Id) && x.Outcome != null)
            .Select(x => new { x.Id, x.Outcome })
            .ToListAsync(cancellationToken);
        if (ended.Count == 0) return new Dictionary<Guid, AiRunCompletion>();
        Guid[] ids = [.. ended.Select(x => x.Id)];

        // The root agent's last step that wrote text, per run, and the last root step that called tools.
        var roots = db.AgentInstances.Where(x => ids.Contains(x.RunId) && x.ParentInvocationId == null).Select(x => x.AgentInstanceId);
        var texts = (await db.AgentTranscript.AsNoTracking().OfType<TranscriptAssistantText>()
                .Where(x => roots.Contains(x.AgentInstanceId) && x.StepNumber > 0 && x.Text.Length > 0)
                .OrderBy(x => x.Ordinal)
                .Select(x => new { x.RunId, x.StepNumber, x.Text })
                .ToListAsync(cancellationToken))
            .GroupBy(x => x.RunId)
            .ToDictionary(x => x.Key, x => x.GroupBy(y => y.StepNumber)
                .Select(y => (Step: y.Key, Text: string.Concat(y.Select(z => z.Text))))
                .MaxBy(y => y.Step));
        var toolSteps = await db.ToolInvocations.AsNoTracking()
            .Where(x => roots.Contains(x.AgentInstanceId))
            .GroupBy(x => x.RunId)
            .Select(x => new { RunId = x.Key, Step = x.Max(y => y.StepNumber) })
            .ToDictionaryAsync(x => x.RunId, x => x.Step, cancellationToken);

        var structured = await db.AgentRunCompositions.AsNoTracking()
            .Where(x => ids.Contains(x.RunId) && x.OutputSchema != null)
            .Select(x => x.RunId)
            .ToListAsync(cancellationToken);
        var usage = await db.ModelCalls.AsNoTracking()
            .Where(x => ids.Contains(x.RunId))
            .GroupBy(x => x.RunId)
            .Select(x => new
            {
                RunId = x.Key,
                InputTokens = x.Sum(y => y.InputTokens ?? 0),
                OutputTokens = x.Sum(y => y.OutputTokens ?? 0),
                CachedInputTokens = x.Sum(y => y.CacheReadTokens ?? 0),
                ModelCalls = x.Count(),
                Reported = x.Where(y => y.State == ModelCallState.Settled).Sum(y => y.Cost ?? 0),
                Estimated = x.Where(y => y.State == ModelCallState.Interrupted).Sum(y => y.CostEstimate)
            }).ToDictionaryAsync(x => x.RunId, cancellationToken);
        var citations = await RunEvidence.CitedAsync(db, access, ids, cancellationToken);

        return ended.ToDictionary(x => x.Id, x =>
        {
            var answer = texts.GetValueOrDefault(x.Id) is { Text: not null } last
                && last.Step > toolSteps.GetValueOrDefault(x.Id)
                && Answered.Contains(x.Outcome!.Value)
                ? last.Text : null;
            var calls = usage.GetValueOrDefault(x.Id);
            return new AiRunCompletion
            {
                Answer = answer,
                Structured = structured.Contains(x.Id),
                Citations = [.. citations[x.Id]],
                Usage = new()
                {
                    InputTokens = calls?.InputTokens ?? 0,
                    OutputTokens = calls?.OutputTokens ?? 0,
                    CachedInputTokens = calls?.CachedInputTokens ?? 0,
                    ModelCalls = calls?.ModelCalls ?? 0,
                    ReportedCost = calls?.Reported ?? 0,
                    EstimatedCost = calls?.Estimated ?? 0
                }
            };
        });
    }
}
