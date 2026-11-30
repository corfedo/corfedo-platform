using System.Text.Json;
using Corfedo.Ai.Prompts;
using Corfedo.Ai.Context;
using Corfedo.Ai.Execution.Loop;
using Corfedo.Contracts.Ai;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Ai.Tests.Context;

/// <summary>Earlier runs of a conversation replayed natively at the start of a new run's transcript.</summary>
[Trait("Category", "Integration")]
public sealed class ConversationReplayTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A retried message replays its latest run with its raw results, and a run that ended without an answer is followed by a note.
    [Fact]
    public async Task A_run_replays_the_latest_runs_of_earlier_messages_as_native_messages()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var model = new ScriptedModel()
            .Call((CoreTools.SearchCode, new() { ["query"] = "alpha" })).Fail(new AgentModelException("provider_authentication", transient: false, "Rejected."))
            .Call((CoreTools.SearchCode, new() { ["query"] = "beta" })).Answer("First answer.")
            .Fail(new AgentModelException("provider_authentication", transient: false, "Rejected."))
            .Answer("Third answer.");
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var first = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, text: "First question?");
        await ExecutionTestHost.UntilEndedAsync(fixture, first.RunId!.Value);
        var retried = (await ExecutionTestHost.Invoke(host, new RetryAgentRunRequest { RunId = first.RunId.Value, ProfileId = seeded.Profile }, fixture.Authority)).RunId!.Value;
        await ExecutionTestHost.UntilEndedAsync(fixture, retried);
        var second = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, text: "Second question?", conversation: first.ConversationId);
        await ExecutionTestHost.UntilEndedAsync(fixture, second.RunId!.Value);
        var third = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, text: "Third question?", conversation: first.ConversationId);
        await ExecutionTestHost.UntilEndedAsync(fixture, third.RunId!.Value);

        // The second run starts with the retried run, not the first attempt: its run context and message, its step with the raw result, its
        // answer.
        var start = await StartOfAsync(fixture, second.RunId.Value);
        Assert.Equal([typeof(TranscriptRuntimeNote), typeof(TranscriptUserInput), typeof(TranscriptAssistantText), typeof(TranscriptToolCall),
            typeof(TranscriptToolResult), typeof(TranscriptAssistantText), typeof(TranscriptRuntimeNote), typeof(TranscriptUserInput)], start.Select(x => x.GetType()));
        Assert.Equal("First question?", ((TranscriptUserInput)start[1]).Text);
        Assert.Contains("beta", ((TranscriptToolCall)start[3]).Arguments);
        Assert.DoesNotContain("Result cleared", ((TranscriptToolResult)start[4]).Content);
        Assert.Equal("First answer.", ((TranscriptAssistantText)start[5]).Text);
        // The model receives the earlier run natively; each run context and message form one user message.
        var request = model.Requests.First(x => x.Messages[^1].Text.Contains("Second question?", StringComparison.Ordinal));
        Assert.Equal([ChatRole.System, ChatRole.User, ChatRole.Assistant, ChatRole.Tool, ChatRole.Assistant, ChatRole.User],
            request.Messages.Select(x => x.Role));
        Assert.Equal(2, request.Messages[1].Contents.Count);
        Assert.StartsWith(RunContextNote.Element, request.Messages[^1].Contents[0].ToString());
        Assert.Equal("Second question?", request.Messages[^1].Contents[1].ToString());

        // The third run starts with the second run's replay, unchanged, then the second run and its note.
        var next = await StartOfAsync(fixture, third.RunId.Value);
        Assert.Equal(start.Select(Text), next.Take(start.Count).Select(Text));
        Assert.Equal("<runtime_note>This request ended without an answer (failed).</runtime_note>", Text(next[8]));
        Assert.Equal("Third question?", Text(next[^1]));
    }

    // While the replay stays within the high watermark (10% of the 100,000-token threshold), a run's first request starts with the messages
    // of its previous run's last request, raw results included. The third message alone exceeds it, so the fourth run starts with a rebuilt
    // replay, cleared down to the low watermark, which the fifth run extends again.
    [Fact]
    public async Task A_run_starts_with_the_messages_its_previous_run_last_sent_until_the_high_watermark()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        // A window of 1,000,000 tokens leaves the request maximum as the threshold.
        await using (var db = fixture.TenantDb())
        {
            db.AiModelLimits.Add(new() { TenantId = fixture.Tenant, ProviderConnectionId = seeded.Connection, Model = "claude-haiku-5-5", ContextWindow = 1_000_000,
                MaximumOutputTokens = 128_000 });
            await db.SaveChangesAsync(Ct);
        }
        var model = new ScriptedModel()
            .Call((CoreTools.SearchCode, new() { ["query"] = "alpha" })).Answer("First answer.")
            .Call((CoreTools.SearchCode, new() { ["query"] = "beta" })).Answer("Second answer.")
            .Call((CoreTools.SearchCode, new() { ["query"] = "gamma" })).Answer("Third answer.")
            .Call((CoreTools.SearchCode, new() { ["query"] = "delta" })).Answer("Fourth answer.")
            .Answer("Fifth answer.");
        using var host = await ExecutionTestHost.StartAsync(fixture, model,
            configuration: ProfileHost.Values(new ContextLimits { MaximumRequestTokens = 100_000, HistoryHighPercent = 10, HistoryLowPercent = 6 }));
        string[] questions = ["First question?", "Second question?", "Third question? " + new string('x', 40_000), "Fourth question?", "Fifth question?"];
        Guid? conversation = null;
        foreach (var question in questions)
        {
            var started = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, text: question, conversation: conversation);
            await ExecutionTestHost.UntilEndedAsync(fixture, started.RunId!.Value);
            conversation = started.ConversationId;
        }

        for (var index = 0; index < 2; index++)
        {
            var (sent, next) = Consecutive(model, questions[index], questions[index + 1]);
            Assert.Equal(sent, next.Take(sent.Count));
        }
        var (last, first) = Consecutive(model, questions[1], questions[2]);
        Assert.Equal(2, last.Count(x => x.StartsWith("tool [result]", StringComparison.Ordinal) && !x.Contains("Result cleared", StringComparison.Ordinal)));
        (last, first) = Consecutive(model, questions[2], questions[3]);
        Assert.NotEqual(last, first.Take(last.Count));
        Assert.Contains(first, x => x.StartsWith("user", StringComparison.Ordinal) && x.Contains("Third question? xx", StringComparison.Ordinal)
            && x.Contains('…', StringComparison.Ordinal));
        (last, first) = Consecutive(model, questions[3], questions[4]);
        Assert.Equal(last, first.Take(last.Count));
    }

    // A run that no longer offers a tool its previous replay called starts with a rebuilt replay without that call.
    [Fact]
    public async Task A_run_without_a_tool_its_previous_replay_called_rebuilds_the_replay()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var model = new ScriptedModel()
            .Call((CoreTools.SearchCode, new() { ["query"] = "alpha" })).Answer("First answer.")
            .Answer("Second answer.")
            .Answer("Third answer.");
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        string[] questions = ["First question?", "Second question?", "Third question?"];
        Guid? conversation = null;
        foreach (var question in questions)
        {
            if (question == questions[2])
            {
                await using var db = fixture.TenantDb();
                var profile = await db.AgentProfiles.SingleAsync(x => x.ProfileId == seeded.Profile, Ct);
                var current = await db.AgentProfileVersions.AsNoTracking().SingleAsync(x => x.ProfileId == profile.ProfileId, Ct);
                var settings = current.Settings;
                db.AgentProfileVersions.Add(new()
                {
                    TenantId = current.TenantId, ProfileId = current.ProfileId, Version = 2, ProviderConnectionId = current.ProviderConnectionId,
                    Model = current.Model, CreatedByActorId = current.CreatedByActorId, CreatedAt = DateTimeOffset.UtcNow,
                    Settings = new()
                    {
                        Tools = [.. settings.Tools.Where(x => x != CoreTools.SearchCode)], ModelCallBudget = settings.ModelCallBudget,
                        ToolCallsPerResponse = settings.ToolCallsPerResponse, OutputTokensPerCall = settings.OutputTokensPerCall,
                        RunDeadlineSeconds = settings.RunDeadlineSeconds, MaximumDepth = settings.MaximumDepth, MaximumFanOut = settings.MaximumFanOut,
                        ContextThresholdPercent = settings.ContextThresholdPercent, CostCap = settings.CostCap
                    }
                });
                profile.CurrentVersion = 2;
                await db.SaveChangesAsync(Ct);
            }
            var started = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, text: question, conversation: conversation);
            await ExecutionTestHost.UntilEndedAsync(fixture, started.RunId!.Value);
            conversation = started.ConversationId;
        }

        var (sent, next) = Consecutive(model, questions[0], questions[1]);
        Assert.Equal(sent, next.Take(sent.Count));
        (sent, next) = Consecutive(model, questions[1], questions[2]);
        Assert.NotEqual(sent, next.Take(sent.Count));
        Assert.DoesNotContain(next, x => x.Contains("[call]", StringComparison.Ordinal) || x.Contains("[result]", StringComparison.Ordinal));
        foreach (var text in (string[])["First question?", "First answer.", "Second question?", "Second answer.", "Third question?"])
            Assert.Contains(next, x => x.Contains(text, StringComparison.Ordinal));
    }

    // A cleared result's placeholder names the keys the call returned with their repositories' canonical names; a removed repository is named
    // as such.
    [Fact]
    public async Task A_cleared_result_names_its_keys_with_canonical_repository_names()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        const string task = "Find the writer.";
        var model = new ScriptedModel().Call((CoreTools.Delegate, new() { ["task"] = task })).Answer("First answer.")
            .Route(task, new ScriptedModel().Answer(new string('x', 20_000)))
            .Answer("Second answer.");
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var first = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, text: "First question?");
        await ExecutionTestHost.UntilEndedAsync(fixture, first.RunId!.Value);
        var second = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, text: "Second question?", conversation: first.ConversationId);
        await ExecutionTestHost.UntilEndedAsync(fixture, second.RunId!.Value);

        var conversation = first.ConversationId!.Value;
        await using var db = fixture.TenantDb();
        var call = await db.ToolInvocations.Where(x => x.RunId == first.RunId.Value && x.Name == CoreTools.Delegate).Select(x => x.ToolInvocationId)
            .SingleAsync(Ct);
        Repository[] repositories = [.. ((string[])["corfedo/alpha", "corfedo/beta"]).Select(name => new Repository
        {
            TenantId = fixture.Tenant, Provider = ForgeProvider.GitHub, ForgeOrigin = "https://github.com", CurrentName = name, ExternalRepositoryId = name,
            CloneUrl = $"https://github.com/{name}.git", IndexingEnabled = true
        })];
        db.Repositories.AddRange(repositories);
        await db.SaveChangesAsync(Ct);
        string[] paths = ["src/writer/deep/Writer.cs", "src/Reader.cs"];
        for (var index = 0; index < 2; index++)
        {
            db.ConversationEvidence.Add(new()
            {
                TenantId = fixture.Tenant, ConversationId = conversation, Ordinal = index + 1, Kind = EvidenceKind.Source,
                RepositoryId = repositories[index].RepositoryId, Revision = new string('a', 40), Path = paths[index]
            });
            db.EvidenceOccurrences.Add(new()
            {
                TenantId = fixture.Tenant, ConversationId = conversation, RunId = first.RunId.Value, ToolInvocationId = call, Ordinal = index + 1, Rank = index
            });
        }
        await db.SaveChangesAsync(Ct);
        await db.Repositories.Where(x => x.RepositoryId == repositories[1].RepositoryId).ExecuteDeleteAsync(Ct);

        // The delegation result alone exceeds the low watermark, so the earlier run's results are cleared and nothing else.
        var replay = await ConversationReplay.BuildAsync(db, conversation, beforeOrdinal: 3, new HashSet<string> { CoreTools.Delegate },
            new ReplayBudget { High = 0, Low = 3_000 }, Ct);
        var result = Assert.Single(replay.OfType<TranscriptToolResult>());
        Assert.Equal("Result cleared to save context; it returned c1 github.com/corfedo/alpha src/…/Writer.cs, c2 a removed repository src/Reader.cs."
            + " Repeat the call to see it.", result.Content);
        Assert.Contains(replay, x => x is TranscriptAssistantText { Text: "Second answer." });
    }

    [Fact]
    public async Task The_first_run_of_a_conversation_replays_nothing()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var started = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile);
        var entries = await StartOfAsync(fixture, started.RunId!.Value);
        Assert.Equal(2, entries.Count);
        Assert.StartsWith(RunContextNote.Element, Text(entries[0]));
    }

    // The messages of the last request of the run of <paramref name="earlier"/> and of the first request of the run of <paramref name="later"/>.
    private static (List<string> Sent, List<string> Next) Consecutive(ScriptedModel model, string earlier, string later)
    {
        var requests = model.Requests;
        return ([.. requests.Last(x => Typed(x).Contains(earlier, StringComparison.Ordinal)).Messages.Select(Message)],
            [.. requests.First(x => Typed(x).Contains(later, StringComparison.Ordinal)).Messages.Select(Message)]);
    }

    // The text of a request's latest user message: the run's run context and typed message.
    private static string Typed(ScriptedModel.ScriptedRequest request) => request.Messages.Last(x => x.Role == ChatRole.User).Text;

    // A message's role and each content: text, reasoning, calls with their IDs and arguments, results with their call IDs.
    private static string Message(ChatMessage message) => message.Role + " " + string.Join(" | ", message.Contents.Select(x => x switch
    {
        TextContent y => "[text] " + y.Text,
        TextReasoningContent y => $"[reasoning] {y.Text} {y.ProtectedData}",
        FunctionCallContent y => $"[call] {y.CallId} {y.Name} {JsonSerializer.Serialize(y.Arguments)}",
        FunctionResultContent y => $"[result] {y.CallId} {y.Result}",
        _ => x.GetType().Name
    }));

    private static string Text(AgentTranscriptEntry entry) => entry switch
    {
        TranscriptRuntimeNote x => x.Text, TranscriptUserInput x => x.Text, TranscriptAssistantText x => x.Text, TranscriptToolCall x => x.ToolName + x.Arguments,
        TranscriptToolResult x => x.Content, _ => ""
    };

    // The root's entries before its first step.
    private static async Task<List<AgentTranscriptEntry>> StartOfAsync(Corfedo.Testing.Identity.IdentityFixture fixture, Guid run)
    {
        await using var db = fixture.TenantDb();
        var root = await db.AgentInstances.Where(x => x.RunId == run && x.ParentInvocationId == null).Select(x => x.AgentInstanceId).SingleAsync(Ct);
        return await db.AgentTranscript.Where(x => x.AgentInstanceId == root && x.StepNumber == 0).OrderBy(x => x.Ordinal).ToListAsync(Ct);
    }
}
