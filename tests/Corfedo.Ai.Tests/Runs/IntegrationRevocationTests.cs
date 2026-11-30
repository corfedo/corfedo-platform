using Corfedo.Ai.Runs;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Slack;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Integrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Corfedo.Ai.Tests.Runs;

/// <summary>
/// A disabled app's installations stop their work: the revocation reaches AI API through its subscription and cancels their runs, and
/// later starts through them are refused. Gateway and AI API run in one process that runs AI API's subscription.
/// </summary>
[Trait("Category", "Integration")]
public sealed class IntegrationRevocationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Disabling_an_app_cancels_its_installations_runs_through_the_ai_subscription_and_refuses_later_starts()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var invoker = host.Services.GetRequiredService<OperationInvoker>();
        var profile = (await AiTestData.SeedAsync(fixture)).Profile;
        var installation = await IntegrationTestData.InstallAsync(fixture, profile);
        var integration = Integration(fixture.Authority, installation.InstallationId);
        var run = (await invoker.InvokeAsync(Start(profile), new TrustedInvocation(Integrations, integration), Ct)).RunId!.Value;

        await SetEnabledAsync(invoker, fixture, installation.AppId, enabled: false);

        await Eventual.UntilAsync(async () => await OutcomeAsync(fixture, run) == AgentRunOutcome.Cancelled, "the run's cancellation", TimeSpan.FromSeconds(30));
        Assert.Equal(FailureCode.Unauthenticated, (await Assert.ThrowsAsync<OperationFailure>(() =>
            invoker.InvokeAsync(Start(profile), new TrustedInvocation(Integrations, integration), Ct).AsTask())).Code);
    }

    // Disabling advances the installation's revision and enabling advances it again, so the disable's revocation, even redelivered, leaves
    // a run started after the enable.
    [Fact]
    public async Task A_run_started_after_the_app_is_enabled_again_is_not_cancelled_by_its_disable()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var invoker = host.Services.GetRequiredService<OperationInvoker>();
        var profile = (await AiTestData.SeedAsync(fixture)).Profile;
        var installation = await IntegrationTestData.InstallAsync(fixture, profile);
        var before = (await invoker.InvokeAsync(Start(profile), new TrustedInvocation(Integrations, Integration(fixture.Authority, installation.InstallationId)), Ct))
            .RunId!.Value;

        await SetEnabledAsync(invoker, fixture, installation.AppId, enabled: false);
        await Eventual.UntilAsync(async () => await OutcomeAsync(fixture, before) == AgentRunOutcome.Cancelled, "the run's cancellation", TimeSpan.FromSeconds(30));
        await SetEnabledAsync(invoker, fixture, installation.AppId, enabled: true);
        long revision;
        await using (var db = fixture.TenantDb())
            revision = (await db.IntegrationInstallations.SingleAsync(x => x.InstallationId == installation.InstallationId, Ct)).Revision;
        Assert.Equal(3, revision);
        var after = (await invoker.InvokeAsync(Start(profile), new TrustedInvocation(Integrations, Integration(fixture.Authority, installation.InstallationId,
            revision)), Ct)).RunId!.Value;

        Assert.Equal(0, await invoker.InvokeSystemAsync(new RevokeCredential
        {
            TenantId = fixture.Tenant, CredentialReference = installation.InstallationId, Revision = revision - 1
        }, Ct));
        Assert.Null(await OutcomeAsync(fixture, after));
    }

    private static async Task SetEnabledAsync(OperationInvoker invoker, IdentityFixture fixture, Guid appId, bool enabled)
    {
        long revision;
        await using (var db = fixture.TenantDb())
            revision = (await db.IntegrationApps.SingleAsync(x => x.AppId == appId, Ct)).Revision;
        await invoker.InvokeAsync(new SetSlackAppEnabledRequest { AppId = appId, ExpectedRevision = revision, Enabled = enabled },
            new TrustedInvocation(AccessTransport.TestSender(), fixture.Authority), Ct);
    }

    [Fact]
    public async Task Removing_a_deployment_app_cancels_its_installations_runs_through_the_ai_queue()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var invoker = host.Services.GetRequiredService<OperationInvoker>();
        var profile = (await AiTestData.SeedAsync(fixture)).Profile;
        var app = new SlackApp { AppId = Guid.NewGuid(), Ingress = SlackAppIngress.Http, SlackAppId = "A0HOSTED", ClientId = "1.2" };
        await using (var db = fixture.SystemDb())
        {
            db.AddSlackApp(app, "Hosted", IntegrationAppState.Ready);
            await db.SaveChangesAsync(Ct);
        }
        var installation = await IntegrationTestData.InstallAsync(fixture, profile, app: app.AppId);
        var run = (await invoker.InvokeAsync(Start(profile), new TrustedInvocation(Integrations, Integration(fixture.Authority, installation.InstallationId)), Ct))
            .RunId!.Value;

        await new SlackDeploymentAppRows(new([]), host.Services.GetRequiredService<OperationInvoker>(),
            NullLogger<SlackDeploymentAppRows>.Instance).StartedAsync(Ct);

        await Eventual.UntilAsync(async () => await OutcomeAsync(fixture, run) == AgentRunOutcome.Cancelled, "the run's cancellation", TimeSpan.FromSeconds(30));
    }

    private static readonly InvocationCaller Integrations = Workloads.Caller(PlatformRole.Integrations)!;

    private static async Task<AgentRunOutcome?> OutcomeAsync(IdentityFixture fixture, Guid run)
    {
        await using var db = fixture.TenantDb();
        return await db.AgentRuns.AsNoTracking().Where(x => x.Id == run).Select(x => x.Outcome).SingleAsync(Ct);
    }

    // An installation starts at revision 1.
    private static InvocationAuthority Integration(InvocationAuthority authority, Guid installation, long revision = 1) => authority with
    {
        Provenance = new()
        {
            CorrelationId = Guid.NewGuid(), Channel = InvocationChannel.Integration, Origin = InvocationChannel.Integration,
            CredentialReference = installation, CredentialRevision = revision, ClientName = IntegrationProviders.Slack
        }
    };

    private static StartAgentRunRequest Start(Guid profile) => new() { ClientMessageId = Guid.NewGuid(), Text = "Where is the index built?", ProfileId = profile };

    private static async Task<IHost> StartAsync(IdentityFixture fixture)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway, profile: AccessTestHost.GatewayAndAiApi);
        try { await host.StartAsync(Ct); }
        catch { await host.DisposeAsync(); throw; }
        return host;
    }
}
