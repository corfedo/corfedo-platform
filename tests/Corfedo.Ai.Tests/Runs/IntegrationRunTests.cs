using Corfedo.Channel.Integrations.Deliveries;
using Corfedo.Features.Integrations;
using Corfedo.Testing.Hosting.Events;
using Corfedo.Ai.Conversations;
using Corfedo.Ai.Runs;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Catalog;
using Corfedo.Testing.Execution;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Integrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Ai.Tests.Runs;

[Trait("Category", "Integration")]
public sealed class IntegrationRunTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly InvocationCaller Integrations = Workloads.Caller(PlatformRole.Integrations)!;

    [Fact]
    public async Task A_run_started_through_slack_ingress_records_the_installation_and_answers_with_slack_conventions()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var installation = (await IntegrationTestData.InstallAsync(fixture, seeded.Profile)).InstallationId;
        using var host = await StartAsync(fixture);
        var started = await Invoke(host, Start(seeded.Profile), Integration(fixture.Authority, installation));
        Assert.Equal(StartAgentRunOutcome.Started, started.Outcome);

        await using var db = fixture.TenantDb();
        var run = await db.AgentRuns.SingleAsync(Ct);
        Assert.Equal((AgentRunOrigin.Integration, installation, IntegrationProviders.Slack, (string?)null, (string?)null),
            (run.Origin, run.CredentialReference, run.ClientName, run.UserAgent, run.NetworkAddress));
        Assert.Equal(AiOutputChannel.Slack, (await db.AgentRunCompositions.SingleAsync(Ct)).OutputChannel);
        var audit = await db.AuditEvents.SingleAsync(x => x.Action == "ai.run.started", Ct);
        Assert.Equal((AuditChannel.Integration, AuditChannel.Integration, AuditCredentialKind.IntegrationInstallation, installation),
            (audit.Channel, audit.Origin, audit.CredentialKind, audit.CredentialReference));

        // Tool calls of the run keep the integration as origin and client.
        var stored = await StoredRunAuthority.Of(db.AgentRuns).SingleAsync(Ct);
        var call = stored.Invocation(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(1)).Provenance;
        Assert.Equal((InvocationChannel.Ai, InvocationChannel.Integration, IntegrationProviders.Slack), (call.Channel, call.Origin, call.ClientName));

        var cancelled = await host.Services.GetRequiredService<OperationInvoker>().InvokeAsync(new CancelAgentRunRequest { RunId = started.RunId!.Value },
            new TrustedInvocation(Integrations, Integration(fixture.Authority, installation)), Ct);
        Assert.Equal(CancelAgentRunOutcome.Cancelled, cancelled.Outcome);
    }

    // The relay watches as the requester through the installation: only runs started through it. The channel checks the installation.
    [Fact]
    public async Task A_watch_through_an_installation_follows_only_its_runs()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var installation = (await IntegrationTestData.InstallAsync(fixture, seeded.Profile)).InstallationId;
        using var host = await StartAsync(fixture);
        var invoker = host.Services.GetRequiredService<OperationInvoker>();
        var integration = Integration(fixture.Authority, installation);
        var throughSlack = (await Invoke(host, Start(seeded.Profile), integration)).RunId!.Value;
        var throughWeb = (await invoker.InvokeAsync(Start(seeded.Profile), new TrustedInvocation(Workloads.Caller(PlatformRole.Web)!, fixture.Authority), Ct)).RunId!.Value;

        async Task<WatchAgentRunItem> FirstAsync(Guid run, InvocationAuthority authority)
        {
            await using var watch = invoker.StreamAsync(new WatchAgentRunRequest { RunId = run }, new TrustedInvocation(Integrations, authority), Ct)
                .GetAsyncEnumerator(Ct);
            Assert.True(await watch.MoveNextAsync());
            return watch.Current;
        }
        Assert.Equal(WatchAgentRunItemKind.Snapshot, (await FirstAsync(throughSlack, integration)).Kind);
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() => FirstAsync(throughWeb, integration))).Code);
        Assert.Equal(FailureCode.NotFound,
            (await Assert.ThrowsAsync<OperationFailure>(() => FirstAsync(throughSlack, Integration(fixture.Authority, Guid.NewGuid())))).Code);
    }

    // The relay reads the finished answer from the conversation as the requester through the installation, under the watch's rule.
    [Fact]
    public async Task A_conversation_read_through_an_installation_shows_only_conversations_of_its_runs()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var installation = (await IntegrationTestData.InstallAsync(fixture, seeded.Profile)).InstallationId;
        using var host = await StartAsync(fixture);
        var invoker = host.Services.GetRequiredService<OperationInvoker>();
        var integration = Integration(fixture.Authority, installation);
        var throughSlack = await Invoke(host, Start(seeded.Profile), integration);
        var throughWeb = (await invoker.InvokeAsync(Start(seeded.Profile), new TrustedInvocation(Workloads.Caller(PlatformRole.Web)!, fixture.Authority), Ct))
            .ConversationId!.Value;

        Task<GetConversationResponse> ReadAsync(Guid conversation, InvocationAuthority authority) =>
            invoker.InvokeAsync(new GetConversationRequest { ConversationId = conversation, Limit = 1 }, new TrustedInvocation(Integrations, authority), Ct).AsTask();
        var read = await ReadAsync(throughSlack.ConversationId!.Value, integration);
        Assert.Equal(throughSlack.RunId, Assert.Single(Assert.Single(read.Messages).Runs).RunId);
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() => ReadAsync(throughWeb, integration))).Code);
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() =>
            ReadAsync(throughSlack.ConversationId!.Value, Integration(fixture.Authority, Guid.NewGuid())))).Code);
    }

    [Fact]
    public async Task Another_integration_client_answers_with_api_conventions()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var installation = (await IntegrationTestData.InstallAsync(fixture, seeded.Profile)).InstallationId;
        using var host = await StartAsync(fixture);
        var authority = Integration(fixture.Authority, installation);
        await Invoke(host, Start(seeded.Profile), authority with { Provenance = authority.Provenance with { ClientName = "github" } });
        await using var db = fixture.TenantDb();
        Assert.Equal(AiOutputChannel.Api, (await db.AgentRunCompositions.SingleAsync(Ct)).OutputChannel);
    }

    [Fact]
    public async Task A_run_started_through_teams_starts_a_teams_conversation_and_answers_with_teams_conventions()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var installation = (await IntegrationTestData.TeamsInstallAsync(fixture, seeded.Profile)).InstallationId;
        using var host = await StartAsync(fixture);
        var authority = Integration(fixture.Authority, installation);
        var started = await Invoke(host, Start(seeded.Profile), authority with { Provenance = authority.Provenance with { ClientName = IntegrationProviders.Teams } });
        Assert.Equal(StartAgentRunOutcome.Started, started.Outcome);

        await using var db = fixture.TenantDb();
        Assert.Equal(ConversationSource.Teams, (await db.Conversations.SingleAsync(x => x.ConversationId == started.ConversationId, Ct)).Source);
        Assert.Equal((IntegrationProviders.Teams, AiOutputChannel.Teams),
            ((await db.AgentRuns.SingleAsync(Ct)).ClientName, (await db.AgentRunCompositions.SingleAsync(Ct)).OutputChannel));
    }

    [Fact]
    public async Task Only_the_integrations_workload_asserts_integration_and_only_exposed_operations_are_reachable()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await StartAsync(fixture);
        var invoker = host.Services.GetRequiredService<OperationInvoker>();
        var integration = Integration(fixture.Authority, (await IntegrationTestData.InstallAsync(fixture, seeded.Profile)).InstallationId);

        foreach (var role in new[] { PlatformRole.Web, PlatformRole.Api, PlatformRole.Mcp, PlatformRole.Issuer })
            Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() =>
                invoker.InvokeAsync(Start(seeded.Profile), new TrustedInvocation(Workloads.Caller(role)!, integration), Ct).AsTask())).Code);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() =>
            invoker.InvokeAsync(new ListConversationsRequest(), new TrustedInvocation(Integrations, integration), Ct).AsTask())).Code);
        await using var db = fixture.TenantDb();
        Assert.False(await db.AgentRuns.AnyAsync(Ct));
    }

    // The profile the channel sends grants nothing: the linked user may use it only as on Web.
    [Fact]
    public async Task Integration_runs_check_the_profile_as_on_web_and_a_revocation_cancels_them_and_refuses_later_starts()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var restricted = await AiTestData.SeedAsync(fixture, AgentProfileAvailability.Groups);
        var installation = (await IntegrationTestData.InstallAsync(fixture, restricted.Profile)).InstallationId;
        using var host = await StartAsync(fixture);
        var member = Integration(fixture.Authority with { ActorId = fixture.OtherActor, ContinuityId = Guid.NewGuid() }, installation);
        var administrator = Integration(fixture.Authority, installation);

        Assert.Equal(StartAgentRunOutcome.ProfileUnavailable, (await Invoke(host, Start(restricted.Profile), member)).Outcome);
        var started = await Invoke(host, Start(restricted.Profile), administrator);
        Assert.Equal(StartAgentRunOutcome.Started, started.Outcome);

        Assert.Equal(1, await RevokeAsync(host, fixture, installation, 1));
        Assert.Equal(FailureCode.Unauthenticated, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, Start(restricted.Profile), administrator))).Code);
        await using var tenant = fixture.TenantDb();
        Assert.Equal(AgentRunOutcome.Cancelled, (await tenant.AgentRuns.SingleAsync(x => x.Id == started.RunId, Ct)).Outcome);
        var audit = await tenant.AuditEvents.SingleAsync(x => x.Action == "ai.run.cancel_requested", Ct);
        Assert.Equal((AuditSourceKind.Worker, RevokeCredentialHandler.Source), (audit.Source, audit.SourceName));
    }

    // The start holds the credential's lock shared, so the revocation waits for its commit and then cancels its run. The blocker holds the
    // profile version the start's message references, which keeps the start open after its fence check.
    [Fact]
    public async Task A_revocation_waits_for_a_start_that_passed_the_fence_and_cancels_its_run()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var installation = (await IntegrationTestData.InstallAsync(fixture, seeded.Profile)).InstallationId;
        using var host = await StartAsync(fixture);
        Task<StartAgentRunResponse> start;
        Task<int> revocation;
        await using (var blocker = fixture.TenantDb())
        await using (var transaction = await blocker.Database.BeginTransactionAsync(Ct))
        {
            await blocker.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM ai.profile_versions WHERE \"ProfileId\" = {seeded.Profile} FOR UPDATE", Ct);
            var holder = await SessionAsync(blocker);
            start = Invoke(host, Start(seeded.Profile), Integration(fixture.Authority, installation));
            var starting = Assert.Single(await BlockedByAsync(fixture, holder, 1, "a blocked run start"));
            revocation = RevokeAsync(host, fixture, installation, 1);
            await BlockedByAsync(fixture, starting, 1, "a revocation blocked by the start");
            Assert.False(revocation.IsCompleted);
            await transaction.CommitAsync(Ct);
        }
        var run = (await start.WaitAsync(TimeSpan.FromSeconds(30), Ct)).RunId;
        Assert.Equal(1, await revocation.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        await using var db = fixture.TenantDb();
        Assert.Equal(AgentRunOutcome.Cancelled, (await db.AgentRuns.SingleAsync(x => x.Id == run, Ct)).Outcome);
    }

    // The revocation holds the credential's lock exclusively, so a start waiting for it sees the raised fence and is refused.
    [Fact]
    public async Task A_start_waiting_for_a_revocation_sees_its_fence_and_is_refused()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var installation = (await IntegrationTestData.InstallAsync(fixture, seeded.Profile)).InstallationId;
        using var host = await StartAsync(fixture);
        Task<int> revocation;
        Task<StartAgentRunResponse> start;
        await using (var blocker = fixture.TenantDb())
        await using (var transaction = await blocker.Database.BeginTransactionAsync(Ct))
        {
            await CredentialFence.LockAsync(blocker, fixture.Tenant, installation, exclusive: true, Ct);
            var holder = await SessionAsync(blocker);
            revocation = RevokeAsync(host, fixture, installation, 1);
            await BlockedByAsync(fixture, holder, 1, "a blocked revocation");
            start = Invoke(host, Start(seeded.Profile), Integration(fixture.Authority, installation));
            await BlockedByAsync(fixture, holder, 2, "a blocked run start");
            await transaction.CommitAsync(Ct);
        }
        Assert.Equal(0, await revocation.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Equal(FailureCode.Unauthenticated, (await Assert.ThrowsAsync<OperationFailure>(() => start.WaitAsync(TimeSpan.FromSeconds(30), Ct))).Code);
        await using var db = fixture.TenantDb();
        Assert.False(await db.AgentRuns.AnyAsync(Ct));
    }

    [Fact]
    public async Task A_repeated_or_older_revocation_never_lowers_the_fence()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var installation = (await IntegrationTestData.InstallAsync(fixture, seeded.Profile)).InstallationId;
        using var host = await StartAsync(fixture);
        await RevokeAsync(host, fixture, installation, 3);
        await RevokeAsync(host, fixture, installation, 3);
        await RevokeAsync(host, fixture, installation, 2);

        await using (var db = fixture.TenantDb())
            Assert.Equal(3, (await db.RevokedCredentials.SingleAsync(Ct)).Revision);
        Assert.Equal(FailureCode.Unauthenticated, (await Assert.ThrowsAsync<OperationFailure>(() =>
            Invoke(host, Start(seeded.Profile), Integration(fixture.Authority, installation, 3)))).Code);
        Assert.Equal(StartAgentRunOutcome.Started, (await Invoke(host, Start(seeded.Profile), Integration(fixture.Authority, installation, 4))).Outcome);
    }

    // A fence committed without its cancellations, as when the first delivery stops after its first transaction: the redelivery cancels them.
    [Fact]
    public async Task A_redelivered_revocation_cancels_the_runs_an_interrupted_one_left()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var installation = (await IntegrationTestData.InstallAsync(fixture, seeded.Profile)).InstallationId;
        using var host = await StartAsync(fixture);
        var runs = new[]
        {
            (await Invoke(host, Start(seeded.Profile), Integration(fixture.Authority, installation))).RunId,
            (await Invoke(host, Start(seeded.Profile), Integration(fixture.Authority, installation))).RunId
        };
        await using (var db = fixture.TenantDb())
        {
            db.RevokedCredentials.Add(new() { TenantId = fixture.Tenant, CredentialReference = installation, Revision = 1, RevokedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal(2, await RevokeAsync(host, fixture, installation, 1));
        await using var tenant = fixture.TenantDb();
        Assert.All(await tenant.AgentRuns.Where(x => runs.Contains(x.Id)).Select(x => x.Outcome).ToListAsync(Ct),
            outcome => Assert.Equal(AgentRunOutcome.Cancelled, outcome));
    }

    // Suspension advances the installation to revision 2 and resume to 3: the suspension's revocation, even redelivered, leaves later runs.
    [Fact]
    public async Task A_revocation_leaves_runs_started_at_a_later_revision()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var installation = (await IntegrationTestData.InstallAsync(fixture, seeded.Profile)).InstallationId;
        using var host = await StartAsync(fixture);
        var before = (await Invoke(host, Start(seeded.Profile), Integration(fixture.Authority, installation))).RunId;
        Assert.Equal(1, await RevokeAsync(host, fixture, installation, 2));
        var after = (await Invoke(host, Start(seeded.Profile), Integration(fixture.Authority, installation, 3))).RunId;
        Assert.Equal(0, await RevokeAsync(host, fixture, installation, 2));

        await using var db = fixture.TenantDb();
        Assert.Equal(AgentRunOutcome.Cancelled, (await db.AgentRuns.SingleAsync(x => x.Id == before, Ct)).Outcome);
        var later = await db.AgentRuns.SingleAsync(x => x.Id == after, Ct);
        Assert.Equal((3L, (AgentRunOutcome?)null), (later.CredentialRevision!.Value, later.Outcome));
    }

    [Fact]
    public async Task Slack_conversations_continue_only_in_slack_and_are_listed_apart_from_web_conversations()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var first = await CatalogTestData.AddRepositoryAsync(fixture, external: "1");
        await CatalogTestData.AddRepositoryAsync(fixture, external: "2");
        var installation = (await IntegrationTestData.InstallAsync(fixture, seeded.Profile)).InstallationId;
        using var host = await StartAsync(fixture);
        var invoker = host.Services.GetRequiredService<OperationInvoker>();
        var browser = new TrustedInvocation(Workloads.Caller(PlatformRole.Web)!, fixture.Authority);
        // The installation's selection is the authority's selection and limits the run's repositories.
        var slack = Integration(fixture.Authority, installation) with
        {
            Selection = new() { Repositories = new() { Mode = ResourceSelectionMode.Only, Ids = [first] } }
        };

        var fromSlack = await Invoke(host, Start(seeded.Profile), slack);
        var fromWeb = await invoker.InvokeAsync(Start(seeded.Profile), browser, Ct);
        await using (var db = fixture.TenantDb())
        {
            Assert.Equal([first], (await db.AgentRuns.SingleAsync(x => x.Id == fromSlack.RunId, Ct)).Authority.RepositoryIds);
            Assert.Equal(ConversationSource.Slack, (await db.Conversations.SingleAsync(x => x.ConversationId == fromSlack.ConversationId, Ct)).Source);
        }
        await invoker.InvokeAsync(new CancelAgentRunRequest { RunId = fromSlack.RunId!.Value }, browser, Ct);
        await invoker.InvokeAsync(new CancelAgentRunRequest { RunId = fromWeb.RunId!.Value }, browser, Ct);

        // Web cannot continue, retry or rename a Slack conversation, and Slack cannot continue a Web one.
        Assert.Equal(StartAgentRunOutcome.OtherSource,
            (await invoker.InvokeAsync(Start(seeded.Profile) with { ConversationId = fromSlack.ConversationId }, browser, Ct)).Outcome);
        Assert.Equal(StartAgentRunOutcome.OtherSource,
            (await invoker.InvokeAsync(new RetryAgentRunRequest { RunId = fromSlack.RunId.Value, ProfileId = seeded.Profile }, browser, Ct)).Outcome);
        Assert.Equal(StartAgentRunOutcome.OtherSource, (await Invoke(host, Start(seeded.Profile) with { ConversationId = fromWeb.ConversationId }, slack)).Outcome);
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() => invoker.InvokeAsync(new RenameConversationRequest
            { ConversationId = fromSlack.ConversationId!.Value, Title = "Renamed", ExpectedRevision = 1 }, browser, Ct).AsTask())).Code);

        async Task<Guid[]> Listed(AiConversationSourceFilter? source) => [.. (await invoker.InvokeAsync(
            source is { } filter ? new ListConversationsRequest { Source = filter } : new ListConversationsRequest(), browser, Ct)).Conversations
            .Select(x => x.ConversationId)];
        Assert.Equal([fromWeb.ConversationId!.Value], await Listed(null));
        Assert.Equal([fromSlack.ConversationId!.Value], await Listed(AiConversationSourceFilter.Slack));
        Assert.Equal(2, (await Listed(AiConversationSourceFilter.All)).Length);
        Assert.Equal(AiConversationSource.Slack, (await invoker.InvokeAsync(new GetConversationRequest { ConversationId = fromSlack.ConversationId.Value },
            browser, Ct)).Conversation.Source);

        // The Slack thread is bound to its conversation, and the run has its delivery.
        await using (var db = fixture.TenantDb())
        {
            var now = DateTimeOffset.UtcNow;
            db.AddRange(new IntegrationConversationBinding
            {
                TenantId = fixture.Tenant, InstallationId = installation, ExternalChannelId = "D0ADA", ExternalThreadId = "1.0", ActorId = fixture.Actor,
                ConversationId = fromSlack.ConversationId.Value, AccessRevision = 1, BoundAt = now
            }, new IntegrationDelivery
            {
                RunId = fromSlack.RunId.Value, TenantId = fixture.Tenant, InstallationId = installation, InboundId = Guid.NewGuid(), ActorId = fixture.Actor,
                ConversationId = fromSlack.ConversationId.Value, ExternalChannelId = "D0ADA", ExternalThreadId = "1.0", State = IntegrationDeliveryState.Delivered,
                Revision = 1, CreatedAt = now, UpdatedAt = now
            });
            await db.SaveChangesAsync(Ct);
        }

        // Deleting a conversation publishes its deletion to both integrations areas, whatever its source. Their subscriptions are paused, so
        // the purge below meets the integrations records the subscriptions remove or end.
        await using var system = fixture.SystemDb();
        await EventJobs.PauseAsync(host.Services, system, IntegrationsSubscriptions.ConversationDeleted, DeliverySubscriptions.ConversationDeleted);
        await invoker.InvokeAsync(new DeleteConversationRequest { ConversationId = fromWeb.ConversationId.Value }, browser, Ct);
        await invoker.InvokeAsync(new DeleteConversationRequest { ConversationId = fromSlack.ConversationId.Value }, browser, Ct);
        Assert.Equal((2, 2), (await EventJobs.PublishedAsync(system, IntegrationsSubscriptions.ConversationDeleted, Ct),
            await EventJobs.PublishedAsync(system, DeliverySubscriptions.ConversationDeleted, Ct)));

        // Purging the Slack conversation leaves the integrations area's records, which it removes or ends on the deletion event.
        Assert.True(await invoker.InvokeSystemAsync(new PurgeConversation { TenantId = fixture.Tenant, ConversationId = fromSlack.ConversationId.Value }, Ct));
        await using (var db = fixture.TenantDb())
            Assert.Equal((false, true, true), (await db.Conversations.AnyAsync(x => x.ConversationId == fromSlack.ConversationId, Ct),
                await db.IntegrationConversationBindings.AnyAsync(Ct), await db.IntegrationDeliveries.AnyAsync(Ct)));
    }

    // MCP conversations are visible only to MCP; the API sees only its own, and the browser and integrations every other source.
    [Fact]
    public void A_run_starts_conversations_of_its_channel_and_continues_only_those()
    {
        static RunProvenance From(InvocationChannel origin, string? client = null) => new(ActorOperation.Context(new InvocationAuthority
        {
            ActorId = Guid.NewGuid(), TenantId = Guid.NewGuid(), ContinuityId = Guid.NewGuid(), ValidUntil = DateTimeOffset.MaxValue,
            Selection = ResourceSelection.All, Permissions = DelegatedPermissions.ActiveAll,
            Provenance = new() { CorrelationId = Guid.NewGuid(), Channel = origin, Origin = origin, ClientName = client }
        }));
        var (browser, api, mcp, slack) = (From(InvocationChannel.Browser), From(InvocationChannel.Api), From(InvocationChannel.Mcp),
            From(InvocationChannel.Integration, IntegrationProviders.Slack));
        Assert.Equal([ConversationSource.Web, ConversationSource.Api, ConversationSource.Mcp, ConversationSource.Slack],
            new[] { browser, api, mcp, slack }.Select(x => x.ConversationSource));
        foreach (var source in Enum.GetValues<ConversationSource>())
        {
            Assert.Equal([source == ConversationSource.Web, source == ConversationSource.Api, source == ConversationSource.Mcp, source == ConversationSource.Slack],
                new[] { browser, api, mcp, slack }.Select(x => x.MayContinue(new Conversation { Source = source })));
            Assert.Equal([source != ConversationSource.Mcp, source == ConversationSource.Api, source == ConversationSource.Mcp, source != ConversationSource.Mcp],
                new[] { browser, api, mcp, slack }.Select(x => x.MaySee(source)));
        }
    }

    [Fact]
    public void Integration_provenance_names_its_installation_and_provider_without_an_address()
    {
        var valid = new InvocationProvenance
        {
            CorrelationId = Guid.NewGuid(), Channel = InvocationChannel.Integration, Origin = InvocationChannel.Integration,
            CredentialReference = Guid.NewGuid(), CredentialRevision = 1, ClientName = IntegrationProviders.Slack
        };
        valid.Validate();
        foreach (var invalid in new[]
                 {
                     valid with { CredentialReference = null }, valid with { CredentialRevision = null }, valid with { CredentialRevision = -1 },
                     valid with { ClientName = null }, valid with { ClientName = "" },
                     valid with { NetworkAddress = "192.0.2.1" }, valid with { UserAgent = "Slackbot" }
                 })
            Assert.Equal(FailureCode.Unauthenticated, Assert.Throws<OperationFailure>(invalid.Validate).Code);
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

    private static async Task<int> RevokeAsync(IHost host, IdentityFixture fixture, Guid installation, long revision) =>
        await host.Services.GetRequiredService<OperationInvoker>().InvokeSystemAsync(
            new RevokeCredential { TenantId = fixture.Tenant, CredentialReference = installation, Revision = revision }, Ct);

    private static async Task<int> SessionAsync(CorfedoDbContext db) =>
        await db.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"").SingleAsync(Ct);

    // Waits until at least count sessions of the fixture's database wait for a lock that the holder session holds, and returns them. Other
    // databases' and background services' lock waits are not the test's.
    private static async Task<int[]> BlockedByAsync(IdentityFixture fixture, int holder, int count, string description)
    {
        int[] blocked = [];
        await Eventual.UntilAsync(async () =>
        {
            await using var db = fixture.SystemDb();
            blocked = await db.Database.SqlQuery<int>($"""
                SELECT pid AS "Value" FROM pg_stat_activity WHERE datname = current_database() AND {holder} = ANY(pg_blocking_pids(pid))
                """).ToArrayAsync(Ct);
            return blocked.Length >= count;
        }, description, TimeSpan.FromSeconds(30));
        return blocked;
    }

    private static StartAgentRunRequest Start(Guid profile) => new() { ClientMessageId = Guid.NewGuid(), Text = "Where is the index built?", ProfileId = profile };

    private static async Task<StartAgentRunResponse> Invoke(IHost host, StartAgentRunRequest request, InvocationAuthority authority) =>
        await host.Services.GetRequiredService<OperationInvoker>().InvokeAsync(request, new TrustedInvocation(Integrations, authority), Ct);

    private static async Task<IHost> StartAsync(IdentityFixture fixture)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway, null, AccessTestHost.GatewayAndAiApi);
        await host.StartAsync(Ct);
        return host;
    }
}
