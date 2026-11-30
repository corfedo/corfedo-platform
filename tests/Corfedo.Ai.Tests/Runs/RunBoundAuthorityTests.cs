using Corfedo.Ai.Runs;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Application.Search;
using Corfedo.Testing.Hosting.Search;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Ai.Tests.Runs;

/// <summary>Gateway admission of run-bound tool calls: the authority comes from the stored run and its started tool invocation.</summary>
[Trait("Category", "Integration")]
public sealed class RunBoundAuthorityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Gateway_replaces_the_asserted_actor_permissions_selection_and_origin_with_the_run()
    {
        var capture = ReadEventsCapture.Capture();
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, capture);
        f.AnswerReads();
        await using var run = await HeldRun.StartAsync(f);
        var call = await run.StartCallAsync();
        var stored = await run.StoredAsync();
        var asserted = stored.Invocation(call, DateTimeOffset.UtcNow.AddSeconds(20));
        var forged = asserted with
        {
            ActorId = Guid.NewGuid(), Permissions = DelegatedPermissions.ActiveAll, Selection = ResourceSelection.All, ContinuityId = Guid.NewGuid(),
            Provenance = asserted.Provenance with { Origin = InvocationChannel.Mcp, CorrelationId = Guid.NewGuid(), ClientName = "forged" }
        };

        var page = await run.Gateway.InvokeAsync(Search(), forged, Ct);
        Assert.NotEmpty(page.Page.Results);
        var read = Assert.Single(capture.Messages);
        Assert.Equal((f.Serving.Forge.Identity.Actor, f.Serving.Forge.Identity.Tenant), (read.ActorId, read.TenantId));
        Assert.Equal((InvocationChannel.Ai, InvocationChannel.Browser, stored.CorrelationId, (string?)null),
            (read.Provenance.Channel, read.Provenance.Origin, read.Provenance.CorrelationId, read.Provenance.ClientName));
        Assert.Equal((run.RunId, call, InvocationPerformerKind.Agent), (read.Provenance.RunId, read.Provenance.ToolInvocationId, read.Provenance.PerformerKind));
    }

    [Fact]
    public async Task A_run_restricted_to_another_repository_cannot_read_the_served_one()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.AnswerReads();
        var other = await f.DiscoverOtherRepositoryAsync();
        await using var run = await HeldRun.StartAsync(f, new() { Mode = AiSourceMode.Only, RepositoryIds = [other] });
        var call = await run.StartCallAsync();
        var authority = (await run.StoredAsync()).Invocation(call, DateTimeOffset.UtcNow.AddSeconds(20));
        // The executor asserting every repository does not widen the run's stored selection.
        var forged = authority with { Selection = ResourceSelection.All };

        var error = await Assert.ThrowsAsync<OperationFailure>(async () => await run.Gateway.InvokeAsync(new ReadCodeFileRequest
        {
            File = new() { RepositoryId = f.Serving.RepositoryId, Path = "src/code.cs" }
        }, forged, Ct));
        // The served repository looks like a missing one to the run.
        Assert.Equal(FailureCode.RepositoryNotFound, error.Code);
        Assert.Empty(f.First.FileRequests); Assert.Empty(f.Second.FileRequests);
    }

    [Fact]
    public async Task Unknown_finished_and_cancelled_calls_and_direct_authority_fail_closed()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.AnswerReads();
        await using var run = await HeldRun.StartAsync(f);
        var call = await run.StartCallAsync();
        var stored = await run.StoredAsync();
        var valid = stored.Invocation(call, DateTimeOffset.UtcNow.AddSeconds(20));
        Assert.NotEmpty((await run.Gateway.InvokeAsync(Search(), valid, Ct)).Page.Results);

        // The AI executor never asserts a Direct authority, so a combined process cannot use it for actor calls.
        await DeniedAsync(run.Gateway, f.Authority);
        await DeniedAsync(run.Gateway, stored.Invocation(Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(20)));
        await DeniedAsync(run.Gateway, valid with { Provenance = valid.Provenance with { RunId = Guid.NewGuid() } });
        await DeniedAsync(run.Gateway, valid with { TenantId = Guid.NewGuid() });

        await using (var db = run.Identity.TenantDb())
            await db.ToolInvocations.Where(x => x.ToolInvocationId == call).ExecuteUpdateAsync(x => x
                .SetProperty(i => i.State, ToolInvocationState.Completed).SetProperty(i => i.CompletedAt, DateTimeOffset.UtcNow).SetProperty(i => i.ResultCount, 1), Ct);
        await DeniedAsync(run.Gateway, valid);

        var second = await run.StartCallAsync(ordinal: 1);
        Assert.NotEmpty((await run.Gateway.InvokeAsync(Search(), stored.Invocation(second, DateTimeOffset.UtcNow.AddSeconds(20)), Ct)).Page.Results);
        await using (var db = run.Identity.TenantDb())
            await db.AgentRuns.Where(x => x.Id == run.RunId).ExecuteUpdateAsync(x => x.SetProperty(r => r.CancellationRequestedAt, DateTimeOffset.UtcNow), Ct);
        await DeniedAsync(run.Gateway, stored.Invocation(second, DateTimeOffset.UtcNow.AddSeconds(20)));
    }

    // G6: a membership suspended after the run started fails the run's next tool call once Gateway observes the access change.
    [Fact]
    public async Task A_suspended_membership_fails_the_next_tool_call()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.AnswerReads();
        await using var run = await HeldRun.StartAsync(f);
        var call = await run.StartCallAsync();
        var authority = (await run.StoredAsync()).Invocation(call, DateTimeOffset.UtcNow.AddSeconds(20));
        Assert.NotEmpty((await run.Gateway.InvokeAsync(Search(), authority, Ct)).Page.Results);

        await using (var db = run.Identity.TenantDb())
        {
            (await db.Memberships.SingleAsync(x => x.ActorId == run.Identity.Actor, Ct)).State = MembershipState.Suspended;
            var access = await db.TenantAccessStates.SingleAsync(Ct); access.Revision++;
            ChangeFeed.Record(db, Corfedo.Data.Entities.System.ChangeKind.TenantAccess, run.Identity.Tenant, (string?)null, access.Revision);
            await db.SaveChangesAsync(Ct);
        }
        FailureCode? code = null;
        await Eventual.UntilAsync(async () =>
        {
            try { await run.Gateway.InvokeAsync(Search(), authority, Ct); return false; }
            catch (OperationFailure failure) { code = failure.Code; return true; }
        }, "suspended membership observed by Gateway");
        Assert.Equal(FailureCode.PermissionDenied, code);
    }

    // The AI executor runs a script in a script process of its own with its workload identity; the script's calls reach Gateway with the
    // script workload's identity and the run's authority, and the items it returns come back by ref. The script role cannot start a script
    // itself, in process or remotely.
    [Fact]
    public async Task A_script_runs_in_the_script_role_whose_calls_reach_gateway_remotely_and_only_the_executor_starts_scripts()
    {
        var capture = ReadEventsCapture.Capture();
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, capture);
        f.AnswerReads();
        await using var run = await HeldRun.StartAsync(f);
        var call = await run.StartCallAsync(name: "run_script");
        var authority = (await run.StoredAsync()).Invocation(call, DateTimeOffset.UtcNow.AddSeconds(25));
        var gateway = f.Serving.Forge.GatewayTransport;
        // The script process presents the ai-scripts workload certificate of the Gateway's files, trusts their CA and reaches the Gateway's
        // internal listener.
        var files = gateway.Files.CallerIdentity(PlatformRole.AiScripts);
        await using var scripts = AccessTestHost.Build(await run.Identity.Database.CreateRuntimeConnectionAsync(),
            await run.Identity.Database.CreateAuthenticationConnectionAsync(), TestOperations.Gateway, profile: AccessTestHost.AiScripts,
            configuration: new Dictionary<string, string?>(files) { ["Workload:Addresses:gateway"] = gateway.Address.ToString() });
        await scripts.StartAsync(Ct);
        using var root = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(gateway.Files.RootCertificate);
        var methods = scripts.Services.GetRequiredService<Corfedo.Client.Transport.OperationMethods>();
        IGateway Remote(PlatformRole caller, out IDisposable owned)
        {
            var identity = gateway.Files.WorkloadIdentity(caller);
            var channel = WorkloadCalls.Channel(scripts.ListenerAddress(Uri.UriSchemeHttps), identity, root);
            owned = new Owned(channel, identity.Certificate);
            return new Corfedo.Client.Transport.RemoteGateway(new TestRoute(channel, identity, caller, PlatformRole.AiScripts), methods);
        }
        var request = new RunAgentScriptRequest
        {
            Code = """
                const page = await tools.call('search_code', { query: '"needle"' });
                return page.hits.slice(0, 1).map(hit => `${hit.ref} ${hit.path}`).join('\n');
                """,
            Tools = ["list_repositories", "search_code", "read_file"], DirectTools = ["run_script", "delegate"]
        };

        var executor = Remote(PlatformRole.AiExecutor, out var executorChannel);
        using (executorChannel)
        {
            var response = await executor.InvokeAsync(request, authority, Ct);
            Assert.Null(response.ErrorCode);
            Assert.StartsWith(" src/code.cs\ncalls: search_code 1 in ", response.Content);
            var item = Assert.Single(response.Items);
            Assert.Equal((AgentScriptItemKind.Source, f.Serving.RepositoryId, "src/code.cs"), (item.Kind, item.RepositoryId, item.Path));
            Assert.Equal((0, 0), (Assert.Single(response.Citations).Offset, response.Citations[0].Item));
            Assert.Equal(1, response.Calls);
        }
        // Gateway read with the run's authority and the run_script call's invocation.
        var read = Assert.Single(capture.Messages);
        Assert.Equal((InvocationChannel.Ai, run.RunId, call), (read.Provenance.Channel, read.Provenance.RunId, read.Provenance.ToolInvocationId));
        // The script reserved its calls from the run and gave back the unused ones.
        await using (var db = run.Identity.TenantDb())
            Assert.Equal(1, await db.AgentRuns.Where(x => x.Id == run.RunId).Select(x => x.ScriptCallsUsed).SingleAsync(Ct));

        var itself = Remote(PlatformRole.AiScripts, out var scriptsChannel);
        using (scriptsChannel)
        {
            foreach (var caller in new[] { itself, new LocalGateway(scripts.Services.GetRequiredService<OperationInvoker>(), Workloads.Caller(PlatformRole.AiScripts)!) })
            {
                var error = await Assert.ThrowsAsync<OperationFailure>(async () => await caller.InvokeAsync(request, authority, Ct));
                Assert.Equal((FailureCode.PermissionDenied, "This workload cannot invoke this operation."), (error.Code, error.Message));
            }
        }
    }

    private sealed class Owned(params IDisposable[] owned) : IDisposable
    {
        public void Dispose() { foreach (var item in owned) item.Dispose(); }
    }

    private static SearchCodeRequest Search() => new() { Query = "\"needle\"" };

    private static async Task DeniedAsync(IGateway gateway, InvocationAuthority authority)
    {
        var error = await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(Search(), authority, Ct));
        Assert.Equal(FailureCode.PermissionDenied, error.Code);
    }

    /// <summary>
    /// A run whose first model call is held open, with the AI executor's gateway to the fixture's Gateway. Tests add started tool invocations
    /// directly, as the executor's step commit does.
    /// </summary>
    private sealed class HeldRun : IAsyncDisposable
    {
        private IHost _host = null!;
        public IdentityFixture Identity { get; private init; } = null!;
        public IGateway Gateway { get; private init; } = null!;
        public Guid RunId { get; private set; }
        private Guid _instance;

        public static async Task<HeldRun> StartAsync(SearchWorld.CallFixture f, AiSourceRestriction? sources = null)
        {
            var identity = f.Serving.Forge.Identity;
            var seeded = await AiTestData.SeedAsync(identity);
            var model = new ScriptedModel().Hold();
            var run = new HeldRun
            {
                Identity = identity, Gateway = new LocalGateway(f.Serving.Forge.GatewayDestination, Workloads.Caller(PlatformRole.AiExecutor)!)
            };
            run._host = await ExecutionTestHost.StartAsync(identity, model);
            var started = await ExecutionTestHost.Invoke(run._host, new StartAgentRunRequest
            {
                ClientMessageId = Guid.NewGuid(), Text = "Where is the needle?", ProfileId = seeded.Profile, Sources = sources ?? AiSourceRestriction.All
            }, identity.Authority);
            run.RunId = started.RunId!.Value;
            await model.HeldCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            await using var db = identity.TenantDb();
            run._instance = (await db.AgentInstances.SingleAsync(x => x.RunId == run.RunId, Ct)).AgentInstanceId;
            return run;
        }

        public async Task<Guid> StartCallAsync(int ordinal = 0, string name = "search_code")
        {
            var call = Guid.NewGuid();
            await using var db = Identity.TenantDb();
            db.ToolInvocations.Add(new()
            {
                ToolInvocationId = call, TenantId = Identity.Tenant, RunId = RunId, AgentInstanceId = _instance, StepNumber = 99, Ordinal = ordinal,
                Name = name, Kind = ToolInvocationKind.Core, State = ToolInvocationState.Started, StartedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync(Ct);
            return call;
        }

        public async Task<StoredRunAuthority> StoredAsync()
        {
            await using var db = Identity.TenantDb();
            return await StoredRunAuthority.Of(db.AgentRuns.Where(x => x.Id == RunId)).SingleAsync(Ct);
        }

        public async ValueTask DisposeAsync()
        {
            if (_host is null) return;
            await _host.StopAsync(CancellationToken.None);
            _host.Dispose();
        }
    }
}
