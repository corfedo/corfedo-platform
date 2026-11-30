using Corfedo.Ai.Prompts;
using Corfedo.Ai.Context;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Tests.Context;

/// <summary>What a replay keeps of earlier runs: the entries it leaves out, the stages that clear it and the prefix consecutive runs share.</summary>
[Trait("Category", "Unit")]
public sealed class ConversationReplayStagesTests
{
    private static readonly IReadOnlySet<string> Tools = new HashSet<string> { CoreTools.SearchCode, CoreTools.Delegate };
    // A result larger than its placeholder.
    private static readonly string Found = "found " + new string('f', 1_000);

    // Each lower budget clears the next stage, cheapest loss first. A run's code is its message (M whole, m shortened), its results (R raw,
    // P placeholder, - steps removed) and its answer (A whole, a shortened); _ is a dropped run.
    [Fact]
    public async Task Clearing_runs_in_stage_order_down_to_the_low_watermark()
    {
        Guid[][] calls = [[Guid.NewGuid()], [Guid.NewGuid()], [Guid.NewGuid(), Guid.NewGuid()]];
        List<AgentTranscriptEntry>[] runs =
        [
            Own(0, (calls[0][0], CoreTools.SearchCode, Found)),
            Own(1, (calls[1][0], CoreTools.SearchCode, Found)),
            Own(2, (calls[2][0], CoreTools.SearchCode, new string('r', 20_000)), (calls[2][1], CoreTools.Delegate, new string('d', 70_000)))
        ];
        // A high watermark of zero always clears; the low one starts unbounded and then sits just below the previous replay.
        var replay = await ReplayAsync(runs, Budget(0, long.MaxValue));
        List<string> codes = [Code(replay, calls)];
        while (replay.Count > 0)
        {
            replay = await ReplayAsync(runs, Budget(0, ConversationReplay.Size(replay) - 1));
            codes.Add(Code(replay, calls));
        }
        Assert.Equal(
        [
            "MRA|MRA|MRRA", "MPA|MRA|MRRA", "MPA|MPA|MRRA", "MPA|MPA|MPRA", "MPA|MPA|MPPA", "M-A|MPA|MPPA", "M-A|M-A|MPPA", "M-A|M-A|M-A",
            "M-a|M-A|M-A", "M-a|M-a|M-A", "M-a|M-a|M-a", "m-a|M-a|M-a", "m-a|m-a|M-a", "m-a|m-a|m-a", "_|m-a|m-a", "_|_|m-a", "_|_|_"
        ], codes);
    }

    // Within the high watermark a run starts with its previous run's replay, unchanged, and appends that run with its results raw; past it the
    // replay is rebuilt and cleared.
    [Fact]
    public async Task Consecutive_runs_append_to_the_previous_replay_until_the_high_watermark()
    {
        var found = Guid.NewGuid();
        var first = Own(0, (found, CoreTools.SearchCode, Found));
        var second = Started(await ReplayAsync([first], Budget(long.MaxValue, 0)), Own(1, (Guid.NewGuid(), CoreTools.SearchCode, Found)));
        var replay = await ReplayAsync([first, second], Budget(long.MaxValue, 0));
        var third = Started(replay, Own(2, (Guid.NewGuid(), CoreTools.SearchCode, Found)));
        var size = ConversationReplay.Size(await ReplayAsync([first, second, third], Budget(long.MaxValue, 0)));

        // A low watermark below the replay does not clear it while the high one is not exceeded.
        var next = await ReplayAsync([first, second, third], Budget(size, 0));
        Assert.Equal(replay.Select(Key), next.Take(replay.Count).Select(Key));
        Assert.Equal([Found, Found, Found], next.OfType<TranscriptToolResult>().Select(x => x.Content));

        var rebuilt = await ReplayAsync([first, second, third], Budget(size - 1, size - 1));
        Assert.Equal("Result cleared to save context; it returned c1 forge.example/acme/a src/…/Builder.cs. Repeat the call to see it.",
            rebuilt.OfType<TranscriptToolResult>().Single(x => x.ToolInvocationId == found).Content);
        Assert.Equal([Found, Found], rebuilt.OfType<TranscriptToolResult>().Skip(1).Select(x => x.Content));
    }

    [Fact]
    public async Task Unanswered_calls_tools_no_longer_offered_and_drafts_are_left_out_and_an_interrupted_run_has_a_note()
    {
        Guid kept = Guid.NewGuid(), unoffered = Guid.NewGuid(), unanswered = Guid.NewGuid();
        List<AgentTranscriptEntry> repaired =
        [
            new TranscriptRuntimeNote { Text = "<run_context>0</run_context>" }, new TranscriptUserInput { Text = "Question 0" },
            new TranscriptAssistantText { StepNumber = 1, Text = "Draft." }, new TranscriptAssistantText { StepNumber = 2, Text = "Final." }
        ];
        List<AgentTranscriptEntry> interrupted =
        [
            new TranscriptRuntimeNote { Text = "<run_context>1</run_context>" }, new TranscriptUserInput { Text = "Question 1" },
            new TranscriptReasoning { StepNumber = 1, Continuation = "thinking" }, new TranscriptAssistantText { StepNumber = 1, Text = "Looking." },
            new TranscriptToolCall { StepNumber = 1, ToolInvocationId = kept, ToolName = CoreTools.SearchCode, Arguments = "{}" },
            new TranscriptToolCall { StepNumber = 1, ToolInvocationId = unoffered, ToolName = "list_repositories", Arguments = "{}" },
            new TranscriptToolResult { StepNumber = 1, ToolInvocationId = unoffered, Content = "[]" },
            new TranscriptToolResult { StepNumber = 1, ToolInvocationId = kept, Content = "found" },
            new TranscriptAssistantText { StepNumber = 2, Text = "Reading." },
            new TranscriptToolCall { StepNumber = 2, ToolInvocationId = unanswered, ToolName = CoreTools.SearchCode, Arguments = "{}" }
        ];
        var earlier = await ConversationReplay.ReplayAsync([AgentRunOutcome.Completed], _ => Task.FromResult(repaired), Tools, new Dictionary<Guid, string>(),
            Budget(long.MaxValue, 0));
        var replay = await ConversationReplay.ReplayAsync([AgentRunOutcome.Completed, AgentRunOutcome.Failed],
            x => Task.FromResult(x == 0 ? repaired : Started(earlier, interrupted)), Tools, new Dictionary<Guid, string>(), Budget(long.MaxValue, 0));

        Assert.Equal(
        [
            "<run_context>0</run_context>", "Question 0", "Final.", "<run_context>1</run_context>", "Question 1", "Looking.", "search_code{}", "found",
            "<runtime_note>This request ended without an answer (failed).</runtime_note>"
        ], replay.Select(Text));
        Assert.All(replay, x => Assert.Equal(0, x.StepNumber));
    }

    [Fact]
    public void A_placeholder_names_each_item_by_key_repository_and_shortened_path()
    {
        Assert.Equal("c12 github.com/corfedo/corfedo-platform src/…/DpopAdmission.cs",
            ConversationReplay.Item(12, EvidenceKind.Source, "github.com/corfedo/corfedo-platform", "src/Corfedo.Ai/Auth/DpopAdmission.cs"));
        Assert.Equal("c3 forge.example/acme/a src/a.cs", ConversationReplay.Item(3, EvidenceKind.Source, "forge.example/acme/a", "src/a.cs"));
        Assert.Equal("c4 forge.example/acme/a src/Corfedo.Ai/", ConversationReplay.Item(4, EvidenceKind.Directory, "forge.example/acme/a", "src/Corfedo.Ai"));
        Assert.Equal("c5 forge.example/acme/a", ConversationReplay.Item(5, EvidenceKind.Repository, "forge.example/acme/a", null));
        Assert.Equal("c6 forge.example/acme/a finding 193", ConversationReplay.Item(6, EvidenceKind.Finding, "forge.example/acme/a", null, finding: 193));
        Assert.Equal("c7 advisory GHSA-aaaa-bbbb-cccc", ConversationReplay.Item(7, EvidenceKind.Advisory, null, null, "GHSA-aaaa-bbbb-cccc"));
    }

    private static ReplayBudget Budget(long high, long low) => new() { High = high, Low = low };

    private static Task<IReadOnlyList<AgentTranscriptEntry>> ReplayAsync(List<AgentTranscriptEntry>[] runs, ReplayBudget budget) =>
        ConversationReplay.ReplayAsync([.. runs.Select(_ => (AgentRunOutcome?)AgentRunOutcome.Completed)], x => Task.FromResult(runs[x]), Tools,
            new Dictionary<Guid, string> { [runs[0].OfType<TranscriptToolCall>().First().ToolInvocationId] = "c1 forge.example/acme/a src/…/Builder.cs" }, budget);

    // A run's root transcript: its replay of earlier runs, then its own entries.
    private static List<AgentTranscriptEntry> Started(IReadOnlyList<AgentTranscriptEntry> replay, List<AgentTranscriptEntry> own) => [.. replay, .. own];

    // A run's own entries: run context and message, a step per call with its text, call and result, then the answer.
    private static List<AgentTranscriptEntry> Own(int run, params (Guid Id, string Tool, string Result)[] calls)
    {
        List<AgentTranscriptEntry> entries =
        [
            new TranscriptRuntimeNote { Text = $"<run_context>{run}</run_context>" }, new TranscriptUserInput { Text = $"Question {run} " + new string('q', 20_000) }
        ];
        var step = 0;
        foreach (var (id, tool, result) in calls)
        {
            step++;
            entries.AddRange([new TranscriptAssistantText { StepNumber = step, Text = $"Looking {run}." },
                new TranscriptToolCall { StepNumber = step, ToolInvocationId = id, ToolName = tool, Arguments = "{}" },
                new TranscriptToolResult { StepNumber = step, ToolInvocationId = id, Content = result }]);
        }
        entries.Add(new TranscriptAssistantText { StepNumber = step + 1, Text = $"Answer {run} " + new string('a', 40_000) });
        return entries;
    }

    private static string Code(IReadOnlyList<AgentTranscriptEntry> replay, Guid[][] calls) => string.Join("|", calls.Select((ids, run) =>
    {
        if (replay.OfType<TranscriptUserInput>().FirstOrDefault(x => x.Text.StartsWith($"Question {run} ", StringComparison.Ordinal)) is not { } message) return "_";
        var results = replay.OfType<TranscriptToolResult>().Where(x => ids.Contains(x.ToolInvocationId))
            .Select(x => x.Content.StartsWith("Result cleared", StringComparison.Ordinal) ? "P" : "R").ToArray();
        var answer = replay.OfType<TranscriptAssistantText>().Single(x => x.Text.StartsWith($"Answer {run} ", StringComparison.Ordinal));
        return (message.Text.Length > 20_000 ? "M" : "m") + (results.Length == 0 ? "-" : string.Concat(results)) + (answer.Text.Length > 40_000 ? "A" : "a");
    }));

    // An entry's type, call ID, text and error flag.
    private static string Key(AgentTranscriptEntry entry) => entry switch
    {
        TranscriptToolCall x => $"call {x.ToolInvocationId} {Text(x)}", TranscriptToolResult x => $"result {x.ToolInvocationId} {x.IsError} {x.Content}",
        _ => $"{entry.GetType().Name} {Text(entry)}"
    };

    private static string Text(AgentTranscriptEntry entry) => entry switch
    {
        TranscriptRuntimeNote x => x.Text, TranscriptUserInput x => x.Text, TranscriptAssistantText x => x.Text, TranscriptToolCall x => x.ToolName + x.Arguments,
        TranscriptToolResult x => x.Content, _ => ""
    };
}
