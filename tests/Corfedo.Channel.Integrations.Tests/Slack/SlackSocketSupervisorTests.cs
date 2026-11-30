using System.Text.Json.Nodes;
using Corfedo.Channel.Integrations.Slack.SocketMode;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Integrations.Slack;
using Corfedo.Features.Integrations.Slack.Client;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Integrations;
using Corfedo.Testing.Slack;
using Corfedo.Troupe.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Channel.Integrations.Tests.Slack;

/// <summary>Socket Mode connections of the integrations role on leased slots, against the Slack fake.</summary>
[Trait("Category", "Integration")]
public sealed class SlackSocketSupervisorTests
{
    private const string SlackAppId = "A0SOCK";
    private static readonly SlackSocketModeOptions Options = new()
    {
        Slots = 2, Lease = TimeSpan.FromSeconds(1), Renew = TimeSpan.FromMilliseconds(100), Reconnect = TimeSpan.FromMilliseconds(100), MaximumReconnect = TimeSpan.FromMilliseconds(400)
    };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Requests_are_recorded_once_and_acknowledged_after_the_commit_and_others_only_as_recordable()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = Replicas(fixture, slack);
        var app = await AppAsync(fixture, host, slack, "xapp-one");
        var installation = await IntegrationTestData.InstallAsync(fixture, app: app.AppId, workspace: "T0ACME");
        await using var supervisor = await SuperviseAsync(host, Options);
        await slack.WaitUntilAsync(() => slack.SocketMode.Connections.Count == 2);

        var first = await SendEventAsync(slack, "Ev1");
        var again = await SendEventAsync(slack, "Ev1");
        var command = await slack.SocketMode.SendAsync(SlackAppId, SlackSocketMode.SlashCommands, new JsonObject
        {
            ["command"] = "/corfedo", ["text"] = "help", ["trigger_id"] = "trigger-1", ["api_app_id"] = SlackAppId, ["team_id"] = "T0ACME"
        });
        // A view submission has no defined identity: acknowledged without a record. Another app's request is not acknowledged.
        var view = await slack.SocketMode.SendAsync(SlackAppId, SlackSocketMode.Interactive, new JsonObject { ["type"] = "view_submission", ["api_app_id"] = SlackAppId });
        var foreign = await slack.SocketMode.SendAsync(SlackAppId, SlackSocketMode.EventsApi,
            SlackPayloads.EventCallback("A0OTHER", "T0ACME", "Ev2", SlackPayloads.AppUninstalled()));
        await slack.WaitUntilAsync(() => slack.SocketMode.Acknowledgements.Count == 4);

        await Task.Delay(Options.Renew * 3, Ct);
        Assert.Equal(new[] { first, again, command, view }.Order(), slack.SocketMode.Acknowledgements.Select(x => x.EnvelopeId).Order());
        Assert.DoesNotContain(foreign, slack.SocketMode.Acknowledgements.Select(x => x.EnvelopeId));
        await using var db = fixture.SystemDb();
        var records = await db.IntegrationInboundRecords.AsNoTracking().OrderBy(x => x.DeduplicationKey).ToListAsync(Ct);
        Assert.Equal([("Ev1", IntegrationInboundKind.Event, (IntegrationQuestionSource?)IntegrationQuestionSource.DirectMessage),
                ("trigger-1", IntegrationInboundKind.SlashCommand, null)],
            records.Select(x => (x.DeduplicationKey, x.Kind, x.Question)));
        Assert.All(records, record => Assert.Equal((app.AppId, app.TenantId, (Guid?)installation.InstallationId), (record.AppId, record.TenantId, record.InstallationId)));
        // Each record holds its request's body for processing.
        Assert.All(records, record => Assert.NotNull(record.Payload));
    }

    [Fact]
    public async Task An_envelope_whose_inbox_commit_fails_is_not_acknowledged_and_its_redelivery_is_recorded_once()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        slack.SocketMode.RedeliveryTimeout = TimeSpan.FromMilliseconds(300);
        using var host = Replicas(fixture, slack);
        await AppAsync(fixture, host, slack, "xapp-one");
        // The record and its processing message are written; the commit fails.
        await using (var db = fixture.SystemDb())
            await db.Database.ExecuteSqlRawAsync("""
                CREATE FUNCTION channels.test_refuse_commit() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'commit refused'; END $$;
                CREATE CONSTRAINT TRIGGER test_refuse_commit AFTER INSERT ON channels.integration_inbound_records DEFERRABLE INITIALLY DEFERRED
                    FOR EACH ROW EXECUTE FUNCTION channels.test_refuse_commit();
                """, Ct);
        await using var supervisor = await SuperviseAsync(host, Options with { Slots = 1 });
        await slack.WaitUntilAsync(() => slack.SocketMode.Connections.Count == 1);

        var envelope = await SendEventAsync(slack, "Ev1");
        await slack.WaitUntilAsync(() => slack.SocketMode.Envelopes.Count(x => x.EnvelopeId == envelope) >= 2);
        Assert.Empty(slack.SocketMode.Acknowledgements);
        await using (var db = fixture.SystemDb())
        {
            Assert.False(await db.IntegrationInboundRecords.AnyAsync(Ct));
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER test_refuse_commit ON channels.integration_inbound_records", Ct);
        }

        await slack.WaitUntilAsync(() => slack.SocketMode.Acknowledgements.Count >= 1);
        await Task.Delay(slack.SocketMode.RedeliveryTimeout * 2, Ct);
        Assert.Equal([envelope], slack.SocketMode.Acknowledgements.Select(x => x.EnvelopeId).Distinct());
        await using var check = fixture.SystemDb();
        Assert.Equal("Ev1", (await check.IntegrationInboundRecords.AsNoTracking().SingleAsync(Ct)).DeduplicationKey);
        Assert.NotNull((await check.IntegrationInboundRecords.AsNoTracking().SingleAsync(Ct)).Payload);
    }

    [Fact]
    public async Task A_draft_app_becomes_ready_when_its_token_opens_a_connection_of_its_own_slack_app()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = Replicas(fixture, slack);
        var app = await AppAsync(fixture, host, slack, "xapp-one", IntegrationAppState.Draft);
        // This draft's token belongs to another Slack app, so its connections close and it stays a draft.
        var mismatched = await IntegrationTestData.SocketAppAsync(fixture, host.Encryption, "A0MISS", "xapp-other",
            IntegrationAppState.Draft);
        slack.AddAppToken("xapp-other", "A0OTHER");
        // Slack refuses this draft's token.
        var refused = await IntegrationTestData.SocketAppAsync(fixture, host.Encryption, "A0REFUSED", "xapp-unknown",
            IntegrationAppState.Draft);
        await using var supervisor = await SuperviseAsync(host, Options with { Slots = 1 });

        await EventuallyAsync(async () => (await AppRowAsync(fixture, app.AppId)).State == IntegrationAppState.Ready);
        await slack.WaitUntilAsync(() => slack.CallsTo("apps.connections.open").Count(x => x.Token == "xapp-other") >= 2);

        var ready = await AppRowAsync(fixture, app.AppId);
        Assert.Equal(2L, ready.Revision);
        Assert.Equal(IntegrationAppState.Draft, (await AppRowAsync(fixture, mismatched.AppId)).State);
        // The mismatched draft reconnects after each backoff, and each of its connections closes once its hello names the other app.
        await slack.WaitUntilAsync(() => slack.SocketMode.Connections.All(connection => connection.AppId == SlackAppId));
        await using var db = fixture.TenantDb();
        var audit = await db.AuditEvents.SingleAsync(x => x.Action == AuditActions.IntegrationAppReady.Name, Ct);
        Assert.Equal((Corfedo.Data.Entities.Audit.AuditSourceKind.Worker, SlackSocketSupervisor.Source, app.AppId.ToString("D")),
            (audit.Source, audit.SourceName, audit.SubjectKey));
        await using var system = fixture.SystemDb();
        Assert.True(await system.ChangeFeed.AnyAsync(x => x.Kind == ChangeKind.IntegrationApp && x.Key == app.AppId.ToString("D") && x.Revision == 2, Ct));
        // Each connection's outcome is the check of the app's token.
        await EventuallyAsync(async () => await system.IntegrationAppChecks.AsNoTracking().CountAsync(Ct) == 3);
        var checks = await system.IntegrationAppChecks.AsNoTracking().ToDictionaryAsync(x => x.AppId, Ct);
        Assert.Equal((app.AppTokenSecretId!.Value, (string?)null), (checks[app.AppId].CredentialId, checks[app.AppId].FailureCode));
        Assert.NotNull(checks[app.AppId].SucceededAt);
        Assert.Equal((mismatched.AppTokenSecretId!.Value, "app_mismatch", (DateTimeOffset?)null),
            (checks[mismatched.AppId].CredentialId, checks[mismatched.AppId].FailureCode, checks[mismatched.AppId].SucceededAt));
        Assert.Equal("invalid_auth", checks[refused.AppId].FailureCode);
    }

    [Fact]
    public async Task Another_replica_takes_over_a_released_slot_and_a_lost_lease_closes_its_connection()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = Replicas(fixture, slack);
        var app = await AppAsync(fixture, host, slack, "xapp-one");
        var one = Options with { Slots = 1 };
        var first = await SuperviseAsync(host, one);
        await slack.WaitUntilAsync(() => slack.SocketMode.Connections.Count == 1);
        await using var second = await SuperviseAsync(host, one);
        await Task.Delay(Options.Renew * 5, Ct);
        Assert.Single(slack.SocketMode.Connections);

        // The first replica stops and releases its slot; the second takes it and records on it.
        await first.DisposeAsync();
        await slack.WaitUntilAsync(() => slack.SocketMode.Connections.Count == 1 && slack.CallsTo("apps.connections.open").Count == 2);
        // A released lease is removed, so the new claim starts at the first generation.
        var taken = await LeaseAsync(fixture, app.AppId);
        await SendEventAsync(slack, "Ev1");
        await slack.WaitUntilAsync(() => slack.SocketMode.Acknowledgements.Count == 1);

        // A takeover by another owner after expiry: the holder's renewal fails and its connection closes; nothing is recorded meanwhile.
        await using (var db = fixture.SystemDb())
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE channels.slack_socket_leases SET \"OwnerId\" = {Guid.NewGuid()}, \"Generation\" = \"Generation\" + 1, \"ExpiresAt\" = clock_timestamp() + interval '1 hour' WHERE \"AppId\" = {app.AppId}", Ct);
        await slack.WaitUntilAsync(() => slack.SocketMode.Connections.Count == 0);
        Assert.Equal(taken.Generation + 1, (await LeaseAsync(fixture, app.AppId)).Generation);
        await using (var db = fixture.SystemDb())
            Assert.Equal(1, await db.IntegrationInboundRecords.CountAsync(Ct));
    }

    [Fact]
    public async Task A_new_app_level_token_replaces_connections_slot_by_slot_within_the_limit_and_disabling_closes_them()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        slack.SocketMode.ConnectionLimit = Options.Slots;
        using var host = Replicas(fixture, slack);
        var app = await AppAsync(fixture, host, slack, "xapp-one");
        await using var supervisor = await SuperviseAsync(host, Options);
        await slack.WaitUntilAsync(() => slack.SocketMode.Connections.Count == 2);

        // A credential change stores the new token and returns the app to draft, as the app handlers do.
        slack.AddAppToken("xapp-two", SlackAppId);
        await using (var db = fixture.TenantDb())
        {
            var stored = await db.SlackApps.SingleAsync(x => x.AppId == app.AppId, Ct);
            stored.AppTokenSecretId = new SecretStorage(db, host.Encryption)
                .AddTenant(fixture.Tenant, SlackAppHandlers.AppTokenPurpose, "xapp-two"u8);
            await db.SaveChangesAsync(Ct);
            await IntegrationTestData.SetAppStateAsync(db, app.AppId, IntegrationAppState.Draft);
        }
        await slack.WaitUntilAsync(() => slack.CallsTo("apps.connections.open").Count(x => x.Token == "xapp-two") == 2 && slack.SocketMode.Connections.Count == 2);
        await EventuallyAsync(async () => (await AppRowAsync(fixture, app.AppId)).State == IntegrationAppState.Ready);
        Assert.Equal(0, slack.SocketMode.RefusedConnections);
        await SendEventAsync(slack, "Ev1");
        await slack.WaitUntilAsync(() => slack.SocketMode.Acknowledgements.Count == 1);

        await using (var db = fixture.SystemDb())
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE channels.integration_apps SET \"State\" = {(int)IntegrationAppState.Disabled} WHERE \"AppId\" = {app.AppId}", Ct);
        await slack.WaitUntilAsync(() => slack.SocketMode.Connections.Count == 0);
        await EventuallyAsync(async () =>
        {
            await using var db = fixture.SystemDb();
            return !await db.SlackSocketLeases.AnyAsync(Ct);
        });
    }

    [Fact]
    public async Task A_connection_that_slacknet_stops_reconnecting_is_replaced_after_the_backoff()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = Replicas(fixture, slack);
        await AppAsync(fixture, host, slack, "xapp-one");
        await using var supervisor = await SuperviseAsync(host, Options with { Slots = 1 });
        await slack.WaitUntilAsync(() => slack.SocketMode.Connections.Count == 1);

        // A Slack error on reconnect ends SlackNet's client without notice.
        slack.Inject("apps.connections.open", SlackFault.Error("internal_error"));
        slack.SocketMode.Drop(slack.SocketMode.Connections[0]);
        await slack.WaitUntilAsync(() => slack.CallsTo("apps.connections.open").Count == 3 && slack.SocketMode.Connections.Count == 1);
        await SendEventAsync(slack, "Ev1");
        await slack.WaitUntilAsync(() => slack.SocketMode.Acknowledgements.Count == 1);
    }

    private static Task<string> SendEventAsync(SlackFake slack, string eventId) => slack.SocketMode.SendAsync(SlackAppId, SlackSocketMode.EventsApi,
        SlackPayloads.EventCallback(SlackAppId, "T0ACME", eventId, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "1.0")));

    private static async Task<SlackApp> AppAsync(IdentityFixture fixture, SocketReplicas host, SlackFake slack, string token, IntegrationAppState state = IntegrationAppState.Ready)
    {
        slack.AddAppToken(token, SlackAppId);
        return await IntegrationTestData.SocketAppAsync(fixture, host.Encryption, SlackAppId, token, state);
    }

    private static async Task<IntegrationApp> AppRowAsync(IdentityFixture fixture, Guid appId)
    {
        await using var db = fixture.TenantDb();
        return await db.IntegrationApps.AsNoTracking().SingleAsync(x => x.AppId == appId, Ct);
    }

    private static async Task<SlackSocketLease> LeaseAsync(IdentityFixture fixture, Guid appId)
    {
        await using var db = fixture.SystemDb();
        return await db.SlackSocketLeases.AsNoTracking().SingleAsync(x => x.AppId == appId, Ct);
    }

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        for (var deadline = DateTime.UtcNow.AddSeconds(15); !await condition();)
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition did not hold in time.");
            await Task.Delay(50, Ct);
        }
    }

    private static SocketReplicas Replicas(IdentityFixture fixture, SlackFake slack) => new(fixture, slack);

    private static Task<Replica> SuperviseAsync(SocketReplicas replicas, SlackSocketModeOptions options) => replicas.StartAsync(options);

    // The integrations replicas of a test, each a process of its own that composes the Socket Mode connections within the integrations profile, over
    // one database and product secret key. Slack's Web API calls and Socket Mode connections go to the Slack fake, whose certificate they trust.
    private sealed class SocketReplicas(IdentityFixture fixture, SlackFake slack) : IDisposable
    {
        public SecretEncryption Encryption { get; } = new("integrations-test", new Dictionary<string, byte[]> { ["integrations-test"] = IntegrationHosts.SecretKey });

        public async Task<Replica> StartAsync(SlackSocketModeOptions options)
        {
            var files = IntegrationHosts.Files();
            IHost? host = null;
            try
            {
                var values = ProfileHost.Configuration(files, Corfedo.Testing.Hosting.Identity.OAuth.OAuthWorld.Hosting,
                    await fixture.Database.CreateRuntimeConnectionAsync(), null, ProfileHost.Values(options));
                // The slice hosts every Integrations operation handler, so it composes the delivery lease operations and the publish of events some of them use.
                host = ProfileHost.BuildSlice("integrations", root => root.Requires<Corfedo.Host.Roles.IntegrationsHost>()
                    .Requires<Corfedo.Channel.Integrations.Deliveries.Composition.IntegrationDeliveries>()
                    .Requires<Corfedo.Runtime.Scheduling.Composition.DurableEvents>()
                    .Requires<Corfedo.Channel.Integrations.Slack.Composition.SlackSocketMode>(), values, (builder, _) =>
                {
                    builder.RouteHttpClient<Corfedo.Channel.Integrations.Slack.Composition.SlackSocketMode, SlackSocketConnector>(slack.CreateHttpHandler);
                    builder.ReplaceForTest<SlackWebSockets>(ProfileHost.Owner,
                        ServiceDescriptor.Singleton(new SlackWebSockets { CertificateValidation = slack.CertificateValidation }));
                });
                await host.StartAsync(Ct);
                return new Replica(host, files);
            }
            catch
            {
                host?.Dispose();
                files.Dispose();
                throw;
            }
        }

        public void Dispose() => Encryption.Dispose();
    }

    private sealed class Replica(IHost host, ProfileFiles files) : IAsyncDisposable
    {
        private bool _stopped;

        public async ValueTask DisposeAsync()
        {
            if (_stopped) return;
            _stopped = true;
            try { await host.StopAsync(CancellationToken.None); }
            finally
            {
                host.Dispose();
                files.Dispose();
            }
        }
    }
}
