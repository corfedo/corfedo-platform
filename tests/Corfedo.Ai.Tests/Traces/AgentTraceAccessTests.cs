using Corfedo.Ai.Traces;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Audit;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Ai.Tests.Traces;

/// <summary>Which levels of a run's trace each viewer receives through the Own runs and Every run paths.</summary>
[Trait("Category", "Integration")]
public sealed class AgentTraceAccessTests
{
    private const AiTraceLevels Structure = AiTraceLevels.Structure, Content = AiTraceLevels.Content, SystemPrompt = AiTraceLevels.SystemPrompt,
        Costs = AiTraceLevels.Costs;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // By default a member sees Structure, Content and Costs of their own runs and no system prompt; another member, who holds no
    // AgentTracesRead, finds neither the run nor its list. Lowering the Own runs row applies on the next read.
    [Fact]
    public async Task Owners_see_their_runs_at_the_own_runs_levels_and_other_members_see_nothing()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel().Answer("Built in the writer."));
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, text: "Where is the index built?")).RunId!.Value;
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        var trace = await Trace(host, run, fixture.Authority);
        Assert.Equal((Structure | Content | Costs, "Where is the index built?", true), (trace.Levels, trace.Run.ConversationTitle, trace.Run.ConversationOwned));
        Assert.Equal((1, "Where is the index built?"), (trace.Run.Turn, trace.Run.Question));
        Assert.NotNull(trace.Run.CostCommitted);
        var inputs = (await Node(host, run, "run", fixture.Authority)).Inputs!;
        Assert.Equal(("Where is the index built?", (string?)null), (inputs.Message, inputs.SystemPrompt));
        Assert.Contains("identity", inputs.IncludedSections);
        var mine = await List(host, new() { Scope = AiTraceScope.Own }, fixture.Authority);
        Assert.Equal((run, Structure | Content | Costs, AiTraceLevels.None), (Assert.Single(mine.Runs).RunId, mine.OwnRuns, mine.EveryRun));
        Assert.Equal((1, "Where is the index built?"), (mine.Runs[0].Turn, mine.Runs[0].Question));
        Assert.Equal("Where is the index built?", Assert.Single((await List(host, new() { Scope = AiTraceScope.Own, Query = "INDEX" }, fixture.Authority)).Runs).ConversationTitle);
        Assert.Empty((await List(host, new() { Scope = AiTraceScope.Own, Query = "claims" }, fixture.Authority)).Runs);
        Assert.Equal(0, await ViewsAsync(fixture));

        var member = fixture.Authority with { ActorId = fixture.OtherActor };
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() => Trace(host, run, member))).Code);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => Trace(host, run, member, AiTraceScope.All))).Code);
        Assert.Empty((await List(host, new() { Scope = AiTraceScope.Own }, member)).Runs);
        Assert.Equal(FailureCode.PermissionDenied,
            (await Assert.ThrowsAsync<OperationFailure>(() => List(host, new() { Scope = AiTraceScope.All }, member))).Code);

        await ExecutionTestHost.Invoke(host, new SetAgentTraceLevelsRequest { OwnRuns = Structure, EveryRun = AiTraceLevels.None, ExpectedRevision = 0 }, fixture.Authority);
        trace = await Trace(host, run, fixture.Authority);
        Assert.Equal((Structure, (string?)null, (decimal?)null), (trace.Levels, trace.Run.ConversationTitle, trace.Run.CostCommitted));
        Assert.Equal((1, (string?)null), (trace.Run.Turn, trace.Run.Question));
        Assert.All(trace.Nodes, x => Assert.Null(x.Cost ?? x.TotalCost));
        var structure = Assert.Single((await List(host, new() { Scope = AiTraceScope.Own }, fixture.Authority)).Runs);
        Assert.Equal((1, (string?)null, (string?)null), (structure.Turn, structure.Question, structure.ConversationTitle));
        Assert.Null((await Node(host, run, "run", fixture.Authority)).Inputs!.Message);
    }

    // Holders of AgentTracesRead see another member's run only at the Every run levels, in the All scope, with the system prompt for holders
    // of AiManage. Content and System prompt of that run are audited once per viewer, run and level within the hour.
    [Fact]
    public async Task Every_run_levels_apply_to_other_actors_runs_and_disclosed_content_is_audited_once()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var member = fixture.Authority with { ActorId = fixture.OtherActor };
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel().Answer("Built in the writer."));
        var started = await ExecutionTestHost.Invoke(host, new StartAgentRunRequest
        {
            ClientMessageId = Guid.NewGuid(), Text = "A member's question", ProfileId = seeded.Profile
        }, member);
        var run = started.RunId!.Value;
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        Assert.Equal(FailureCode.PermissionDenied,
            (await Assert.ThrowsAsync<OperationFailure>(() => Trace(host, run, fixture.Authority, AiTraceScope.All))).Code);
        Assert.Equal(FailureCode.PermissionDenied,
            (await Assert.ThrowsAsync<OperationFailure>(() => List(host, new() { Scope = AiTraceScope.All }, fixture.Authority))).Code);

        await ChangeAsync(host, fixture, Structure);
        // Another member's run is outside the caller's own runs, whatever the caller's levels on every run.
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() => Trace(host, run, fixture.Authority))).Code);
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() => Node(host, run, "run", fixture.Authority))).Code);
        var trace = await Trace(host, run, fixture.Authority, AiTraceScope.All);
        Assert.Equal((Structure | SystemPrompt, (string?)null, false), (trace.Levels, trace.Run.ConversationTitle, trace.Run.ConversationOwned));
        Assert.Equal((1, (string?)null), (trace.Run.Turn, trace.Run.Question));
        Assert.All(trace.Nodes, x => Assert.Null(x.Arguments));
        var inputs = (await Node(host, run, "run", fixture.Authority, AiTraceScope.All)).Inputs!;
        Assert.Null(inputs.Message);
        Assert.Contains("<grounding>", inputs.SystemPrompt);
        var all = await List(host, new() { Scope = AiTraceScope.All }, fixture.Authority);
        Assert.Equal((run, (string?)null, (decimal?)null), (Assert.Single(all.Runs).RunId, all.Runs[0].ConversationTitle, all.Runs[0].Cost));
        Assert.Equal([AiRunOrigin.Browser], all.Origins);
        Assert.Equal(FailureCode.PermissionDenied,
            (await Assert.ThrowsAsync<OperationFailure>(() => List(host, new() { Scope = AiTraceScope.All, Query = "member" }, fixture.Authority))).Code);

        await ChangeAsync(host, fixture, Structure | Content | Costs);
        trace = await Trace(host, run, fixture.Authority, AiTraceScope.All);
        Assert.Equal(("A member's question", "A member's question", true), (trace.Run.ConversationTitle, trace.Run.Question, trace.Run.CostCommitted is not null));
        Assert.Equal("A member's question", (await Node(host, run, "run", fixture.Authority, AiTraceScope.All)).Inputs!.Message);
        // The list does not show or search another member's titles, so listing discloses no content and is not audited.
        var listed = Assert.Single((await List(host, new() { Scope = AiTraceScope.All }, fixture.Authority)).Runs);
        Assert.Equal((run, (string?)null, (string?)null, 1, true), (listed.RunId, listed.ConversationTitle, listed.Question, listed.Turn, listed.Cost is not null));
        Assert.Equal(FailureCode.PermissionDenied,
            (await Assert.ThrowsAsync<OperationFailure>(() => List(host, new() { Scope = AiTraceScope.All, Query = "MEMBER" }, fixture.Authority))).Code);
        await using (var db = fixture.TenantDb())
        {
            var views = await db.AuditEvents.Where(x => x.Action == AuditActions.AgentTraceContentViewed.Name).OrderBy(x => x.CreatedAt).ToListAsync(Ct);
            Assert.Equal([(["system_prompt"], "run"), (["content"], null)], views.Select(x => Detail(x.Detail!)));
            Assert.All(views, x => Assert.Equal(fixture.Actor, x.ActorId));
            Assert.Equal(2, await db.AuditEventReferences.CountAsync(x => x.Role == Corfedo.Data.Entities.Audit.AuditReferenceRole.Owner
                && x.Key == fixture.OtherActor.ToString("D"), Ct));
        }
        // The member's own view of the run is not audited.
        await Trace(host, run, member);
        Assert.Equal(2, await ViewsAsync(fixture));
    }

    // On the Every run path Content needs read access to every repository the run could read: each selected repository, or every repository
    // when the run could read all. The system prompt holds no repository content and stays visible to AI administrators.
    [Fact]
    public async Task Every_run_content_needs_read_access_to_every_repository_the_run_could_read()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        long repository;
        await using (var db = fixture.TenantDb())
        {
            var alpha = new Repository
            {
                TenantId = fixture.Tenant, Provider = ForgeProvider.GitHub, ForgeOrigin = "https://github.com", CurrentName = "corfedo/alpha",
                ExternalRepositoryId = "corfedo/alpha", CloneUrl = "https://github.com/corfedo/alpha.git", IndexingEnabled = true
            };
            db.Repositories.Add(alpha);
            db.ActorGrants.Add(new() { TenantId = fixture.Tenant, ActorId = fixture.OtherActor, Role = TenantRole.AiAdministrator });
            await db.SaveChangesAsync(Ct);
            repository = alpha.RepositoryId;
        }
        var administrator = fixture.Authority with { ActorId = fixture.OtherActor };
        Guid selected, every;
        using (var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false))
        {
            selected = (await ExecutionTestHost.Invoke(host, new StartAgentRunRequest
            {
                ClientMessageId = Guid.NewGuid(), Text = "Only alpha", ProfileId = seeded.Profile,
                Sources = new() { Mode = AiSourceMode.Only, RepositoryIds = [repository] }
            }, fixture.Authority)).RunId!.Value;
            await using (var db = fixture.TenantDb())
                await db.AgentRuns.ExecuteUpdateAsync(x => x.SetProperty(r => r.Outcome, AgentRunOutcome.Completed).SetProperty(r => r.CompletedAt, DateTimeOffset.UtcNow), Ct);
            every = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, text: "Everything")).RunId!.Value;
            await ChangeAsync(host, fixture, Structure | Content);
            foreach (var run in new[] { selected, every })
            {
                var trace = await Trace(host, run, administrator, AiTraceScope.All);
                Assert.Equal((Structure | SystemPrompt, true, (string?)null), (trace.Levels, trace.ContentNeedsRepositories, trace.Run.ConversationTitle));
                var node = await Node(host, run, "run", administrator, AiTraceScope.All);
                Assert.Equal((true, (string?)null), (node.ContentNeedsRepositories, node.Inputs!.Message));
                Assert.NotNull(node.Inputs.SystemPrompt);
            }
            // Each scope applies its own row, also to the caller's own run: Own runs in the Own scope, Every run in the All scope, where the
            // list shows no question or title of any run. Administrators hold Admin on every repository.
            Assert.Equal(Structure | Content | Costs, (await Trace(host, selected, fixture.Authority)).Levels);
            Assert.Equal(Structure | Content | SystemPrompt, (await Trace(host, selected, fixture.Authority, AiTraceScope.All)).Levels);
            Assert.Contains((await List(host, new() { Scope = AiTraceScope.Own }, fixture.Authority)).Runs, x => x.RunId == selected && x.Question == "Only alpha");
            Assert.All((await List(host, new() { Scope = AiTraceScope.All }, fixture.Authority)).Runs,
                x => Assert.Equal(((string?)null, (string?)null, (decimal?)null), (x.Question, x.ConversationTitle, x.Cost)));
        }

        await using (var db = fixture.TenantDb())
        {
            db.RepositoryActorGrants.Add(new() { TenantId = fixture.Tenant, RepositoryId = repository, ActorId = fixture.OtherActor, Role = RepositoryRole.Reader });
            await db.SaveChangesAsync(Ct);
        }
        using (var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false))
            foreach (var (run, title) in new[] { (selected, "Only alpha"), (every, "Everything") })
            {
                var trace = await Trace(host, run, administrator, AiTraceScope.All);
                Assert.Equal((Structure | Content | SystemPrompt, false, title), (trace.Levels, trace.ContentNeedsRepositories, trace.Run.ConversationTitle));
            }
    }

    // A deleted conversation's runs leave every list and their traces are not found, for the owner as for every-run viewers.
    [Fact]
    public async Task Runs_of_deleted_conversations_are_neither_listed_nor_found()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var started = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile);
        await ChangeAsync(host, fixture, Structure);
        Assert.Single((await List(host, new() { Scope = AiTraceScope.All }, fixture.Authority)).Runs);
        await ExecutionTestHost.Invoke(host, new DeleteConversationRequest { ConversationId = started.ConversationId!.Value }, fixture.Authority);

        foreach (var scope in new[] { AiTraceScope.Own, AiTraceScope.All })
        {
            Assert.Empty((await List(host, new() { Scope = scope }, fixture.Authority)).Runs);
            Assert.Equal(FailureCode.NotFound,
                (await Assert.ThrowsAsync<OperationFailure>(() => Trace(host, started.RunId!.Value, fixture.Authority, scope))).Code);
            Assert.Equal(FailureCode.NotFound,
                (await Assert.ThrowsAsync<OperationFailure>(() => Node(host, started.RunId!.Value, "run", fixture.Authority, scope))).Code);
        }
    }

    // The installation ceiling bounds the Every run levels a read applies and a settings write accepts; the levels read reports both. A
    // change advances the AI settings revision and is audited with both rows; repeating it writes nothing, and a stale revision conflicts.
    [Fact]
    public async Task The_installation_ceiling_bounds_every_run_levels_and_their_setting()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var member = fixture.Authority with { ActorId = fixture.OtherActor };
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false,
            configuration: ProfileHost.Values(new AgentTraceOptions { AdministratorLevels = AgentTraceLevels.Structure }));
        var run = (await ExecutionTestHost.Invoke(host, new StartAgentRunRequest
        {
            ClientMessageId = Guid.NewGuid(), Text = "A member's question", ProfileId = seeded.Profile
        }, member)).RunId!.Value;

        var rejected = await Assert.ThrowsAsync<OperationFailure>(() => ChangeAsync(host, fixture, Structure | Content));
        Assert.Equal((FailureCode.InvalidArgument, "This installation does not allow these levels for every run."), (rejected.Code, rejected.Message));
        Assert.Throws<OperationFailure>(() => new SetAgentTraceLevelsRequest { OwnRuns = Structure, EveryRun = Structure | SystemPrompt, ExpectedRevision = 0 }.Validate());
        Assert.Throws<OperationFailure>(() => new SetAgentTraceLevelsRequest { OwnRuns = Content, EveryRun = AiTraceLevels.None, ExpectedRevision = 0 }.Validate());
        Assert.Throws<OperationFailure>(() => new SetAgentTraceLevelsRequest { OwnRuns = Structure, EveryRun = AiTraceLevels.None, ExpectedRevision = -1 }.Validate());
        Assert.Throws<InvalidOperationException>(new AgentTraceOptions { AdministratorLevels = AgentTraceLevels.Content }.Validate);

        // A setting stored before the ceiling was lowered applies only within it.
        Assert.Equal(1, (await ChangeAsync(host, fixture, Structure)).Revision);
        Assert.Equal(1, (await ChangeAsync(host, fixture, Structure)).Revision);
        var stale = await Assert.ThrowsAsync<OperationFailure>(() => ExecutionTestHost.Invoke(host,
            new SetAgentTraceLevelsRequest { OwnRuns = Structure, EveryRun = AiTraceLevels.None, ExpectedRevision = 0 }, fixture.Authority));
        Assert.Equal(FailureCode.RevisionChanged, stale.Code);
        await using (var db = fixture.TenantDb())
        {
            Assert.Equal(1, await db.AiTenantSettings.Select(x => x.Revision).SingleAsync(Ct));
            var change = await db.AuditEvents.SingleAsync(x => x.Action == "ai.traces.levels.changed", Ct);
            using var detail = System.Text.Json.JsonDocument.Parse(change.Detail!);
            Assert.Equal(("own_runs: structure, content, costs; every_run: none", "own_runs: structure, content, costs; every_run: structure"),
                (detail.RootElement.GetProperty("from").GetString(), detail.RootElement.GetProperty("to").GetString()));
        }
        await using (var db = fixture.TenantDb())
            await db.AiTenantSettings.ExecuteUpdateAsync(x => x.SetProperty(s => s.EveryRunTraces,
                AgentTraceLevels.Structure | AgentTraceLevels.Content | AgentTraceLevels.Costs), Ct);
        Assert.Equal(Structure | SystemPrompt, (await Trace(host, run, fixture.Authority, AiTraceScope.All)).Levels);
        var levels = await ExecutionTestHost.Invoke(host, new GetAgentTraceLevelsRequest(), fixture.Authority);
        Assert.Equal((Structure | Content | Costs, Structure | SystemPrompt), (levels.Access.OwnRuns, levels.Access.EveryRun));
        Assert.Equal((Structure | Content | Costs, Structure, 1L), (levels.Setting!.EveryRun, levels.Setting.EveryRunCeiling, levels.Revision));
        var members = await ExecutionTestHost.Invoke(host, new GetAgentTraceLevelsRequest(), member);
        Assert.Equal((Structure | Content | Costs, AiTraceLevels.None, true), (members.Access.OwnRuns, members.Access.EveryRun, members.Setting is null));
    }

    // A service account's run is not the viewer's own run: holders of AgentTracesRead see it only at the Every run levels.
    [Fact]
    public async Task Service_account_runs_are_visible_only_through_every_run()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var account = Guid.NewGuid();
        await using (var db = fixture.TenantDb())
        {
            db.AddRange(new Actor { ActorId = account, Kind = ActorKind.ServiceAccount }, new TenantMembership { TenantId = fixture.Tenant, ActorId = account },
                new ServiceAccount { ActorId = account, TenantId = fixture.Tenant, Name = "Reviewer", CreatedByActorId = fixture.Actor, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var authority = fixture.Authority with { ActorId = account };
        var run = (await ExecutionTestHost.Invoke(host, new StartAgentRunRequest
        {
            ClientMessageId = Guid.NewGuid(), Text = "An automated question", ProfileId = seeded.Profile
        }, authority)).RunId!.Value;

        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() => Trace(host, run, fixture.Authority))).Code);
        Assert.Empty((await List(host, new() { Scope = AiTraceScope.Own }, fixture.Authority)).Runs);
        await ChangeAsync(host, fixture, Structure | Costs);
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() => Trace(host, run, fixture.Authority))).Code);
        var trace = await Trace(host, run, fixture.Authority, AiTraceScope.All);
        Assert.Equal((Structure | SystemPrompt | Costs, account, false), (trace.Levels, trace.Run.ActorId, trace.Run.ConversationOwned));
        var all = await List(host, new() { Scope = AiTraceScope.All }, fixture.Authority);
        Assert.Equal((run, account), (Assert.Single(all.Runs).RunId, all.Runs[0].ActorId));
    }

    private static (string[] Levels, string? Node) Detail(string detail)
    {
        using var json = System.Text.Json.JsonDocument.Parse(detail);
        var root = json.RootElement;
        return ([.. root.GetProperty("levels").EnumerateArray().Select(x => x.GetString()!)],
            root.TryGetProperty("node", out var node) && node.ValueKind == System.Text.Json.JsonValueKind.String ? node.GetString() : null);
    }

    // Sets the levels at the revision the get reports.
    private static async Task<SetAgentTraceLevelsResponse> ChangeAsync(IHost host, IdentityFixture fixture, AiTraceLevels everyRun)
    {
        var revision = (await ExecutionTestHost.Invoke(host, new GetAgentTraceLevelsRequest(), fixture.Authority)).Revision;
        return await ExecutionTestHost.Invoke(host,
            new SetAgentTraceLevelsRequest { OwnRuns = Structure | Content | Costs, EveryRun = everyRun, ExpectedRevision = revision }, fixture.Authority);
    }

    private static Task<GetAgentRunTraceResponse> Trace(IHost host, Guid run, InvocationAuthority authority, AiTraceScope scope = AiTraceScope.Own) =>
        ExecutionTestHost.Invoke(host, new GetAgentRunTraceRequest { RunId = run, Scope = scope }, authority);

    private static Task<GetAgentTraceNodeResponse> Node(IHost host, Guid run, string node, InvocationAuthority authority, AiTraceScope scope = AiTraceScope.Own) =>
        ExecutionTestHost.Invoke(host, new GetAgentTraceNodeRequest { RunId = run, NodeId = node, Scope = scope }, authority);

    private static Task<ListAgentRunsResponse> List(IHost host, ListAgentRunsRequest request, InvocationAuthority authority) =>
        ExecutionTestHost.Invoke(host, request, authority);

    private static async Task<int> ViewsAsync(IdentityFixture fixture)
    {
        await using var db = fixture.TenantDb();
        return await db.AuditEvents.CountAsync(x => x.Action == AuditActions.AgentTraceContentViewed.Name, Ct);
    }
}
