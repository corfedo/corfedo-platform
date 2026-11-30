using Corfedo.Ai.Files.Tools;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Ai;
using Corfedo.Ai.Prompts;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Catalog;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Corfedo.Testing.Application.Execution;
using System.Data.Common;

namespace Corfedo.Ai.Tests.Runs;

[Trait("Category", "Integration")]
public sealed class StartAgentRunHandlerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_start_commits_the_run_with_its_instance_composition_transcript_event_audit_and_message()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture, instructions: "Prefer <short> answers.");
        using var host = await StartAsync(fixture);
        var started = await Invoke(host, Start(seeded.Profile), fixture.Authority);
        Assert.Equal((StartAgentRunOutcome.Started, 0L), (started.Outcome, started.AfterSequence));

        await using var db = fixture.TenantDb();
        var run = await db.AgentRuns.SingleAsync(Ct);
        Assert.Equal((started.RunId, started.ConversationId, started.MessageId), (run.Id, run.ConversationId, run.MessageId));
        Assert.Equal((fixture.Actor, AgentRunOrigin.Browser, fixture.Session, fixture.Session), (run.EffectiveActorId, run.Origin, run.ContinuityId, run.CredentialReference));
        Assert.Equal(((long)(RepositoryPermissions.MetadataRead | RepositoryPermissions.CodeRead | RepositoryPermissions.DependenciesRead
            | RepositoryPermissions.SecurityRead), 0L, true), (run.Authority.RepositoryPermissions, run.Authority.TenantPermissions, run.Authority.AllRepositories));
        Assert.Equal((40, 1, 0, 1L, (AgentRunOutcome?)null), (run.ModelCallBudget, run.FinalCallsReserved, run.ModelCallsAdmitted, run.LastEventSequence, run.Outcome));
        var root = await db.AgentInstances.SingleAsync(Ct);
        Assert.Equal((AgentInstanceState.Runnable, 0, 0L, true, (Guid?)null), (root.State, root.Depth, await ExecutionTestHost.EpochAsync(host, root.AgentInstanceId), root.FinalCallReserved, root.ParentInvocationId));
        var message = await db.ConversationMessages.SingleAsync(Ct);
        Assert.Equal((1, 1), (message.Ordinal, message.ProfileVersion));

        AiPromptDefinition Definition(AgentComposition composition) => (from prompt in db.AgentRunPrompts join definition in db.AiPromptDefinitions on prompt.PromptHash equals definition.Hash
                                                                        where prompt.Composition == composition select definition).Single();
        string Prompt(AgentComposition composition) => Definition(composition).Text;
        Assert.Equal(["identity", "grounding", "tool_use", "citations", "delegation", "files", "output", "profile_instructions"],
            Definition(AgentComposition.Main).Sections.Select(x => x.Id));
        Assert.Contains("Prefer &lt;short&gt; answers.", Prompt(AgentComposition.Main));
        string[] Tools(AgentComposition composition) => [.. from tool in db.AgentRunTools join definition in db.AiToolDefinitions on tool.ToolDefinitionHash equals definition.Hash
                                                             where tool.Composition == composition orderby tool.Ordinal select definition.Name];
        Assert.Equal(CoreTools.Names, Tools(AgentComposition.Main));
        // A depth of 2 reaches both subagent compositions: without return_artifact, and at the last level also without delegate.
        Assert.Equal(CoreTools.Names.Where(x => x != FileTools.ReturnArtifact), Tools(AgentComposition.Subagent));
        Assert.Equal(CoreTools.Names.Where(x => x != FileTools.ReturnArtifact && x != CoreTools.Delegate), Tools(AgentComposition.LastLevelSubagent));
        Assert.Contains("<delegation>", Prompt(AgentComposition.Subagent));
        Assert.DoesNotContain("<delegation>", Prompt(AgentComposition.LastLevelSubagent));
        // Each prompt is stored with its own sections: the last level leaves delegation out.
        Assert.Contains(Definition(AgentComposition.Subagent).Sections, x => x.Id == "delegation");
        Assert.Contains(Definition(AgentComposition.LastLevelSubagent).Omissions, x => x.Id == "delegation" && x.Reason == "delegate unavailable");
        Assert.Equal(AgentComposition.Main, root.Composition);
        var transcript = await db.AgentTranscript.OrderBy(x => x.Ordinal).ToArrayAsync(Ct);
        Assert.StartsWith("<run_context>", Assert.IsType<TranscriptRuntimeNote>(transcript[0]).Text);
        Assert.Equal("Where is the index built?", Assert.IsType<TranscriptUserInput>(transcript[1]).Text);
        var stored = await db.AgentStreamEvents.SingleAsync(Ct);
        Assert.Equal((1L, AgentEventKind.StateChanged), (stored.Sequence, stored.Kind));
        Assert.Equal(AgentRunStatus.Queued, Assert.IsType<RunStateChangedEvent>(stored.Payload).Status);
        Assert.Equal(run.Id.ToString(), (await db.AuditEvents.SingleAsync(x => x.Action == "ai.run.started", Ct)).SubjectKey);
        Assert.Equal(1, await DueAsync(host, db));
    }

    // Identical composition inputs render byte-identical prompts, stored once per tenant and referenced by every run.
    [Fact]
    public async Task Runs_with_identical_inputs_share_their_stored_prompts()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await StartAsync(fixture);
        await Invoke(host, Start(seeded.Profile), fixture.Authority);
        await Invoke(host, Start(seeded.Profile), fixture.Authority);
        await using var db = fixture.TenantDb();
        Assert.Equal((2, 6, 3), (await db.AgentRuns.CountAsync(Ct), await db.AgentRunPrompts.CountAsync(Ct), await db.AiPromptDefinitions.CountAsync(Ct)));
        Assert.All(await db.AgentRunPrompts.GroupBy(x => x.Composition).Select(x => x.Select(y => y.PromptHash).Distinct().Count()).ToArrayAsync(Ct),
            count => Assert.Equal(1, count));
    }

    // Repeats of one client message ID serialize on it; every repeat returns the stored message and run.
    [Fact]
    public async Task Concurrent_identical_starts_create_one_message_and_run()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await StartAsync(fixture);
        var request = Start(seeded.Profile);
        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Invoke(host, request, fixture.Authority), Ct)));
        Assert.Single(responses.Select(x => (x.ConversationId, x.MessageId, x.RunId)).Distinct());
        await using var db = fixture.TenantDb();
        Assert.Equal((1, 1, 1, 1), (await db.Conversations.CountAsync(Ct), await db.ConversationMessages.CountAsync(Ct), await db.AgentRuns.CountAsync(Ct),
            await DueAsync(host, db)));
        Assert.Equal(1, await db.AuditEvents.CountAsync(x => x.Action == "ai.run.started", Ct));
        Assert.Equal(StartAgentRunOutcome.ClientMessageConflict, (await Invoke(host, request with { Text = "Another question" }, fixture.Authority)).Outcome);
    }

    // Inside the start's transaction the rows exist and the root instance is due; after the failed commit neither is.
    [Fact]
    public async Task A_failed_start_rolls_back_its_rows_and_its_due_instance()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var failure = new FailStartCommit();
        using var host = await StartAsync(fixture, failure);
        failure.Host = host;
        await InvocationFailures.InternalAsync<InjectedCommitFailure>(() => Invoke(host, Start(seeded.Profile), fixture.Authority));
        Assert.True(failure.Observed);
        await using var check = fixture.TenantDb();
        Assert.Equal((0, 0, 0, 0, 0, 0), (await check.Conversations.CountAsync(Ct), await check.AgentRuns.CountAsync(Ct), await check.AiToolDefinitions.CountAsync(Ct),
            await check.AiPromptDefinitions.CountAsync(Ct), await check.AgentInstances.CountAsync(Ct), await DueAsync(host, check)));
        Assert.False(await check.AuditEvents.AnyAsync(x => x.Action == "ai.run.started", Ct));
    }

    [Theory]
    [InlineData(AiLimitScope.Actor)] [InlineData(AiLimitScope.Tenant)]
    public async Task A_start_at_a_monthly_limit_returns_the_limit_and_stores_nothing(AiLimitScope scope)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture, price: 1m);
        var month = new DateOnly(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1);
        await using (var db = fixture.TenantDb())
        {
            db.AiTenantSettings.Add(new() { TenantId = fixture.Tenant, Revision = 1, TenantMonthlyLimit = scope == AiLimitScope.Tenant ? 5m : null,
                ActorMonthlyLimit = scope == AiLimitScope.Actor ? 2m : null });
            if (scope == AiLimitScope.Tenant) db.AiTenantMonthlySpend.Add(new() { TenantId = fixture.Tenant, Month = month, Amount = 5m });
            else db.AiActorMonthlySpend.Add(new() { TenantId = fixture.Tenant, ActorId = fixture.Actor, Month = month, Amount = 2.5m });
            await db.SaveChangesAsync(Ct);
        }
        using var host = await StartAsync(fixture);
        var response = await Invoke(host, Start(seeded.Profile), fixture.Authority);
        Assert.Equal((StartAgentRunOutcome.LimitExceeded, scope, (Guid?)null), (response.Outcome, response.Limit!.Scope, response.RunId));
        Assert.Equal(new DateTimeOffset(month.AddMonths(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), response.Limit.ResetsAt);
        await using var check = fixture.TenantDb();
        Assert.Equal((0, 0, 0, 0), (await check.Conversations.CountAsync(Ct), await check.ConversationMessages.CountAsync(Ct), await check.AgentRuns.CountAsync(Ct),
            await DueAsync(host, check)));
        // An override above the spend restores the actor's capacity for the next check.
        if (scope == AiLimitScope.Actor)
        {
            await using (var db = fixture.TenantDb())
            {
                db.AiActorSpendingLimits.Add(new() { TenantId = fixture.Tenant, ActorId = fixture.Actor, MonthlyLimit = 3m });
                await db.SaveChangesAsync(Ct);
            }
            Assert.Equal(StartAgentRunOutcome.Started, (await Invoke(host, Start(seeded.Profile), fixture.Authority)).Outcome);
        }
    }

    [Fact]
    public async Task A_conversation_runs_one_run_at_a_time_and_is_private_to_its_owner()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await StartAsync(fixture);
        var first = await Invoke(host, Start(seeded.Profile), fixture.Authority);
        var next = Start(seeded.Profile) with { ConversationId = first.ConversationId };
        Assert.Equal(StartAgentRunOutcome.ConversationBusy, (await Invoke(host, next, fixture.Authority)).Outcome);
        var member = fixture.Authority with { ActorId = fixture.OtherActor };
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, next, member))).Code);

        await using (var db = fixture.TenantDb())
        {
            await db.AgentRuns.ExecuteUpdateAsync(x => x.SetProperty(r => r.Outcome, AgentRunOutcome.Completed).SetProperty(r => r.CompletedAt, DateTimeOffset.UtcNow), Ct);
        }
        var second = await Invoke(host, next, fixture.Authority);
        Assert.Equal(first.ConversationId, second.ConversationId);
        await using var check = fixture.TenantDb();
        var notes = await check.AgentTranscript.OfType<TranscriptRuntimeNote>().Select(x => x.Text).ToArrayAsync(Ct);
        Assert.Single(notes, x => x.Contains("<since_previous_message>", StringComparison.Ordinal));
        Assert.Equal(2, (await check.Conversations.SingleAsync(Ct)).MessageCount);
    }

    [Fact]
    public async Task Profiles_available_to_groups_are_not_disclosed_to_other_members()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture, AgentProfileAvailability.Groups);
        using var host = await StartAsync(fixture);
        var member = fixture.Authority with { ActorId = fixture.OtherActor };
        Assert.Equal(StartAgentRunOutcome.ProfileUnavailable, (await Invoke(host, Start(seeded.Profile), member)).Outcome);
        Assert.Equal(StartAgentRunOutcome.Started, (await Invoke(host, Start(seeded.Profile), fixture.Authority)).Outcome);
    }

    // A started run keeps the profile captured at its start; new requests and retries are refused with nothing stored.
    [Fact]
    public async Task A_deleted_profile_refuses_new_requests_and_retries_and_leaves_started_runs()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await StartAsync(fixture);
        var invoker = host.Services.GetRequiredService<OperationInvoker>();
        var trusted = new TrustedInvocation(AccessTransport.TestSender(), fixture.Authority);
        var started = await Invoke(host, Start(seeded.Profile), fixture.Authority);
        long revision;
        await using (var db = fixture.TenantDb())
            revision = (await db.AgentProfiles.SingleAsync(x => x.ProfileId == seeded.Profile, Ct)).Revision;
        await invoker.InvokeAsync(new DeleteAiProfileRequest { ProfileId = seeded.Profile, ExpectedRevision = revision }, trusted, Ct);

        await using (var db = fixture.TenantDb())
            Assert.Null((await db.AgentRuns.SingleAsync(Ct)).Outcome);
        Assert.Equal(StartAgentRunOutcome.ProfileUnavailable, (await Invoke(host, Start(seeded.Profile), fixture.Authority)).Outcome);
        await using (var db = fixture.TenantDb())
            await db.AgentRuns.ExecuteUpdateAsync(x => x.SetProperty(r => r.Outcome, AgentRunOutcome.Cancelled).SetProperty(r => r.CompletedAt, DateTimeOffset.UtcNow), Ct);
        Assert.Equal(StartAgentRunOutcome.ProfileUnavailable,
            (await invoker.InvokeAsync(new RetryAgentRunRequest { RunId = started.RunId!.Value, ProfileId = seeded.Profile }, trusted, Ct)).Outcome);
        await using var check = fixture.TenantDb();
        Assert.Equal((1, 1), (await check.AgentRuns.CountAsync(Ct), await check.ConversationMessages.CountAsync(Ct)));
    }

    [Fact]
    public async Task Selected_sources_resolve_to_readable_repositories_and_requests_only_lower_budgets()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        long own, foreign;
        await using (var db = fixture.TenantDb())
        {
            var repository = CatalogTestData.NewRepository(fixture.Tenant, "team/main");
            db.Add(repository); await db.SaveChangesAsync(Ct); own = repository.RepositoryId;
        }
        await using (var db = fixture.TenantDb(fixture.OtherTenant))
        {
            var repository = CatalogTestData.NewRepository(fixture.OtherTenant, "team/foreign");
            db.Add(repository); await db.SaveChangesAsync(Ct); foreign = repository.RepositoryId;
        }
        using var host = await StartAsync(fixture);
        AiSourceRestriction Only(long id) => new() { Mode = AiSourceMode.Only, RepositoryIds = [id] };
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() =>
            Invoke(host, Start(seeded.Profile) with { Sources = Only(foreign) }, fixture.Authority))).Code);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() =>
            Invoke(host, Start(seeded.Profile) with { Limits = new() { ModelCallBudget = 41 } }, fixture.Authority))).Code);
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() =>
            Invoke(host, Start(seeded.Profile) with { Limits = new() { CostCap = 1m } }, fixture.Authority))).Code);

        await Invoke(host, Start(seeded.Profile) with { Sources = Only(own), Limits = new() { ModelCallBudget = 5, MaximumSubagentDepth = 0 } }, fixture.Authority);
        await using var check = fixture.TenantDb();
        var run = await check.AgentRuns.SingleAsync(Ct);
        Assert.Equal((false, 5, 0), (run.Authority.AllRepositories, run.ModelCallBudget, run.MaximumDepth));
        Assert.Equal([own], run.Authority.RepositoryIds);
        // Without depth, delegate leaves the tool list (the catalog tools, run_script and the file tools) and its prompt section.
        Assert.Equal(17, await check.AgentRunTools.CountAsync(Ct));
        Assert.Equal([AgentComposition.Main], await check.AgentRunPrompts.Select(x => x.Composition).ToArrayAsync(Ct));
        Assert.Contains((await check.AiPromptDefinitions.SingleAsync(Ct)).Omissions, x => x.Id == "delegation");
        // The run context names the selected sources canonically.
        Assert.Contains("<repository>github.com/corfedo/team/main</repository>", (await check.AgentTranscript.OfType<TranscriptRuntimeNote>().SingleAsync(Ct)).Text);
    }

    // A run reads the repositories of the caller's personal and the workspace contexts; another member's personal context does not exist
    // for the caller. Conversation reads name both.
    [Fact]
    public async Task Selected_contexts_include_workspace_contexts_but_not_other_members_contexts()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        long own, shared;
        Guid personal = Guid.NewGuid(), workspace = Guid.NewGuid(), others = Guid.NewGuid();
        await using (var db = fixture.TenantDb())
        {
            var (first, second) = (CatalogTestData.NewRepository(fixture.Tenant, "team/main"), CatalogTestData.NewRepository(fixture.Tenant, "team/shared"));
            db.AddRange(first, second); await db.SaveChangesAsync(Ct); (own, shared) = (first.RepositoryId, second.RepositoryId);
            db.SavedRepositoryContexts.AddRange(new() { TenantId = fixture.Tenant, ContextId = personal, ActorId = fixture.Actor, Name = "Mine" },
                new() { TenantId = fixture.Tenant, ContextId = workspace, ActorId = null, Name = "Shared" },
                new() { TenantId = fixture.Tenant, ContextId = others, ActorId = fixture.OtherActor, Name = "Theirs" });
            await db.SaveChangesAsync(Ct);
            db.SavedContextRepositories.AddRange(new() { TenantId = fixture.Tenant, ContextId = personal, RepositoryId = own },
                new() { TenantId = fixture.Tenant, ContextId = workspace, RepositoryId = shared }, new() { TenantId = fixture.Tenant, ContextId = others, RepositoryId = own });
            await db.SaveChangesAsync(Ct);
        }
        using var host = await StartAsync(fixture);
        AiSourceRestriction Contexts(params Guid[] ids) => new() { Mode = AiSourceMode.Only, SavedContextIds = ids };
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() =>
            Invoke(host, Start(seeded.Profile) with { Sources = Contexts(others) }, fixture.Authority))).Code);

        var started = await Invoke(host, Start(seeded.Profile) with { Sources = Contexts(personal, workspace) }, fixture.Authority);
        await using (var check = fixture.TenantDb())
            Assert.Equal([own, shared], (await check.AgentRuns.SingleAsync(Ct)).Authority.RepositoryIds.Order());
        var read = await ExecutionTestHost.Invoke(host, new GetConversationRequest { ConversationId = started.ConversationId!.Value }, fixture.Authority);
        Assert.Equal(["Mine", "Shared"], Assert.Single(read.Messages).Sources.SavedContexts.Select(x => x.Name));
    }

    [Fact]
    public async Task Context_references_are_checked_against_access_the_selected_sources_and_the_conversation()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        long own, other, foreign;
        await using (var db = fixture.TenantDb())
        {
            var (first, second) = (CatalogTestData.NewRepository(fixture.Tenant, "team/main"), CatalogTestData.NewRepository(fixture.Tenant, "team/other"));
            db.AddRange(first, second); await db.SaveChangesAsync(Ct); (own, other) = (first.RepositoryId, second.RepositoryId);
        }
        await using (var db = fixture.TenantDb(fixture.OtherTenant))
        {
            var repository = CatalogTestData.NewRepository(fixture.OtherTenant, "team/foreign");
            db.Add(repository); await db.SaveChangesAsync(Ct); foreign = repository.RepositoryId;
        }
        using var host = await StartAsync(fixture);
        AiContextReference Directory(long repository) => new() { Kind = AiContextReferenceKind.Directory, RepositoryId = repository, Revision = "abcdef0", Path = "src", Label = "src/" };
        async Task<FailureCode> Refused(StartAgentRunRequest request) =>
            (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, request, fixture.Authority))).Code;

        Assert.Equal(FailureCode.NotFound, await Refused(Start(seeded.Profile) with { ContextReferences = [Directory(foreign)] }));
        Assert.Equal(FailureCode.NotFound, await Refused(Start(seeded.Profile) with
        {
            ContextReferences = [new() { Kind = AiContextReferenceKind.Finding, RepositoryId = foreign, FindingId = 1, Label = "finding" }]
        }));
        Assert.Equal(FailureCode.InvalidArgument, await Refused(Start(seeded.Profile) with
        {
            Sources = new() { Mode = AiSourceMode.Only, RepositoryIds = [own] }, ContextReferences = [Directory(other)]
        }));
        // A new conversation has nothing to quote.
        Assert.Equal(FailureCode.NotFound, await Refused(Start(seeded.Profile) with
        {
            ContextReferences = [new() { Kind = AiContextReferenceKind.Quote, Text = "three times", RunId = Guid.NewGuid(), Label = "three times" }]
        }));

        var started = await Invoke(host, Start(seeded.Profile) with
        {
            Sources = new() { Mode = AiSourceMode.Only, RepositoryIds = [own] },
            ContextReferences =
            [
                Directory(own), new() { Kind = AiContextReferenceKind.Finding, RepositoryId = own, FindingId = 4, Label = "GHSA-1 · lodash" },
                new() { Kind = AiContextReferenceKind.Search, Text = "retry", CaseSensitive = false, Label = "retry" },
                new() { Kind = AiContextReferenceKind.Package, Ecosystem = Corfedo.Contracts.Dependencies.DependencyEcosystem.Npm, PackageName = "lodash", Label = "lodash" }
            ]
        }, fixture.Authority);
        await using (var db = fixture.TenantDb())
        {
            await db.AgentRuns.ExecuteUpdateAsync(x => x.SetProperty(r => r.Outcome, AgentRunOutcome.Completed).SetProperty(r => r.CompletedAt, DateTimeOffset.UtcNow), Ct);
            Assert.Equal([ContextReferenceKind.Directory, ContextReferenceKind.Finding, ContextReferenceKind.Search, ContextReferenceKind.Package],
                (await db.ConversationMessages.SingleAsync(Ct)).ContextReferences.Select(x => x.Kind));
        }

        // A follow-up quotes the answer and a diagram node of the first message; another conversation's run cannot be quoted.
        var quote = new AiContextReference { Kind = AiContextReferenceKind.Quote, Text = "Retries <three> times", RunId = started.RunId, Label = "Retries" };
        var node = new AiContextReference { Kind = AiContextReferenceKind.DiagramNode, Title = "Indexing", MessageId = started.MessageId, Label = "Claim" };
        var elsewhere = await Invoke(host, Start(seeded.Profile), fixture.Authority);
        await using (var db = fixture.TenantDb())
            await db.AgentRuns.ExecuteUpdateAsync(x => x.SetProperty(r => r.Outcome, AgentRunOutcome.Completed).SetProperty(r => r.CompletedAt, DateTimeOffset.UtcNow), Ct);
        Assert.Equal(FailureCode.NotFound, await Refused(Start(seeded.Profile) with { ConversationId = elsewhere.ConversationId, ContextReferences = [quote] }));
        await Invoke(host, Start(seeded.Profile) with { ConversationId = started.ConversationId, ContextReferences = [quote, node] }, fixture.Authority);
        await using var check = fixture.TenantDb();
        var notes = await check.AgentTranscript.OfType<TranscriptRuntimeNote>().Select(x => x.Text).ToArrayAsync(Ct);
        Assert.Single(notes, x => x.Contains("""<reference kind="quote" from="your earlier answer">Retries &lt;three&gt; times</reference>""", StringComparison.Ordinal)
            && x.Contains("""<reference kind="diagram_node" diagram="Indexing" from="an earlier user message">Claim</reference>""", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_request_narrows_the_tools_and_lowers_the_per_call_limits()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await StartAsync(fixture);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() =>
            Invoke(host, Start(seeded.Profile) with { Tools = ["write_file"] }, fixture.Authority))).Code);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() =>
            Invoke(host, Start(seeded.Profile) with { Limits = new() { OutputTokensPerCall = 8193 } }, fixture.Authority))).Code);

        await Invoke(host, Start(seeded.Profile) with
        {
            Tools = [CoreTools.ListTree, CoreTools.ReadFile], Limits = new() { ToolCallsPerResponse = 2, OutputTokensPerCall = 1024 }
        }, fixture.Authority);
        await using var check = fixture.TenantDb();
        var run = await check.AgentRuns.SingleAsync(Ct);
        Assert.Equal((2, 1024), (run.ToolCallsPerResponse, run.OutputTokensPerCall));
        var tools = await (from tool in check.AgentRunTools join definition in check.AiToolDefinitions on tool.ToolDefinitionHash equals definition.Hash
                           orderby tool.Ordinal select definition.Name).ToArrayAsync(Ct);
        // list_repositories comes with every code tool, whether or not the request names it.
        Assert.Equal([CoreTools.ListRepositories, CoreTools.ReadFile, CoreTools.ListTree], tools);
        var prompt = await check.AiPromptDefinitions.Select(x => x.Text).SingleAsync(Ct);
        Assert.Contains("use read_file", prompt);
        Assert.Contains("use list_repositories", prompt);
        Assert.DoesNotContain("search_code", prompt);
    }

    // Under a cost cap every model the run can call needs a price; the subagent model is one only while the run offers delegate.
    [Fact]
    public async Task An_unpriced_subagent_model_blocks_only_runs_that_can_delegate()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture, price: 1m, costCap: 5m, subagentModel: "claude-opus-5-5");
        using var host = await StartAsync(fixture);
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, Start(seeded.Profile), fixture.Authority))).Code);

        await Invoke(host, Start(seeded.Profile) with { Tools = [CoreTools.SearchCode] }, fixture.Authority);
        await using var check = fixture.TenantDb();
        Assert.Null((await check.AgentRuns.SingleAsync(Ct)).SubagentModel);
    }

    // A message that continued a conversation is not a repeat of a request that starts a new one.
    [Fact]
    public async Task A_repeat_matches_the_conversation_its_message_was_sent_to()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await StartAsync(fixture);
        var first = await Invoke(host, Start(seeded.Profile), fixture.Authority);
        await using (var db = fixture.TenantDb())
            await db.AgentRuns.ExecuteUpdateAsync(x => x.SetProperty(r => r.Outcome, AgentRunOutcome.Completed).SetProperty(r => r.CompletedAt, DateTimeOffset.UtcNow), Ct);
        var next = Start(seeded.Profile) with { ConversationId = first.ConversationId };
        var second = await Invoke(host, next, fixture.Authority);
        Assert.Equal(StartAgentRunOutcome.ClientMessageConflict, (await Invoke(host, next with { ConversationId = null }, fixture.Authority)).Outcome);
        Assert.Equal(second.RunId, (await Invoke(host, next, fixture.Authority)).RunId);
    }

    // A repeat compares the whole request as sent; an omitted profile is the tenant default at the first start and stays its own value.
    [Fact]
    public async Task A_message_without_a_profile_uses_the_default_and_its_repeat_compares_the_whole_request()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await StartAsync(fixture);
        var request = Start(seeded.Profile) with { ProfileId = null };
        Assert.Equal(StartAgentRunOutcome.NoProfile, (await Invoke(host, request, fixture.Authority)).Outcome);
        await using (var db = fixture.TenantDb())
        {
            db.AiTenantSettings.Add(new() { TenantId = fixture.Tenant, Revision = 1, DefaultProfileId = seeded.Profile });
            await db.SaveChangesAsync(Ct);
        }
        var started = await Invoke(host, request, fixture.Authority);
        Assert.Equal((StartAgentRunOutcome.Started, (Guid?)seeded.Profile), (started.Outcome, started.ProfileId));

        // The default changes; a repeat without a profile still returns the message and run, and every other difference is a conflict.
        await using (var db = fixture.TenantDb())
            await db.AiTenantSettings.ExecuteUpdateAsync(x => x.SetProperty(s => s.DefaultProfileId, (Guid?)null), Ct);
        Assert.Equal((started.MessageId, started.RunId, (Guid?)seeded.Profile), await Repeat(request));
        foreach (var changed in new[]
                 {
                     request with { ProfileId = seeded.Profile }, request with { Tools = [] }, request with { Limits = new() { ModelCallBudget = 5 } },
                     request with { OutputSchema = """{"type":"object"}""" }, request with { Sources = new() { Mode = AiSourceMode.Only, RepositoryIds = [1] } },
                     request with { ClientTools = [new() { Name = "open_file", Description = "Opens a file.", ParametersSchema = """{"type":"object"}""" }] }
                 })
            Assert.Equal(StartAgentRunOutcome.ClientMessageConflict, (await Invoke(host, changed, fixture.Authority)).Outcome);
        await using var check = fixture.TenantDb();
        Assert.Equal(1, await check.ConversationMessages.CountAsync(Ct));

        async Task<(Guid?, Guid?, Guid?)> Repeat(StartAgentRunRequest repeat)
        {
            var response = await Invoke(host, repeat, fixture.Authority);
            return (response.MessageId, response.RunId, response.ProfileId);
        }
    }

    // A run holds at most what the starting credential delegates: without code read it has no code tools and no dynamic repository set.
    [Fact]
    public async Task A_credential_without_code_read_starts_a_run_without_code_tools()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await StartAsync(fixture);
        var metadataOnly = fixture.Authority with { Permissions = fixture.Authority.Permissions with { Repository = RepositoryPermissions.MetadataRead } };
        await Invoke(host, Start(seeded.Profile), metadataOnly);
        await using var check = fixture.TenantDb();
        var run = await check.AgentRuns.SingleAsync(Ct);
        Assert.Equal((0L, false), (run.Authority.RepositoryPermissions, run.Authority.AllRepositories));
        Assert.Empty(run.Authority.RepositoryIds);
        var tools = await (from tool in check.AgentRunTools join definition in check.AiToolDefinitions on tool.ToolDefinitionHash equals definition.Hash
                           where tool.Composition == AgentComposition.Main select definition.Name).ToArrayAsync(Ct);
        // The file tools need no repository permission.
        Assert.Equal([CoreTools.Delegate, .. FileTools.Names.Order(StringComparer.Ordinal)], tools.Order(StringComparer.Ordinal));
    }

    // The code tools' scope qualifiers read dependencies and security findings only when the starting credential delegates those reads.
    [Fact]
    public async Task A_run_reads_dependencies_and_security_only_as_the_credential_delegates()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await StartAsync(fixture);
        var withDependencies = fixture.Authority with
        {
            Permissions = fixture.Authority.Permissions with
            {
                Repository = RepositoryPermissions.MetadataRead | RepositoryPermissions.CodeRead | RepositoryPermissions.DependenciesRead
                    | RepositoryPermissions.IndexingRead
            }
        };
        await Invoke(host, Start(seeded.Profile), withDependencies);
        await using var check = fixture.TenantDb();
        Assert.Equal((long)(RepositoryPermissions.MetadataRead | RepositoryPermissions.CodeRead | RepositoryPermissions.DependenciesRead),
            (await check.AgentRuns.SingleAsync(Ct)).Authority.RepositoryPermissions);
    }

    // A client tool may not shadow a core tool, and its parameters are a valid JSON Schema of an object.
    [Theory]
    [InlineData(CoreTools.ReadFile, """{"type":"object"}""")]
    [InlineData("open_editor", """{"type":5}""")]
    [InlineData("open_editor", """{"type":"object","properties":{"path":{"$ref":"#/$defs/missing"}}}""")]
    [InlineData("open_editor", """{"type":"string"}""")]
    [InlineData("open_editor", "not json")]
    public async Task A_client_tool_with_a_core_name_or_an_unusable_schema_is_rejected_and_stores_nothing(string name, string schema)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await StartAsync(fixture);
        var request = Start(seeded.Profile) with { ClientTools = [new() { Name = name, Description = "A caller tool.", ParametersSchema = schema }] };
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, request, fixture.Authority))).Code);
        await using var check = fixture.TenantDb();
        Assert.Equal((0, 0, 0, 0), (await check.Conversations.CountAsync(Ct), await check.ConversationMessages.CountAsync(Ct),
            await check.AgentRuns.CountAsync(Ct), await check.AiToolDefinitions.CountAsync(Ct)));
    }

    [Theory]
    [InlineData("""{"type":5}""")]
    [InlineData("""{"$ref":"https://example.com/schema.json"}""")]
    [InlineData("""{"$schema":"http://json-schema.org/draft-07/schema#","type":"object"}""")]
    [InlineData("not json")]
    [InlineData(null)]
    public async Task An_unusable_or_oversized_output_schema_is_rejected_and_stores_nothing(string? schema)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await StartAsync(fixture);
        var oversized = $$"""{"type":"object","description":"{{new string('x', StartAgentRunRequest.MaximumOutputSchemaBytes)}}"}""";
        var request = Start(seeded.Profile) with { OutputSchema = schema ?? oversized };
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, request, fixture.Authority))).Code);
        await using var check = fixture.TenantDb();
        Assert.Equal((0, 0), (await check.ConversationMessages.CountAsync(Ct), await check.AgentRuns.CountAsync(Ct)));
    }

    private static StartAgentRunRequest Start(Guid profile) => new() { ClientMessageId = Guid.NewGuid(), Text = "Where is the index built?", ProfileId = profile };

    private static Task<int> DueAsync(IHost host, Corfedo.Data.Context.CorfedoDbContext db) => ExecutionTestHost.DueAsync(host, db);

    private static async Task<StartAgentRunResponse> Invoke(IHost host, StartAgentRunRequest request, InvocationAuthority authority) =>
        await host.Services.GetRequiredService<OperationInvoker>().InvokeAsync(request, new TrustedInvocation(AccessTransport.TestSender(), authority), Ct);

    // Fails the commit of the start's transaction after observing its runs and due instances inside it.
    private sealed class FailStartCommit : DbTransactionInterceptor
    {
        public bool Observed { get; private set; }
        // The host whose Corfedo Work reads the instances' lease fields in the committing transaction.
        public IHost? Host { get; set; }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData data,
            InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (data.Context?.ChangeTracker.Entries<AgentRun>().Any() != true) return result;
            await using var command = transaction.Connection!.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """SELECT count(*)::int FROM ai.runs""";
            var runs = (int)(await command.ExecuteScalarAsync(cancellationToken))!;
            command.CommandText = """SELECT "AgentInstanceId" FROM ai.agent_instances""";
            var instances = new List<Guid>();
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
                while (await reader.ReadAsync(cancellationToken)) instances.Add(reader.GetGuid(0));
            var leases = await Host!.Services.GetRequiredService<LeaseOperations>().ReadManyAsync(transaction, ExecutionTestHost.Source(Host), instances, cancellationToken);
            Assert.Equal((1, 1), (runs, leases.Values.Count(x => x.DueAt is not null)));
            Observed = true;
            throw new InjectedCommitFailure();
        }
    }

    private static async Task<IHost> StartAsync(IdentityFixture fixture, IInterceptor? interceptor = null)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway, interceptor, AccessTestHost.GatewayAndAiApi);
        await host.StartAsync(Ct);
        return host;
    }
}
