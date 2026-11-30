using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Execution;
using Corfedo.Features.Integrations.Slack;
using Corfedo.Runtime.Persistence;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Integrations;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Slack;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Host.Tests.Integrations;

/// <summary>The real Host executable in the webhooks role alone, on its own grant set, behind a simulated trusted TLS-terminating proxy.</summary>
[Trait("Category", "Integration")]
public sealed class SlackIngressTests : IAsyncLifetime
{
    private const string Workspace = "acme.corfedo.test", Team = "T0ACME";
    private const string Secret = "0123456789abcdef0123456789abcdef", OtherSecret = "fedcba9876543210fedcba9876543210";
    private PostgresDatabase _database = null!;
    private string _directory = null!;
    private Guid _tenant, _app, _other, _disabled, _signing, _installation;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _database = await PostgresDatabase.CreateAsync();
        _directory = Path.Combine(Path.GetTempPath(), "corfedo-webhooks-host-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        File.WriteAllBytes(Path.Combine(_directory, "host-v1.key"), RandomNumberGenerator.GetBytes(32));
        File.WriteAllText(Path.Combine(_directory, "active-key"), "host-v1\n");
        using var encryption = SecretKeyDirectory.Load(_directory);
        await using var db = new CorfedoDbContext(ProductDatabaseOptions.Create(_database.ConnectionString), new DatabaseAccessScope { Kind = DatabaseAccessKind.System });
        _tenant = Guid.NewGuid();
        // The previous slug stays an alias of the workspace.
        db.AddRange(new Tenant { TenantId = _tenant, Name = "Acme", Slug = "acme" }, new TenantAccessState { TenantId = _tenant },
            new TenantSlug { Slug = "acme-previous", TenantId = _tenant, CreatedAt = DateTimeOffset.UtcNow },
            new TenantSlug { Slug = "acme", TenantId = _tenant, CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(Ct);
        var secrets = new SecretStorage(db, encryption);
        SlackApp App(string slackAppId, string signing, IntegrationAppState state)
        {
            var app = new SlackApp
            {
                AppId = Guid.NewGuid(), TenantId = _tenant, Ingress = SlackAppIngress.Http, SlackAppId = slackAppId, ClientId = "1.2",
                ClientSecretId = secrets.AddTenant(_tenant, SlackAppHandlers.ClientSecretPurpose, "client-secret"u8),
                SigningSecretId = secrets.AddVerification(_tenant, SlackAppHandlers.SigningSecretPurpose, Encoding.UTF8.GetBytes(signing))
            };
            db.AddSlackApp(app, slackAppId, state);
            return app;
        }
        var apps = new[]
        {
            App("A0ONE", Secret, IntegrationAppState.Ready), App("A0TWO", OtherSecret, IntegrationAppState.Ready), App("A0OFF", Secret, IntegrationAppState.Disabled)
        };
        await db.SaveChangesAsync(Ct);
        (_app, _other, _disabled, _signing) = (apps[0].AppId, apps[1].AppId, apps[2].AppId, apps[0].SigningSecretId!.Value);
        _installation = Guid.NewGuid();
        db.IntegrationInstallations.Add(new()
        {
            InstallationId = _installation, TenantId = _tenant, Provider = IntegrationProvider.Slack, AppId = _app, ExternalWorkspaceId = Team,
            ExternalWorkspaceName = "Acme", BotUserId = "U0BOT", Scopes = ["chat:write"], State = IntegrationInstallationState.Active,
            InstalledAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    [Fact]
    public async Task Requests_are_verified_with_their_apps_signing_secret_and_recorded_once_per_app_before_the_acknowledgement()
    {
        await using var host = await StartAsync();
        using var http = Client(await host.ListeningAsync(TimeSpan.FromSeconds(60)), Workspace);
        await ReadyAsync(http, host);
        var slack = new SlackIngressDriver(http, Secret);
        var one = Url(_app);

        var challenge = await slack.SendEventAsync(one, SlackPayloads.UrlVerification("challenge-1"), cancellationToken: Ct);
        Assert.Equal((200, "challenge-1"), (challenge.Last.StatusCode, (string?)JsonNode.Parse(challenge.Last.Body!)!["challenge"]));
        // The signed verification is the check of the app's signing secret; a repeated one changes nothing.
        await using (var checks = new CorfedoDbContext(ProductDatabaseOptions.Create(_database.ConnectionString), new DatabaseAccessScope { Kind = DatabaseAccessKind.System }))
        {
            var check = await checks.IntegrationAppChecks.AsNoTracking().SingleAsync(Ct);
            Assert.Equal((_app, _signing, (string?)null), (check.AppId, check.CredentialId, check.FailureCode));
            Assert.Equal(200, (await slack.SendEventAsync(one, SlackPayloads.UrlVerification("challenge-2"), cancellationToken: Ct)).Last.StatusCode);
            Assert.Equal(check.SucceededAt, (await checks.IntegrationAppChecks.AsNoTracking().SingleAsync(Ct)).SucceededAt);
        }

        var message = SlackPayloads.EventCallback("A0ONE", Team, "Ev0001", SlackPayloads.MessageIm("D0ADA", "U0ADA", "hello", "1.0"));
        // Unverified requests are refused and retried by Slack; none is recorded.
        foreach (var signing in new[] { new SlackSigning(TimestampSkew: TimeSpan.FromMinutes(-6)), new SlackSigning(TimestampSkew: TimeSpan.FromMinutes(6)),
                     new SlackSigning(CorruptSignature: true), new SlackSigning(SigningSecret: OtherSecret), new SlackSigning(ApiAppId: "A0TWO") })
        {
            var refused = await slack.SendEventAsync(one, message, signing, Ct);
            Assert.Equal([401, 401, 401, 401], refused.Attempts.Select(x => x.StatusCode));
        }
        Assert.Equal(404, (await slack.SendEventAsync(Url(Guid.NewGuid()), message, cancellationToken: Ct)).Last.StatusCode);
        Assert.Equal(403, (await slack.SendEventAsync(Url(_disabled), message, cancellationToken: Ct)).Last.StatusCode);
        Assert.Equal(0, await CountAsync("SELECT count(*) AS \"Value\" FROM channels.integration_inbound_records"));

        // A recorded request wakes the processes that claim it with Corfedo Work's due signal of the inbound source, which this role sends
        // without any grant on Corfedo Work's schema.
        await using var listener = new NpgsqlConnection(_database.ConnectionString);
        await listener.OpenAsync(Ct);
        var signals = new System.Collections.Concurrent.ConcurrentQueue<string>();
        listener.Notification += (_, notification) => signals.Enqueue(notification.Payload);
        await using (var listen = new NpgsqlCommand("LISTEN \"corfedo_work:work\"", listener)) await listen.ExecuteNonQueryAsync(Ct);
        // A redelivered event is acknowledged without a second record; the same event ID of another app is that app's own event.
        var recorded = await slack.SendEventAsync(one, message, cancellationToken: Ct);
        Assert.True(recorded.Last.StatusCode == 200, host.Output);
        for (var deadline = DateTime.UtcNow.AddSeconds(10); !signals.Contains("work.due " + IntegrationInboundLeases.Name) && DateTime.UtcNow < deadline;)
            await listener.WaitAsync(TimeSpan.FromSeconds(1), Ct);
        Assert.Contains("work.due " + IntegrationInboundLeases.Name, signals);
        Assert.Equal(200, (await slack.SendEventAsync(one, message, cancellationToken: Ct)).Last.StatusCode);
        var other = new SlackIngressDriver(http, OtherSecret);
        Assert.Equal(200, (await other.SendEventAsync(Url(_other), message, new SlackSigning(ApiAppId: "A0TWO"), Ct)).Last.StatusCode);
        Assert.Equal(200, (await slack.SendInteractionAsync(one, SlackPayloads.BlockActions("A0ONE", Team, "U0ADA", "trigger-1", "D0ADA", "2.0", "1.0",
            "feedback", "helpful"), cancellationToken: Ct)).Last.StatusCode);
        // A click on a button that only opens a page is acknowledged without a record.
        Assert.Equal(200, (await slack.SendInteractionAsync(one, SlackPayloads.BlockActions("A0ONE", Team, "U0ADA", "trigger-3", "D0ADA", "2.0", "1.0",
            Corfedo.Features.Integrations.Slack.Client.SlackButton.Action, "link"), cancellationToken: Ct)).Last.StatusCode);
        Assert.Equal(200, (await slack.SendSlashCommandAsync(one, SlackPayloads.SlashCommand("A0ONE", Team, "C0GEN", "U0ADA", "/corfedo", "where is auth?",
            "trigger-2"), cancellationToken: Ct)).Last.StatusCode);
        // Callbacks without an inbox kind are acknowledged without a record.
        Assert.Equal(200, (await slack.SendEventAsync(one, new JsonObject { ["type"] = "app_rate_limited", ["api_app_id"] = "A0ONE", ["team_id"] = Team },
            cancellationToken: Ct)).Last.StatusCode);
        // The request URL keeps working on the workspace's previous host.
        using (var alias = Client(http.BaseAddress!, "acme-previous.corfedo.test"))
            Assert.Equal(200, (await new SlackIngressDriver(alias, Secret).SendEventAsync(one,
                SlackPayloads.EventCallback("A0ONE", Team, "Ev0002", SlackPayloads.MessageIm("D0ADA", "U0ADA", "again", "3.0")), cancellationToken: Ct)).Last.StatusCode);

        await using var db = new CorfedoDbContext(ProductDatabaseOptions.Create(_database.ConnectionString), new DatabaseAccessScope { Kind = DatabaseAccessKind.System });
        var records = await db.IntegrationInboundRecords.AsNoTracking().OrderBy(x => x.ReceivedAt).ToListAsync(Ct);
        Assert.Equal([(_app, IntegrationInboundKind.Event, "Ev0001"), (_other, IntegrationInboundKind.Event, "Ev0001"),
                (_app, IntegrationInboundKind.BlockActions, "trigger-1"), (_app, IntegrationInboundKind.SlashCommand, "trigger-2"),
                (_app, IntegrationInboundKind.Event, "Ev0002")],
            records.Select(x => (x.AppId, x.Kind, x.DeduplicationKey)));
        Assert.All(records, x => Assert.Equal(_tenant, x.TenantId));
        // Each kind carries the app's installation in the request's workspace; the other app has none there.
        Assert.All(records, x => Assert.Equal(x.AppId == _app ? _installation : null, x.InstallationId));
        // Direct messages are questions; interactions and commands are not.
        Assert.Equal(new IntegrationQuestionSource?[]
            {
                IntegrationQuestionSource.DirectMessage, IntegrationQuestionSource.DirectMessage, null, null, IntegrationQuestionSource.DirectMessage
            }, records.Select(x => x.Question));
        // Each record holds its request's body, due for processing; a slash command is recorded as a JSON object of its fields.
        Assert.All(records, x => Assert.NotNull(x.Payload));
        Assert.Equal(5, await CountAsync("SELECT count(*) AS \"Value\" FROM channels.integration_inbound_records WHERE \"DueAt\" IS NOT NULL"));
        Assert.Contains("where is auth?", records.Single(x => x.Kind == IntegrationInboundKind.SlashCommand).Payload, StringComparison.Ordinal);
    }

    private Uri Url(Guid app) => new($"https://{Workspace}{SlackAddresses.RequestPathPrefix}{app:N}");

    private async Task<HostProcess> StartAsync() => HostProcess.Start(["serve", "--profile", "webhooks"], new Dictionary<string, string>
    {
        ["CORFEDO_ConnectionStrings__Corfedo"] = await _database.CreateConnectionAsync(GrantSet.Webhooks), ["CORFEDO_Secrets__KeyDirectory"] = _directory,
        ["CORFEDO_Hosting__Mode"] = "MultiTenant", ["CORFEDO_Hosting__BaseDomain"] = "corfedo.test", ["CORFEDO_Hosting__FinderOrigin"] = "https://app.corfedo.test/",
        ["CORFEDO_Hosting__TrustedProxies__0"] = "127.0.0.1", ["CORFEDO_Hosting__TrustedProxies__1"] = "::1"
    });

    private async Task<long> CountAsync(string sql)
    {
        await using var db = new CorfedoDbContext(ProductDatabaseOptions.Create(_database.ConnectionString), new DatabaseAccessScope { Kind = DatabaseAccessKind.System });
        return await db.Database.SqlQueryRaw<long>(sql).SingleAsync(Ct);
    }

    private static async Task ReadyAsync(HttpClient http, HostProcess host)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        HttpResponseMessage ready;
        // A readiness probe reaches the process directly: the health endpoints do not answer a request the trusted proxy forwards.
        using var direct = new HttpClient { BaseAddress = http.BaseAddress };
        do { ready = await direct.GetAsync("/health/ready", Ct); if (ready.IsSuccessStatusCode) break; await Task.Delay(250, Ct); } while (DateTime.UtcNow < deadline);
        Assert.True(ready.IsSuccessStatusCode, host.Output);
    }

    // Requests go to the host process on loopback as a trusted proxy forwards them: the public host and the HTTPS scheme.
    private static HttpClient Client(Uri address, string host) =>
        new(new Proxy(address, host) { InnerHandler = new HttpClientHandler { AllowAutoRedirect = false } }) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(15) };

    private sealed class Proxy(Uri address, string host) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri = new Uri(address, request.RequestUri!.PathAndQuery);
            request.Headers.Host = host;
            request.Headers.Add("X-Forwarded-Proto", "https");
            return base.SendAsync(request, cancellationToken);
        }
    }
}
