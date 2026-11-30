using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Corfedo.Ai.Prompts;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Context;

/// <summary>Estimated tokens of replayed history beyond which a new run clears it, and down to which it clears.</summary>
internal sealed record ReplayBudget
{
    public required long High { get; init; }
    public required long Low { get; init; }
}

/// <summary>
/// The earlier runs of a conversation as a new run replays them: native transcript entries, which start the new root's transcript at step 0
/// before its run context and message. For each earlier message its latest run is replayed: its run context and message, each step's
/// reasoning, text and tool calls with their results, and the answer; a run that ended without an answer is followed by a note. Steps without
/// calls other than the answer are left out.
/// <para>
/// Before any clearing, each run is made compatible with the new run. Calls without a result are left out, since providers reject a call
/// without its result. Calls to tools the new run does not offer are left out as a policy, since provider acceptance of them is unverified.
/// A step that loses a call loses its reasoning, and one that loses every call is left out.
/// </para>
/// <para>
/// A new run starts with the replay its previous run started with, unchanged, followed by that run with its results raw, while the total
/// stays within the high watermark, so consecutive runs send the same prefix. Beyond it, or when the previous replay holds a call to a tool
/// the new run does not offer, the replay is built again from the earlier runs and cleared in stages, cheapest loss first, until it is within
/// the low watermark: oldest run first, the results of runs before the latest earlier run become placeholders naming the citation keys they
/// returned; the latest earlier run's results above 4,000 tokens, then its delegation results above 16,000 tokens, become placeholders; then,
/// oldest run first, each run's tool steps are removed, its answer is shortened to 8,000 tokens (start kept), its message is shortened to
/// 4,000 tokens (start and end kept), and last the run is dropped. Sizes are UTF-8 bytes ÷ 3.5.
/// </para>
/// </summary>
internal static class ConversationReplay
{
    private const int MaximumResultTokens = 4_000, MaximumDelegationTokens = 16_000, MaximumAnswerTokens = 8_000, MaximumMessageTokens = 4_000;
    private const double BytesPerToken = 3.5;

    // Outcomes whose run has an answer: the root's committed text.
    private static readonly AgentRunOutcome[] Answered =
    [
        AgentRunOutcome.Completed, AgentRunOutcome.CompletedBudgetLimited, AgentRunOutcome.CompletedTruncated, AgentRunOutcome.CompletedDeadlineLimited
    ];

    private sealed record Step
    {
        // Reasoning, text and calls in response order.
        public required IReadOnlyList<AgentTranscriptEntry> Content { get; init; }
        // In call order.
        public required IReadOnlyList<TranscriptToolResult> Results { get; init; }
    }

    private sealed class Run
    {
        public required IReadOnlyList<AgentTranscriptEntry> Opening { get; init; }
        public required IReadOnlyList<Step> Steps { get; init; }
        public required IReadOnlyList<AgentTranscriptEntry> Answer { get; init; }
        public string? Note { get; init; }
        public bool ClearAll { get; set; }
        public bool ClearLarge { get; set; }
        public bool ClearLargeDelegations { get; set; }
        public bool StepsRemoved { get; set; }
        public bool AnswerShortened { get; set; }
        public bool MessageShortened { get; set; }
        public bool Dropped { get; set; }
    }

    /// <summary>The entries replaying the runs of messages before <paramref name="beforeOrdinal"/>, without instance, ordinal or time.</summary>
    public static async Task<IReadOnlyList<AgentTranscriptEntry>> BuildAsync(CorfedoDbContext db, Guid conversation, int beforeOrdinal,
        IReadOnlySet<string> tools, ReplayBudget budget, CancellationToken cancellationToken)
    {
        var runs = await (from message in db.ConversationMessages.AsNoTracking()
                          where message.ConversationId == conversation && message.Ordinal < beforeOrdinal
                          let run = db.AgentRuns.Where(x => x.MessageId == message.MessageId).OrderByDescending(x => x.CreatedAt).FirstOrDefault()
                          where run != null
                          orderby message.Ordinal
                          select new { run.Id, run.Outcome }).ToListAsync(cancellationToken);
        if (runs.Count == 0) return [];
        var placeholders = await PlaceholdersAsync(db, conversation, cancellationToken);
        return await ReplayAsync([.. runs.Select(x => x.Outcome)], index => TranscriptAsync(db, runs[index].Id, cancellationToken), tools, placeholders,
            budget);
    }

    /// <summary>
    /// The replay of earlier runs, oldest first, given their outcomes, a reader of each run's root transcript, the placeholder item list of
    /// each tool invocation that returned citation keys, the tools the new run offers and the budget.
    /// </summary>
    public static async Task<IReadOnlyList<AgentTranscriptEntry>> ReplayAsync(IReadOnlyList<AgentRunOutcome?> outcomes,
        Func<int, Task<List<AgentTranscriptEntry>>> transcripts, IReadOnlySet<string> tools, IReadOnlyDictionary<Guid, string> placeholders,
        ReplayBudget budget)
    {
        // The previous run's own replay, unchanged, followed by that run.
        var transcript = await transcripts(outcomes.Count - 1);
        var start = OwnStart(transcript);
        var latest = Parse(transcript.Skip(start), outcomes[^1], tools);
        if (transcript.Take(start).OfType<TranscriptToolCall>().All(x => tools.Contains(x.ToolName)))
        {
            List<AgentTranscriptEntry> extended = [.. transcript.Take(start).Select(TranscriptEntries.Copy), .. Render(latest, placeholders)];
            if (Size(extended) <= budget.High) return extended;
        }

        List<Run> parsed = [];
        for (var index = 0; index < outcomes.Count - 1; index++)
        {
            var entries = await transcripts(index);
            parsed.Add(Parse(entries.Skip(OwnStart(entries)), outcomes[index], tools));
        }
        parsed.Add(latest);
        var sizes = parsed.Select(x => Size(Render(x, placeholders))).ToArray();
        foreach (var (index, clear) in Stages(parsed.Count))
        {
            if (sizes.Sum() <= budget.Low) break;
            clear(parsed[index]);
            sizes[index] = Size(Render(parsed[index], placeholders));
        }
        return [.. parsed.SelectMany(x => Render(x, placeholders))];
    }

    // The clearing steps in order: each names the run it changes, by position, oldest first.
    private static IEnumerable<(int Index, Action<Run> Clear)> Stages(int count)
    {
        for (var index = 0; index < count - 1; index++) yield return (index, x => x.ClearAll = true);
        yield return (count - 1, x => x.ClearLarge = true);
        yield return (count - 1, x => x.ClearLargeDelegations = true);
        Action<Run>[] stages = [x => x.StepsRemoved = true, x => x.AnswerShortened = true, x => x.MessageShortened = true, x => x.Dropped = true];
        foreach (var stage in stages)
            for (var index = 0; index < count; index++) yield return (index, stage);
    }

    private static async Task<List<AgentTranscriptEntry>> TranscriptAsync(CorfedoDbContext db, Guid run, CancellationToken cancellationToken)
    {
        var root = await db.AgentInstances.AsNoTracking().Where(x => x.RunId == run && x.ParentInvocationId == null).Select(x => x.AgentInstanceId)
            .SingleAsync(cancellationToken);
        return await db.AgentTranscript.AsNoTracking().Where(x => x.AgentInstanceId == root).OrderBy(x => x.Ordinal).ToListAsync(cancellationToken);
    }

    // A run's own entries start with its run context; the replay of the runs before it precedes them.
    private static int OwnStart(IReadOnlyList<AgentTranscriptEntry> transcript)
    {
        for (var index = transcript.Count - 1; index >= 0; index--)
            if (transcript[index] is TranscriptRuntimeNote { StepNumber: 0 } note && note.Text.StartsWith(RunContextNote.Element, StringComparison.Ordinal))
                return index;
        return 0;
    }

    private static Run Parse(IEnumerable<AgentTranscriptEntry> own, AgentRunOutcome? outcome, IReadOnlySet<string> tools)
    {
        var entries = own.ToArray();
        var results = entries.OfType<TranscriptToolResult>().GroupBy(x => x.ToolInvocationId).ToDictionary(x => x.Key, x => x.Last());
        var steps = entries.Where(x => x.StepNumber > 0 && x is TranscriptReasoning or TranscriptAssistantText or TranscriptToolCall)
            .GroupBy(x => x.StepNumber).ToArray();
        List<Step> kept = [];
        foreach (var step in steps)
        {
            var calls = step.OfType<TranscriptToolCall>().ToArray();
            var replayed = calls.Where(x => results.ContainsKey(x.ToolInvocationId) && tools.Contains(x.ToolName)).ToHashSet();
            if (replayed.Count == 0) continue;
            kept.Add(new()
            {
                Content = [.. step.Where(x => x is TranscriptToolCall call ? replayed.Contains(call)
                    : x is not TranscriptReasoning || replayed.Count == calls.Length)],
                Results = [.. calls.Where(replayed.Contains).Select(x => results[x.ToolInvocationId])]
            });
        }
        var answered = outcome is { } ended && Answered.Contains(ended);
        var last = steps.LastOrDefault();
        var answer = answered && last is not null && !last.OfType<TranscriptToolCall>().Any()
            ? last.Where(x => x is not TranscriptAssistantText { Text.Length: 0 }).ToArray() : [];
        return new()
        {
            Opening = [.. entries.Where(x => x.StepNumber == 0 && x is TranscriptRuntimeNote or TranscriptUserInput)], Steps = kept, Answer = answer,
            Note = answered ? null : PromptXml.Write(new XElement("runtime_note",
                $"This request ended without an answer ({(outcome is { } o ? JsonNamingPolicy.SnakeCaseLower.ConvertName(o.ToString()) : "unfinished")})."))
        };
    }

    private static List<AgentTranscriptEntry> Render(Run run, IReadOnlyDictionary<Guid, string> placeholders)
    {
        if (run.Dropped) return [];
        List<AgentTranscriptEntry> entries = [.. run.Opening.Select(x => x is TranscriptUserInput input && run.MessageShortened
            ? new TranscriptUserInput { Text = Shorten(input.Text, MaximumMessageTokens, keepEnd: true) } : TranscriptEntries.Copy(x))];
        if (!run.StepsRemoved)
            foreach (var step in run.Steps)
            {
                entries.AddRange(step.Content.Select(TranscriptEntries.Copy));
                var names = step.Content.OfType<TranscriptToolCall>().ToDictionary(x => x.ToolInvocationId, x => x.ToolName);
                foreach (var result in step.Results)
                {
                    var tokens = Size([result]);
                    var cleared = run.ClearAll || (names[result.ToolInvocationId] == CoreTools.Delegate
                        ? run.ClearLargeDelegations && tokens > MaximumDelegationTokens : run.ClearLarge && tokens > MaximumResultTokens);
                    entries.Add(cleared
                        ? new TranscriptToolResult
                        {
                            ToolInvocationId = result.ToolInvocationId, Content = Placeholder(placeholders, result.ToolInvocationId), IsError = result.IsError
                        }
                        : TranscriptEntries.Copy(result));
                }
            }
        if (run.AnswerShortened)
        {
            entries.AddRange(run.Answer.OfType<TranscriptReasoning>().Select(TranscriptEntries.Copy));
            var text = string.Concat(run.Answer.OfType<TranscriptAssistantText>().Select(x => x.Text));
            if (text.Length > 0) entries.Add(new TranscriptAssistantText { Text = Shorten(text, MaximumAnswerTokens, keepEnd: false) });
        }
        else entries.AddRange(run.Answer.Select(TranscriptEntries.Copy));
        if (run.Note is { } note) entries.Add(new TranscriptRuntimeNote { Text = note });
        return entries;
    }

    // The keys each call returned, in result order, as the placeholder names them.
    private static async Task<Dictionary<Guid, string>> PlaceholdersAsync(CorfedoDbContext db, Guid conversation, CancellationToken cancellationToken)
    {
        var returned = await (from occurrence in db.EvidenceOccurrences.AsNoTracking()
                              join evidence in db.ConversationEvidence.AsNoTracking()
                                  on new { occurrence.ConversationId, occurrence.Ordinal } equals new { evidence.ConversationId, evidence.Ordinal }
                              where occurrence.ConversationId == conversation
                              orderby occurrence.Rank, occurrence.Ordinal
                              select new { occurrence.ToolInvocationId, evidence.Ordinal, evidence.Kind, evidence.RepositoryId, evidence.Path, evidence.Advisory,
                                  evidence.FindingId })
            .ToListAsync(cancellationToken);
        var names = await CanonicalNames.ReadAsync(db, returned.Where(x => x.RepositoryId is not null).Select(x => x.RepositoryId!.Value), cancellationToken);
        return returned.GroupBy(x => x.ToolInvocationId).ToDictionary(x => x.Key, x => string.Join(", ",
            x.Select(item => Item(item.Ordinal, item.Kind, item.RepositoryId is { } repository ? names.GetValueOrDefault(repository, RemovedRepository) : null,
                item.Path, item.Advisory, item.FindingId))));
    }

    private const string RemovedRepository = "a removed repository";

    /// <summary>
    /// One returned item as a placeholder names it, with the repository's canonical name: <c>c12 github.com/corfedo/corfedo-platform
    /// src/…/DpopAdmission.cs</c>; a directory ends with a slash, a finding is <c>c13 github.com/acme/api finding 193</c> and an advisory
    /// <c>c14 advisory GHSA-xxxx-xxxx-xxxx</c>.
    /// </summary>
    public static string Item(int ordinal, EvidenceKind kind, string? repository, string? path, string? advisory = null, long? finding = null) =>
        kind == EvidenceKind.Advisory ? FormattableString.Invariant($"c{ordinal} advisory {advisory}")
        : FormattableString.Invariant($"c{ordinal} {repository}") + kind switch
        {
            EvidenceKind.Source => " " + ShortPath(path ?? ""),
            EvidenceKind.Directory => " " + ShortPath(path ?? "") + "/",
            EvidenceKind.Finding => FormattableString.Invariant($" finding {finding}"),
            _ => ""
        };

    private static string Placeholder(IReadOnlyDictionary<Guid, string> placeholders, Guid invocation) =>
        placeholders.TryGetValue(invocation, out var items)
            ? $"Result cleared to save context; it returned {items}. Repeat the call to see it."
            : "Result cleared to save context. Repeat the call to see it.";

    // A path of more than three segments keeps its first and last: src/…/DpopAdmission.cs.
    private static string ShortPath(string path)
    {
        var segments = path.Split('/');
        return segments.Length > 3 ? $"{segments[0]}/…/{segments[^1]}" : path;
    }

    private static string Shorten(string text, int tokens, bool keepEnd)
    {
        var bytes = (int)(tokens * BytesPerToken) - 3;
        if (Encoding.UTF8.GetByteCount(text) <= bytes + 3) return text;
        return keepEnd ? Utf8Text.Prefix(text, bytes / 2) + "…" + Utf8Text.Suffix(text, bytes / 2) : Utf8Text.Prefix(text, bytes) + "…";
    }

    /// <summary>Estimated tokens of the entries: their UTF-8 content divided by 3.5, rounded up.</summary>
    public static long Size(IEnumerable<AgentTranscriptEntry> entries) => (long)Math.Ceiling(entries.Sum(x => (long)(x switch
    {
        TranscriptUserInput y => Encoding.UTF8.GetByteCount(y.Text),
        TranscriptAssistantText y => Encoding.UTF8.GetByteCount(y.Text),
        TranscriptRuntimeNote y => Encoding.UTF8.GetByteCount(y.Text),
        TranscriptToolCall y => Encoding.UTF8.GetByteCount(y.ToolName) + Encoding.UTF8.GetByteCount(y.Arguments),
        TranscriptToolResult y => Encoding.UTF8.GetByteCount(y.Content),
        TranscriptReasoning y => Encoding.UTF8.GetByteCount(y.Continuation),
        _ => 0
    })) / BytesPerToken);
}
