using Corfedo.Channel.Integrations.Deliveries;
using Corfedo.Channel.Integrations.Inbound.Processing;
using Corfedo.Channel.Integrations.Runs;
using Corfedo.Channel.Integrations.Sessions;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Integrations;
using Corfedo.Testing.Slack;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Corfedo.Channel.Integrations.Tests.Fixtures.RelayRuns;
using static Corfedo.Channel.Integrations.Tests.Runs.IntegrationInboundTests;

namespace Corfedo.Channel.Integrations.Tests.Sessions;

/// <summary>
/// Integration sessions exist only while a request holds them or waits in them: the last release deletes the row, a request that ends without
/// entering leaves its queue, and the steps lock the row so that a request arriving during a deletion is not lost. The integrations process
/// claims requests made due; Slack is its fake.
/// </summary>
[Trait("Category", "Integration")]
public sealed class IntegrationSessionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_woken_request_that_gets_a_link_prompt_lets_the_next_one_run_and_the_last_release_deletes_the_session()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture), answerIn: ["C0GEN"]);
        slack.AddUser(new("U0BEA", "bea", "Bea Tester", "Bea"));
        await IntegrationTestData.LinkAsync(fixture, installation, fixture.Actor, "U0ADA");
        await IntegrationTestData.LinkAsync(fixture, installation, fixture.OtherActor, "U0BEA");

        var first = Received(installation, SlackPayloads.AppMention("C0GEN", "U0ADA", "<@U0BOT> where is the index built?", "1.0"));
        Assert.False(await host.ProcessAsync(first));
        var unlinked = await RecordedAsync(fixture, installation, SlackPayloads.AppMention("C0GEN", "U0BEA", "<@U0BOT> and the shards?", "2.0", threadTs: "1.0"));
        var next = await RecordedAsync(fixture, installation, SlackPayloads.AppMention("C0GEN", "U0ADA", "<@U0BOT> who loads them?", "3.0", threadTs: "1.0"));
        Assert.True(await host.ProcessAsync(unlinked));
        Assert.True(await host.ProcessAsync(next));
        // The person of the first waiting request is unlinked while it waits.
        await using (var db = fixture.TenantDb())
        {
            await db.IntegrationAccountLinks.Where(x => x.ExternalUserId == "U0BEA").ExecuteDeleteAsync(Ct);
            await host.Invoker.InvokeAsync(new Corfedo.Contracts.Ai.CancelAgentRunRequest { RunId = (await db.AgentRuns.SingleAsync(Ct)).Id },
                new TrustedInvocation(Workloads.Caller(Corfedo.Contracts.Execution.PlatformRole.Web)!, fixture.Authority), Ct);
        }

        // Woken, the first waiting request gets a link prompt and leaves the queue, so the next one enters and starts its run.
        await EndDeliveryAsync(fixture, host, first.InboundId);
        await Corfedo.Testing.Processes.Eventual.UntilAsync(async () =>
        {
            await using var db = fixture.TenantDb();
            return await db.IntegrationDeliveries.AnyAsync(x => x.InboundId == next.InboundId, Ct);
        }, "the next request's delivery", TimeSpan.FromSeconds(30));
        Assert.Contains(slack.Ephemerals, x => x.User == "U0BEA");
        await using (var db = fixture.TenantDb())
        {
            Assert.False(await db.IntegrationSessionRequests.AnyAsync(Ct));
            Assert.Equal(next.InboundId, (await db.IntegrationSessions.SingleAsync(Ct)).ActiveInboundId);
        }

        // The last request's release deletes the session.
        await EndDeliveryAsync(fixture, host, next.InboundId);
        await using var check = fixture.TenantDb();
        Assert.False(await check.IntegrationSessions.AnyAsync(Ct));
    }

    // The session's handover lands between the request's start of waiting and the end of that processing, whose lease end clears the due time.
    [Fact]
    public async Task A_request_handed_its_session_while_its_processing_ends_is_processed_again()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture));
        await IntegrationTestData.LinkAsync(fixture, installation, fixture.Actor, "U0ADA");
        var invoker = host.Services.GetRequiredService<OperationInvoker>();
        var session = Session(fixture, installation, "D0ADA", "1.0");

        var first = Received(installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "1.0"));
        await host.ProcessAsync(first);
        var reply = await RecordedAsync(fixture, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "And the shards?", "2.0", threadTs: "1.0"));
        var held = await InboundProcessing.ClaimAsync(host, reply);
        Assert.True(await host.Services.GetRequiredService<IntegrationRuns>().ProcessAsync(reply, held, Ct));
        await invoker.InvokeSystemAsync(new ReleaseIntegrationSession { Session = session, InboundId = first.InboundId }, Ct);
        Assert.True(await invoker.InvokeSystemAsync(new EndInboundRequest { Lease = held, Waits = true }, Ct));

        await Corfedo.Testing.Processes.Eventual.UntilAsync(async () =>
        {
            await using var db = fixture.TenantDb();
            return await db.IntegrationSessions.AnyAsync(x => x.ActiveInboundId == reply.InboundId, Ct);
        }, "the reply to enter its session", TimeSpan.FromSeconds(30));
    }

    // The test's next attempt holds the woken reply's lease, so the integrations process does not take it.
    [Fact]
    public async Task A_woken_request_that_enters_keeps_its_body_for_a_repeated_attempt()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture));
        await IntegrationTestData.LinkAsync(fixture, installation, fixture.Actor, "U0ADA");
        var invoker = host.Services.GetRequiredService<OperationInvoker>();
        var session = Session(fixture, installation, "D0ADA", "1.0");
        var first = Received(installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "1.0"));
        await host.ProcessAsync(first);
        var reply = await RecordedAsync(fixture, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "And the shards?", "2.0", threadTs: "1.0"));
        // Its first attempt waits, and its end clears the record's body.
        Assert.True(await host.ProcessAsync(reply));
        var next = await InboundProcessing.ClaimAsync(host, reply);
        await invoker.InvokeSystemAsync(new ReleaseIntegrationSession { Session = session, InboundId = first.InboundId }, Ct);

        Assert.True(await invoker.InvokeSystemAsync(new EnterIntegrationSession
            { Session = session, Lease = next, AppId = installation.AppId, Payload = reply.Payload }, Ct));
        await using var db = fixture.SystemDb();
        Assert.Equal(reply.Payload, (await db.IntegrationInboundRecords.AsNoTracking().SingleAsync(x => x.InboundId == reply.InboundId, Ct)).Payload);
        Assert.False(await db.IntegrationSessionRequests.IgnoreQueryFilters().AnyAsync(Ct));
    }

    [Fact]
    public async Task A_request_arriving_while_the_session_is_deleted_creates_it_again_and_enters()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture));
        var invoker = host.Services.GetRequiredService<OperationInvoker>();
        var session = Session(fixture, installation, "D0ADA", "1.0");
        var (first, arriving) = (await ClaimAsync(host, installation), await ClaimAsync(host, installation));
        Assert.True(await invoker.InvokeSystemAsync(Enter(installation, session, first), Ct));

        await using (var db = fixture.TenantDb())
        {
            await using var transaction = await db.Database.BeginTransactionAsync(Ct);
            Assert.True(await IntegrationSessionLocks.LockHeldAsync(db, session, first.Key, Ct));
            await IntegrationSessionLocks.FreeAsync(db, host.Services.GetRequiredService<LeaseOperations>(), session, Ct);
            var entering = invoker.InvokeSystemAsync(Enter(installation, session, arriving), Ct).AsTask();
            await Task.Delay(500, Ct);
            Assert.False(entering.IsCompleted);
            await transaction.CommitAsync(Ct);
            Assert.True(await entering);
        }

        await using var check = fixture.TenantDb();
        Assert.Equal(arriving.Key, (await check.IntegrationSessions.SingleAsync(Ct)).ActiveInboundId);
        Assert.False(await check.IntegrationSessionRequests.AnyAsync(Ct));
    }

    [Fact]
    public async Task Releasing_or_ending_a_delivery_in_a_session_that_does_not_exist_changes_nothing()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture));
        await IntegrationTestData.LinkAsync(fixture, installation, fixture.Actor, "U0ADA");
        var invoker = host.Services.GetRequiredService<OperationInvoker>();
        await invoker.InvokeSystemAsync(new ReleaseIntegrationSession { Session = Session(fixture, installation, "D0ADA", "9.0"), InboundId = Guid.NewGuid() }, Ct);

        // The session of a delivery was released before the delivery ended, as the release of an abandoned session does.
        var first = Received(installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "1.0"));
        await host.ProcessAsync(first);
        var session = Session(fixture, installation, "D0ADA", "1.0");
        await invoker.InvokeSystemAsync(new ReleaseIntegrationSession { Session = session, InboundId = first.InboundId }, Ct);
        Guid run;
        await using (var db = fixture.TenantDb())
        {
            Assert.False(await db.IntegrationSessions.AnyAsync(Ct));
            run = await db.IntegrationDeliveries.Select(x => x.RunId).SingleAsync(Ct);
        }
        var lease = (await host.Services.GetRequiredService<LeaseOperations>().ClaimAsync(DeliverySource(host), run, Ct, OwnerId.New()))!.Lease;
        Assert.True(await invoker.InvokeSystemAsync(new EndDelivery
            { Session = session, InboundId = first.InboundId, Lease = lease, Ending = IntegrationRunEnding.Completed }, Ct));

        await using var check = fixture.TenantDb();
        Assert.Equal(IntegrationDeliveryState.Delivered, (await check.IntegrationDeliveries.SingleAsync(Ct)).State);
        Assert.False(await check.IntegrationSessions.AnyAsync(Ct));
    }

    // The first attempt's lease ended and a second attempt claimed the request, as after a takeover.
    [Fact]
    public async Task An_attempt_that_no_longer_holds_its_request_does_not_enter()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture));
        var invoker = host.Services.GetRequiredService<OperationInvoker>();
        var session = Session(fixture, installation, "D0ADA", "1.0");
        var stale = await ClaimAsync(host, installation);
        Assert.True(await invoker.InvokeSystemAsync(new EndInboundRequest { Lease = stale }, Ct));
        var current = await InboundProcessing.ClaimAsync(host, new()
        {
            InboundId = stale.Key, AppId = installation.AppId, Provider = Corfedo.Contracts.Integrations.IntegrationProviderKind.Slack,
            Kind = Corfedo.Contracts.Integrations.IntegrationInboundKind.Event, TenantId = installation.TenantId, Payload = "{}"
        });

        Assert.False(await invoker.InvokeSystemAsync(Enter(installation, session, stale), Ct));
        await using (var db = fixture.TenantDb())
        {
            Assert.False(await db.IntegrationSessions.AnyAsync(Ct));
            Assert.False(await db.IntegrationSessionRequests.AnyAsync(Ct));
        }
        Assert.True(await invoker.InvokeSystemAsync(Enter(installation, session, current), Ct));
    }

    // The lease of the attempt that entered ended and a second attempt claimed the request, as after a takeover: only the second one's leave
    // releases the session.
    [Fact]
    public async Task An_attempt_that_no_longer_holds_its_request_does_not_leave()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture));
        var invoker = host.Services.GetRequiredService<OperationInvoker>();
        var session = Session(fixture, installation, "D0ADA", "1.0");
        var stale = await ClaimAsync(host, installation);
        Assert.True(await invoker.InvokeSystemAsync(Enter(installation, session, stale), Ct));
        Assert.True(await invoker.InvokeSystemAsync(new EndInboundRequest { Lease = stale }, Ct));
        var current = await InboundProcessing.ClaimAsync(host, new()
        {
            InboundId = stale.Key, AppId = installation.AppId, Provider = Corfedo.Contracts.Integrations.IntegrationProviderKind.Slack,
            Kind = Corfedo.Contracts.Integrations.IntegrationInboundKind.Event, TenantId = installation.TenantId, Payload = "{}"
        });

        await invoker.InvokeSystemAsync(new LeaveIntegrationSession { Session = session, Lease = stale }, Ct);
        await using (var db = fixture.TenantDb())
            Assert.Equal(stale.Key, (await db.IntegrationSessions.SingleAsync(Ct)).ActiveInboundId);

        await invoker.InvokeSystemAsync(new LeaveIntegrationSession { Session = session, Lease = current }, Ct);
        await using var check = fixture.TenantDb();
        Assert.False(await check.IntegrationSessions.AnyAsync(Ct));
    }

    [Fact]
    public async Task A_session_with_a_waiting_request_cannot_be_deleted()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture));
        var invoker = host.Services.GetRequiredService<OperationInvoker>();
        var session = Session(fixture, installation, "D0ADA", "1.0");
        Assert.True(await invoker.InvokeSystemAsync(Enter(installation, session, await ClaimAsync(host, installation)), Ct));
        Assert.False(await invoker.InvokeSystemAsync(Enter(installation, session, await ClaimAsync(host, installation)), Ct));

        await using var db = fixture.TenantDb();
        var refused = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlAsync($"DELETE FROM channels.integration_sessions", Ct));
        Assert.Equal(PostgresErrorCodes.RestrictViolation, refused.SqlState);
    }

    // The lease of a new recorded request with an empty body, as an attempt holds it.
    private static Task<Lease<Guid>> ClaimAsync(IntegrationHosts host, IntegrationInstallation installation) => InboundProcessing.ClaimAsync(host, new()
    {
        InboundId = Guid.NewGuid(), AppId = installation.AppId, Provider = Corfedo.Contracts.Integrations.IntegrationProviderKind.Slack,
        Kind = Corfedo.Contracts.Integrations.IntegrationInboundKind.Event, TenantId = installation.TenantId, InstallationId = installation.InstallationId,
        Payload = "{}"
    });

    private static IntegrationSessionKey Session(Corfedo.Testing.Identity.IdentityFixture fixture, IntegrationInstallation installation, string channel,
        string thread) => new() { TenantId = fixture.Tenant, InstallationId = installation.InstallationId, ChannelId = channel, ThreadId = thread };

    private static EnterIntegrationSession Enter(IntegrationInstallation installation, IntegrationSessionKey session, Lease<Guid> lease) =>
        new() { Session = session, Lease = lease, AppId = installation.AppId, Payload = "{}" };
}
