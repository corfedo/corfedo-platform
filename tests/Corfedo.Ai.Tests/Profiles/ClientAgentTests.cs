using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Ai.Tests.Profiles;

[Trait("Category", "Integration")]
public sealed class ClientAgentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Channels_are_off_by_default_need_a_profile_while_on_and_every_change_is_audited()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var initial = await Invoke(host, new GetAiClientAgentsRequest(), fixture.Authority);
        Assert.Equal((false, null, false, null, 0L), (initial.Api.Enabled, initial.Api.ProfileId, initial.Mcp.Enabled, initial.Mcp.ProfileId, initial.Revision));
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host,
            Set(new() { Enabled = true }, Off, 0), fixture.Authority))).Code);
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host,
            Set(new() { Enabled = true, ProfileId = Guid.NewGuid() }, Off, 0), fixture.Authority))).Code);

        var revision = (await Invoke(host, Set(new() { Enabled = true, ProfileId = seeded.Profile }, Off, 0), fixture.Authority)).Revision;
        Assert.Equal(revision, (await Invoke(host, Set(new() { Enabled = true, ProfileId = seeded.Profile }, Off, revision), fixture.Authority)).Revision);
        Assert.Equal(FailureCode.RevisionChanged, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, Set(Off, Off, 0), fixture.Authority))).Code);
        var member = fixture.Authority with { ActorId = fixture.OtherActor };
        var status = await Invoke(host, new GetAiClientAgentStatusRequest(), member);
        Assert.Equal((true, false), (status.Api, status.Mcp));
        await using var db = fixture.TenantDb();
        Assert.Equal(1, await db.AuditEvents.CountAsync(x => x.Action == "ai.client_agent.changed", Ct));
    }

    [Fact]
    public async Task Api_runs_need_the_channel_on_and_use_only_its_profile()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var other = await AiTestData.SeedAsync(fixture, name: "Other");
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var api = Api(fixture.Authority);
        Start start(Guid? profile = null) => () => Invoke(host,
            new StartAgentRunRequest { ClientMessageId = Guid.NewGuid(), Text = "Where is the index built?", ProfileId = profile }, api);

        var off = await Assert.ThrowsAsync<OperationFailure>(() => start(seeded.Profile)());
        Assert.Equal((FailureCode.PermissionDenied, "Corfedo AI is turned off for the API."), (off.Code, off.Message));
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => start()())).Code);
        Assert.Empty((await Invoke(host, new ListAvailableAiProfilesRequest(), api)).Profiles);
        // The browser has no switch.
        Assert.Equal(StartAgentRunOutcome.Started, (await ExecutionTestHost.StartRunAsync(host, fixture, other.Profile)).Outcome);

        await Invoke(host, Set(new() { Enabled = true, ProfileId = seeded.Profile }, Off, 0), fixture.Authority);
        var available = Assert.Single((await Invoke(host, new ListAvailableAiProfilesRequest(), api)).Profiles);
        Assert.Equal((seeded.Profile, true), (available.ProfileId, available.IsDefault));
        Assert.Equal(StartAgentRunOutcome.ProfileUnavailable, (await start(other.Profile)()).Outcome);
        var started = await start()();
        Assert.Equal((StartAgentRunOutcome.Started, seeded.Profile), (started.Outcome, started.ProfileId));
        Assert.Equal(StartAgentRunOutcome.Started, (await start(seeded.Profile)()).Outcome);
    }

    [Fact]
    public async Task Deleting_a_channels_profile_turns_its_agent_off()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var other = await AiTestData.SeedAsync(fixture, name: "Other");
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var revision = (await Invoke(host, Set(new() { Enabled = true, ProfileId = seeded.Profile },
            new() { Enabled = true, ProfileId = other.Profile }, 0), fixture.Authority)).Revision;

        await Invoke(host, new DeleteAiProfileRequest { ProfileId = seeded.Profile, ExpectedRevision = 1 }, fixture.Authority);
        var agents = await Invoke(host, new GetAiClientAgentsRequest(), fixture.Authority);
        Assert.Equal((false, null, true, other.Profile), (agents.Api.Enabled, agents.Api.ProfileId, agents.Mcp.Enabled, agents.Mcp.ProfileId));
        Assert.Equal(revision + 1, agents.Revision);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host,
            new StartAgentRunRequest { ClientMessageId = Guid.NewGuid(), Text = "Q" }, Api(fixture.Authority)))).Code);
    }

    private delegate Task<StartAgentRunResponse> Start();

    // The invoking workload asserts the authority's channel.
    private static async Task<TResponse> Invoke<TResponse>(IHost host, IOperation<TResponse> request, InvocationAuthority authority) =>
        await host.Services.GetRequiredService<OperationInvoker>().InvokeAsync(request,
            new TrustedInvocation(AccessTransport.TestSender(authority.Provenance.Channel), authority), Ct);

    private static readonly AiClientAgent Off = new() { Enabled = false };

    private static SetAiClientAgentsRequest Set(AiClientAgent api, AiClientAgent mcp, long revision) => new() { Api = api, Mcp = mcp, ExpectedRevision = revision };

    private static InvocationAuthority Api(InvocationAuthority authority) => authority with
    {
        Provenance = authority.Provenance with { Channel = InvocationChannel.Api, Origin = InvocationChannel.Api, CredentialReference = null }
    };
}
