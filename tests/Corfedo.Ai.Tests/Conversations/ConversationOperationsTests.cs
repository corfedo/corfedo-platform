using Corfedo.Ai.Conversations;
using Corfedo.Ai.Prompts;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Ai;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Application.Search;
using Corfedo.Testing.Hosting.Search;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Corfedo.Work;

namespace Corfedo.Ai.Tests.Conversations;

/// <summary>Listing, reading, renaming and deleting the actor's conversations.</summary>
[Trait("Category", "Integration")]
public sealed class ConversationOperationsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_read_returns_each_message_with_its_runs_answer_step_text_evidence_and_tools_and_keys_hold_across_runs()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.AnswerReads();
        var identity = f.Serving.Forge.Identity;
        var repository = f.Serving.RepositoryId;
        var canonical = await f.RepositoryNameAsync();
        var seeded = await AiTestData.SeedAsync(identity);
        var model = new ScriptedModel()
            .Call((CoreTools.SearchCode, new() { ["query"] = "\"needle\"" }))
            .Call((CoreTools.ReadFile, new() { ["repository"] = canonical, ["path"] = "src/code.cs" }))
            .Answer("Built in [code](cite:c1:1-1).")
            .Call((CoreTools.ListTree, new() { ["repository"] = canonical, ["directory"] = "src" }))
            .Answer("Still in [code](cite:c1) under [src](cite:c2).");
        using var host = await ExecutionTestHost.StartAsync(identity, model, gateway:
            new LocalGateway(f.Serving.Forge.GatewayDestination, Workloads.Caller(PlatformRole.AiExecutor)!));
        var started = await ExecutionTestHost.StartRunAsync(host, identity, seeded.Profile, text: "Where is the needle?\nSecond line.");
        await ExecutionTestHost.UntilEndedAsync(identity, started.RunId!.Value);

        var read = await ExecutionTestHost.Invoke(host, new GetConversationRequest { ConversationId = started.ConversationId!.Value }, identity.Authority);
        Assert.Equal(("Where is the needle?", false, (int?)null), (read.Conversation.Title, read.Conversation.Running, read.EarlierBeforeOrdinal));
        var message = Assert.Single(read.Messages);
        Assert.Equal((started.MessageId!.Value, 1, "Where is the needle?\nSecond line.", seeded.Profile, 1, "Default"),
            (message.MessageId, message.Ordinal, message.Text, message.ProfileId, message.ProfileVersion, message.ProfileName));
        Assert.Equal((AiSourceMode.All, 0), (message.Sources.Mode, message.Sources.Repositories.Count));
        var run = Assert.Single(message.Runs);
        Assert.Equal((started.RunId.Value, AiRunStatus.Terminal, (AiRunOutcome?)AiRunOutcome.Completed, "Built in [code](cite:c1:1-1)."),
            (run.RunId, run.Status, run.Outcome, run.Answer));
        await using (var db = identity.TenantDb())
            Assert.Equal((await db.AgentRuns.SingleAsync(Ct)).LastEventSequence, run.LastEventSequence);
        // The search hit and the read name one file under one key; each call's lines are on its trace node.
        var file = Assert.Single(run.Evidence);
        Assert.Equal(("c1", repository, canonical, "src/code.cs", AiContextReferenceKind.Source),
            (file.Key, file.RepositoryId, file.RepositoryName, file.Path, file.Kind));
        Assert.Equal([CoreTools.SearchCode, CoreTools.ReadFile], run.Tools.Select(x => x.Name));
        Assert.All(run.Tools, x => Assert.Equal((AiRunToolKind.Core, AiRunToolState.Completed, false), (x.Kind, x.State, x.Subagent)));
        Assert.Equal([1, 2], run.Tools.Select(x => x.StepNumber));
        Assert.Contains("needle", run.Tools[0].Arguments);
        // The text the agent wrote before each call is listed by step; the answer is not repeated.
        Assert.Equal([(1, "Looking."), (2, "Looking.")], run.Steps.Select(x => (x.StepNumber, x.Text)));
        var traced = (await ExecutionTestHost.Invoke(host, new GetAgentTraceNodeRequest { RunId = run.RunId, NodeId = "tool:" + run.Tools[1].ToolInvocationId.ToString("N") },
            identity.Authority)).Evidence!.Single();
        Assert.Equal(("c1", true, 1), (traced.Key, traced.Cited, traced.Occurrences.Single().Lines.Single().Start));
        Assert.True(traced.LineCount > 0);
        Assert.Equal([new AiLineRange { Start = 1, End = 1 }], traced.CitedLines);
        // The completion repeats the answer and maps its one citation key; the run made three model calls.
        Assert.Equal((run.Answer, false, 3), (run.Completion!.Answer, run.Completion.Structured, run.Completion.Usage.ModelCalls));
        Assert.Equal([("c1", AiContextReferenceKind.Source, repository, canonical, "src/code.cs")],
            run.Completion.Citations.Select(x => (x.Key, x.Kind, x.RepositoryId, x.RepositoryName, x.Path)));
        Assert.NotNull(run.Completion.Citations[0].Revision);

        // A later run of the conversation cites the earlier key; its evidence lists the file it cited and the directory it listed.
        var next = await ExecutionTestHost.StartRunAsync(host, identity, seeded.Profile, text: "And the directory?", conversation: started.ConversationId);
        await ExecutionTestHost.UntilEndedAsync(identity, next.RunId!.Value);
        var later = (await ExecutionTestHost.Invoke(host, new GetConversationRequest { ConversationId = started.ConversationId.Value }, identity.Authority))
            .Messages[1].Runs.Single();
        Assert.Equal(AiRunOutcome.Completed, later.Outcome);
        Assert.Equal([("c1", AiContextReferenceKind.Source, "src/code.cs"), ("c2", AiContextReferenceKind.Directory, "src")],
            later.Evidence.Select(x => (x.Key, x.Kind, x.Path)));
    }

    // The read and the watch snapshot show the same calls: a subagent's call under the root step that delegated, with its arguments.
    [Fact]
    public async Task A_subagent_call_belongs_to_the_delegating_step_and_a_run_stopped_after_calls_has_no_answer()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.AnswerReads();
        var identity = f.Serving.Forge.Identity;
        var seeded = await AiTestData.SeedAsync(identity);
        const string task = "Find the needle.";
        var child = new ScriptedModel().Call((CoreTools.SearchCode, new() { ["query"] = "\"needle\"" })).Answer("In src/code.cs.");
        var model = new ScriptedModel().Call((CoreTools.Delegate, new() { ["task"] = task })).Hold().Route(task, child);
        using var host = await ExecutionTestHost.StartAsync(identity, model, gateway:
            new LocalGateway(f.Serving.Forge.GatewayDestination, Workloads.Caller(PlatformRole.AiExecutor)!));
        var started = await ExecutionTestHost.StartRunAsync(host, identity, seeded.Profile);
        await model.HeldCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        await using (var watch = ExecutionTestHost.Watch(host, new() { RunId = started.RunId!.Value }, identity.Authority, Ct).GetAsyncEnumerator(Ct))
        {
            Assert.True(await watch.MoveNextAsync());
            var snapshot = watch.Current.Snapshot!;
            Assert.Equal([(CoreTools.Delegate, 1, false, AiRunToolState.Completed), (CoreTools.SearchCode, 1, true, AiRunToolState.Completed)],
                snapshot.Tools.Select(x => (x.Name, x.StepNumber, x.Subagent, x.State)));
            Assert.Contains("needle", snapshot.Tools[1].Arguments);
        }
        await using (var db = identity.TenantDb())
        {
            var events = await db.AgentStreamEvents.OrderBy(x => x.Sequence).Select(x => x.Payload).ToListAsync(Ct);
            Assert.Equal([(CoreTools.Delegate, $$"""{"task":"{{task}}"}"""), (CoreTools.SearchCode, """{"query":"\u0022needle\u0022"}""")],
                events.OfType<ToolStartedEvent>().Select(x => (x.Name, x.Arguments)));
        }
        Assert.Equal(CancelAgentRunOutcome.Requested,
            (await ExecutionTestHost.Invoke(host, new CancelAgentRunRequest { RunId = started.RunId.Value }, identity.Authority)).Outcome);
        await ExecutionTestHost.UntilEndedAsync(identity, started.RunId.Value);

        var run = (await ExecutionTestHost.Invoke(host, new GetConversationRequest { ConversationId = started.ConversationId!.Value }, identity.Authority))
            .Messages.Single().Runs.Single();
        Assert.Equal([(CoreTools.Delegate, 1, false), (CoreTools.SearchCode, 1, true)], run.Tools.Select(x => (x.Name, x.StepNumber, x.Subagent)));
        // The text before the delegate call is not an answer; the held step never committed.
        Assert.Equal((AiRunOutcome.Cancelled, (string?)null), (run.Outcome!.Value, run.Answer));
        Assert.Equal([(1, "Looking.")], run.Steps.Select(x => (x.StepNumber, x.Text)));
    }

    [Fact]
    public async Task Listing_pages_by_activity_filters_titles_and_shows_only_the_actor_s_active_conversations()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        List<Guid> conversations = [];
        foreach (var text in new[] { "Alpha one", "Beta two", "alpha three" })
            conversations.Add((await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, text: text)).ConversationId!.Value);

        var first = await List(host, new() { Limit = 2 }, fixture.Authority);
        Assert.Equal([conversations[2], conversations[1]], first.Conversations.Select(x => x.ConversationId));
        Assert.All(first.Conversations, x => Assert.True(x.Running));
        var second = await List(host, new() { Limit = 2, Cursor = first.NextCursor }, fixture.Authority);
        Assert.Equal([conversations[0]], second.Conversations.Select(x => x.ConversationId));
        Assert.Null(second.NextCursor);
        Assert.Equal(["alpha three", "Alpha one"], (await List(host, new() { Query = "ALPHA" }, fixture.Authority)).Conversations.Select(x => x.Title));
        var invalid = await Assert.ThrowsAsync<OperationFailure>(() => List(host, new() { Cursor = "bm90IGEgY3Vyc29y" }, fixture.Authority));
        Assert.Equal(FailureCode.InvalidArgument, invalid.Code);

        // Other actors and the actor's other tenant see none of them, and cannot read one.
        var member = fixture.Authority with { ActorId = fixture.OtherActor };
        var otherTenant = fixture.Authority with { TenantId = fixture.OtherTenant };
        foreach (var authority in new[] { member, otherTenant })
        {
            Assert.Empty((await List(host, new(), authority)).Conversations);
            var hidden = await Assert.ThrowsAsync<OperationFailure>(() =>
                ExecutionTestHost.Invoke(host, new GetConversationRequest { ConversationId = conversations[0] }, authority));
            Assert.Equal((FailureCode.NotFound, "The conversation does not exist."), (hidden.Code, hidden.Message));
        }
    }

    [Fact]
    public async Task A_read_pages_messages_from_the_latest_backwards()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        Guid? conversation = null;
        foreach (var text in new[] { "First", "Second", "Third" })
        {
            conversation = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, text: text, conversation: conversation)).ConversationId;
            await using var db = fixture.TenantDb();
            await db.AgentRuns.Where(x => x.Outcome == null)
                .ExecuteUpdateAsync(x => x.SetProperty(r => r.Outcome, AgentRunOutcome.Completed).SetProperty(r => r.CompletedAt, DateTimeOffset.UtcNow), Ct);
        }

        var latest = await ExecutionTestHost.Invoke(host, new GetConversationRequest { ConversationId = conversation!.Value, Limit = 2 }, fixture.Authority);
        Assert.Equal(["Second", "Third"], latest.Messages.Select(x => x.Text));
        Assert.Equal(2, latest.EarlierBeforeOrdinal);
        Assert.All(latest.Messages, x => Assert.Equal(AiRunStatus.Terminal, Assert.Single(x.Runs).Status));
        var earlier = await ExecutionTestHost.Invoke(host,
            new GetConversationRequest { ConversationId = conversation.Value, Limit = 2, BeforeOrdinal = latest.EarlierBeforeOrdinal }, fixture.Authority);
        Assert.Equal(["First"], earlier.Messages.Select(x => x.Text));
        Assert.Null(earlier.EarlierBeforeOrdinal);
    }

    [Fact]
    public async Task Rename_requires_the_current_revision_and_ownership()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var conversation = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).ConversationId!.Value;
        var revision = (await Get(host, conversation, fixture.Authority)).Conversation.Revision;

        var stale = await Assert.ThrowsAsync<OperationFailure>(() => Rename(host, conversation, "Renamed", revision + 1, fixture.Authority));
        Assert.Equal(FailureCode.RevisionChanged, stale.Code);
        var other = await Assert.ThrowsAsync<OperationFailure>(() =>
            Rename(host, conversation, "Renamed", revision, fixture.Authority with { ActorId = fixture.OtherActor }));
        Assert.Equal(FailureCode.NotFound, other.Code);
        var invalid = await Assert.ThrowsAsync<OperationFailure>(() => Rename(host, conversation, " padded ", revision, fixture.Authority));
        Assert.Equal(FailureCode.InvalidArgument, invalid.Code);

        var renamed = await Rename(host, conversation, "Index build", revision, fixture.Authority);
        Assert.Equal(revision + 1, renamed.Revision);
        Assert.Equal(("Index build", revision + 1), ((await Get(host, conversation, fixture.Authority)).Conversation.Title, renamed.Revision));
    }

    [Fact]
    public async Task Delete_cancels_the_run_in_progress_hides_the_conversation_and_is_audited()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var started = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile);
        var conversation = started.ConversationId!.Value;
        var request = new DeleteConversationRequest { ConversationId = conversation };

        var other = await Assert.ThrowsAsync<OperationFailure>(() => ExecutionTestHost.Invoke(host, request, fixture.Authority with { ActorId = fixture.OtherActor }));
        Assert.Equal(FailureCode.NotFound, other.Code);
        var deleted = await ExecutionTestHost.Invoke(host, request, fixture.Authority);
        Assert.Equal(CancelAgentRunOutcome.Cancelled, deleted.RunCancellation);

        Assert.Empty((await List(host, new(), fixture.Authority)).Conversations);
        foreach (var operation in new Func<Task>[]
                 {
                     () => ExecutionTestHost.Invoke(host, request, fixture.Authority),
                     () => ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, conversation: conversation),
                     () => Get(host, conversation, fixture.Authority with { ActorId = fixture.OtherActor })
                 })
            Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(operation)).Code);
        // Its owner reads that it was deleted, which every channel shows as not found.
        var read = await Assert.ThrowsAsync<OperationFailure>(() => Get(host, conversation, fixture.Authority));
        Assert.Equal((FailureCode.ConversationDeleted, "not_found", 404), (read.Code, read.Code.PublicName(), read.Code.HttpStatus()));
        await using var db = fixture.TenantDb();
        Assert.Equal(ConversationState.Deleted, (await db.Conversations.SingleAsync(Ct)).State);
        Assert.Equal(AgentRunOutcome.Cancelled, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
        var audit = await db.AuditEvents.SingleAsync(x => x.Action == "conversation.deleted", Ct);
        Assert.Equal((conversation.ToString(), fixture.Actor), (audit.SubjectKey, audit.ActorId));
        Assert.Equal(1, await db.AuditEvents.CountAsync(x => x.Action == "ai.run.cancel_requested", Ct));
    }

    // A deleted conversation is purged once its runs have ended and no executor holds them: every record of its runs goes, including a
    // subagent whose instance and the delegate call refer to each other. Definitions another conversation's run uses stay; the audit stays.
    [Fact]
    public async Task A_deleted_conversation_is_purged_once_its_runs_have_ended_and_definitions_go_with_their_last_run()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.AnswerReads();
        var identity = f.Serving.Forge.Identity;
        var seeded = await AiTestData.SeedAsync(identity);
        const string task = "Find the needle.";
        var child = new ScriptedModel().Call((CoreTools.SearchCode, new() { ["query"] = "\"needle\"" })).Answer("In src/code.cs.");
        var model = new ScriptedModel().Call((CoreTools.Delegate, new() { ["task"] = task })).Hold().Answer("Done.").Route(task, child);
        using var host = await ExecutionTestHost.StartAsync(identity, model, gateway:
            new LocalGateway(f.Serving.Forge.GatewayDestination, Workloads.Caller(PlatformRole.AiExecutor)!));
        var invoker = host.Services.GetRequiredService<OperationInvoker>();
        Task<ConversationPurgeCandidate[]> Scan() => invoker.InvokeSystemAsync(new ScanConversationPurge(), cancellationToken: Ct).AsTask();
        Task<bool> Purge(Guid conversation) =>
            ExecutionTestHost.System(host, new PurgeConversation { TenantId = identity.Tenant, ConversationId = conversation });

        var first = await ExecutionTestHost.StartRunAsync(host, identity, seeded.Profile);
        var deleted = first.ConversationId!.Value;
        await model.HeldCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await ExecutionTestHost.Invoke(host, new DeleteConversationRequest { ConversationId = deleted }, identity.Authority);

        var second = await ExecutionTestHost.StartRunAsync(host, identity, seeded.Profile);
        var kept = second.ConversationId!.Value;
        await ExecutionTestHost.UntilEndedAsync(identity, second.RunId!.Value);
        await Eventual.UntilAsync(async () => (await Scan()).Any(x => x.ConversationId == deleted), "deleted conversation ready for purging",
            TimeSpan.FromSeconds(30));
        Assert.Subset(new HashSet<string>(await TablesHoldingAsync(identity, deleted, [first.RunId!.Value])),
            new HashSet<string> { "conversations", "messages", "runs", "agent_instances", "attempts", "tool_invocations", "model_calls", "transcript", "events",
                "run_prompts", "run_tools", "run_compositions" });
        await using (var db = identity.TenantDb())
        {
            Assert.Equal(2, await db.AgentInstances.CountAsync(x => x.RunId == first.RunId, Ct));
            // A run without its outcome, or an instance whose lease is still valid, keeps the conversation.
            var run = await db.AgentRuns.AsNoTracking().SingleAsync(x => x.Id == first.RunId, Ct);
            await db.Database.ExecuteSqlAsync($"UPDATE ai.runs SET \"Outcome\" = NULL, \"CompletedAt\" = NULL WHERE \"Id\" = {run.Id}", Ct);
            Assert.DoesNotContain(await Scan(), x => x.ConversationId == deleted);
            Assert.False(await Purge(deleted));
            await db.Database.ExecuteSqlAsync(
                $"UPDATE ai.runs SET \"Outcome\" = {(int)run.Outcome!.Value}, \"CompletedAt\" = {run.CompletedAt} WHERE \"Id\" = {run.Id}", Ct);
            var instance = await db.AgentInstances.Where(x => x.RunId == run.Id).Select(x => x.AgentInstanceId).FirstAsync(Ct);
            var lease = await ExecutionTestHost.ClaimForTestAsync(host, identity, instance);
            await ExecutionTestHost.AgeAsync(host, instance, TimeSpan.FromHours(-1));
            Assert.DoesNotContain(await Scan(), x => x.ConversationId == deleted);
            Assert.False(await Purge(deleted));
            Assert.True(await host.Services.GetRequiredService<LeaseOperations>().ReleaseAsync(lease, Due.None, cancellationToken: Ct));
        }

        Assert.True(await Purge(deleted));
        Assert.False(await Purge(deleted));
        Assert.Empty(await TablesHoldingAsync(identity, deleted, [first.RunId.Value]));
        Assert.Equal(AiRunOutcome.Completed,
            (await ExecutionTestHost.Invoke(host, new GetConversationRequest { ConversationId = kept }, identity.Authority)).Messages.Single().Runs.Single().Outcome);
        Assert.Equal((0, true), await DefinitionsAsync(identity));
        await using (var db = identity.TenantDb())
            Assert.Equal(deleted.ToString(), (await db.AuditEvents.SingleAsync(x => x.Action == "conversation.deleted", Ct)).SubjectKey);

        await ExecutionTestHost.Invoke(host, new DeleteConversationRequest { ConversationId = kept }, identity.Authority);
        await Eventual.UntilAsync(async () => (await Scan()).Select(x => x.ConversationId).SequenceEqual([kept]), "kept conversation ready for purging",
            TimeSpan.FromSeconds(30));
        Assert.True(await Purge(kept));
        Assert.Empty(await TablesHoldingAsync(identity, kept, [second.RunId.Value]));
        Assert.Equal((0, false), await DefinitionsAsync(identity));
    }

    // The tables of a conversation's records that still hold rows of the conversation or its runs.
    private static async Task<string[]> TablesHoldingAsync(IdentityFixture identity, Guid conversation, Guid[] runs)
    {
        await using var db = identity.TenantDb();
        return [.. await db.Database.SqlQuery<string>($"""
            SELECT 'conversations' AS "Value" WHERE EXISTS (SELECT 1 FROM ai.conversations WHERE "ConversationId" = {conversation})
            UNION ALL
            SELECT 'messages' AS "Value" WHERE EXISTS (SELECT 1 FROM ai.messages WHERE "ConversationId" = {conversation})
            UNION ALL
            SELECT 'runs' AS "Value" WHERE EXISTS (SELECT 1 FROM ai.runs WHERE "ConversationId" = {conversation})
            UNION ALL
            SELECT 'evidence' AS "Value" WHERE EXISTS (SELECT 1 FROM ai.evidence WHERE "ConversationId" = {conversation})
            UNION ALL
            SELECT 'evidence_occurrences' AS "Value" WHERE EXISTS (SELECT 1 FROM ai.evidence_occurrences WHERE "ConversationId" = {conversation})
            UNION ALL
            SELECT 'evidence_citations' AS "Value" WHERE EXISTS (SELECT 1 FROM ai.evidence_citations WHERE "ConversationId" = {conversation})
            UNION ALL
            SELECT 'workspaces' AS "Value" WHERE EXISTS (SELECT 1 FROM ai.workspaces WHERE "ConversationId" = {conversation})
            UNION ALL
            SELECT 'workspace_files' AS "Value" WHERE EXISTS (SELECT 1 FROM ai.workspace_files WHERE "ConversationId" = {conversation})
            UNION ALL
            SELECT 'file_citations' AS "Value" WHERE EXISTS (SELECT 1 FROM ai.file_citations WHERE "ConversationId" = {conversation})
            UNION ALL
            SELECT 'artifacts' AS "Value" WHERE EXISTS (SELECT 1 FROM ai.artifacts WHERE "ConversationId" = {conversation})
            UNION ALL
            SELECT 'agent_instances' WHERE EXISTS (SELECT 1 FROM ai.agent_instances WHERE "RunId" = ANY({runs}))
            UNION ALL
            SELECT 'attempts' WHERE EXISTS (SELECT 1 FROM ai.attempts WHERE "RunId" = ANY({runs}))
            UNION ALL
            SELECT 'model_calls' WHERE EXISTS (SELECT 1 FROM ai.model_calls WHERE "RunId" = ANY({runs}))
            UNION ALL
            SELECT 'tool_invocations' WHERE EXISTS (SELECT 1 FROM ai.tool_invocations WHERE "RunId" = ANY({runs}))
            UNION ALL
            SELECT 'waits' WHERE EXISTS (SELECT 1 FROM ai.waits WHERE "RunId" = ANY({runs}))
            UNION ALL
            SELECT 'transcript' WHERE EXISTS (SELECT 1 FROM ai.transcript WHERE "RunId" = ANY({runs}))
            UNION ALL
            SELECT 'events' WHERE EXISTS (SELECT 1 FROM ai.events WHERE "RunId" = ANY({runs}))
            UNION ALL
            SELECT 'run_prompts' WHERE EXISTS (SELECT 1 FROM ai.run_prompts WHERE "RunId" = ANY({runs}))
            UNION ALL
            SELECT 'run_tools' WHERE EXISTS (SELECT 1 FROM ai.run_tools WHERE "RunId" = ANY({runs}))
            UNION ALL
            SELECT 'run_compositions' WHERE EXISTS (SELECT 1 FROM ai.run_compositions WHERE "RunId" = ANY({runs}))
            """).ToListAsync(Ct)];
    }

    // The prompt and tool definitions no run refers to, and whether any definition is stored.
    private static async Task<(int Unreferenced, bool Any)> DefinitionsAsync(IdentityFixture identity)
    {
        await using var db = identity.TenantDb();
        var unreferenced = await db.Database.SqlQueryRaw<int>("""
            SELECT ((SELECT count(*) FROM ai.prompt_definitions d WHERE NOT EXISTS (SELECT 1 FROM ai.run_prompts p WHERE p."PromptHash" = d."Hash"))
                + (SELECT count(*) FROM ai.tool_definitions d WHERE NOT EXISTS (SELECT 1 FROM ai.run_tools t WHERE t."ToolDefinitionHash" = d."Hash")))::int AS "Value"
            """).SingleAsync(Ct);
        var any = await db.Database.SqlQueryRaw<bool>(
            "SELECT (EXISTS (SELECT 1 FROM ai.prompt_definitions) OR EXISTS (SELECT 1 FROM ai.tool_definitions)) AS \"Value\"").SingleAsync(Ct);
        return (unreferenced, any);
    }

    private static Task<ListConversationsResponse> List(IHost host, ListConversationsRequest request, InvocationAuthority authority) =>
        ExecutionTestHost.Invoke(host, request, authority);

    private static Task<GetConversationResponse> Get(IHost host, Guid conversation, InvocationAuthority authority) =>
        ExecutionTestHost.Invoke(host, new GetConversationRequest { ConversationId = conversation }, authority);

    private static Task<RenameConversationResponse> Rename(IHost host, Guid conversation, string title, long revision, InvocationAuthority authority) =>
        ExecutionTestHost.Invoke(host, new RenameConversationRequest { ConversationId = conversation, Title = title, ExpectedRevision = revision }, authority);
}
