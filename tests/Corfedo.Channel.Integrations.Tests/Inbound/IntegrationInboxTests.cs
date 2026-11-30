using System.Collections.Concurrent;
using Corfedo.Channel.Integrations.Inbound.Inbox;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Integrations;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using IntegrationInboundKind = Corfedo.Contracts.Integrations.IntegrationInboundKind;
using IntegrationQuestionSource = Corfedo.Contracts.Integrations.IntegrationQuestionSource;

namespace Corfedo.Channel.Integrations.Tests.Inbound;

[Trait("Category", "Integration")]
public sealed class IntegrationInboxTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_request_is_recorded_due_with_its_installation_and_body_once_per_app_kind_and_key_also_when_delivered_concurrently()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway);
        await host.StartAsync(Ct);
        var signals = new DueSignals();
        using var subscription = host.Services.GetRequiredService<IWorkSignals>().Subscribe(WorkTopics.Due, signals);
        var installation = await IntegrationTestData.InstallAsync(fixture);
        var request = new InboundRequest
        {
            AppId = installation.AppId, Provider = IntegrationProviderKind.Slack, Kind = IntegrationInboundKind.Event, DeduplicationKey = "Ev0ADA", TenantId = fixture.Tenant,
            ExternalWorkspaceId = installation.ExternalWorkspaceId, Payload = """{"event_id":"Ev0ADA"}"""
        };

        Assert.True(await RecordAsync(host.Services, fixture, request));
        Assert.False(await RecordAsync(host.Services, fixture, request with { Payload = """{"event_id":"Ev0ADA","retry":1}""" }));
        // The key is unique per kind and per app. A request from a workspace without an installation of the app is recorded without one, and
        // without a tenant unless its app has one; an installation of another tenant than the app's is not the request's.
        Assert.True(await RecordAsync(host.Services, fixture, request with { Kind = IntegrationInboundKind.BlockActions }));
        Assert.True(await RecordAsync(host.Services, fixture, request with { AppId = Guid.NewGuid(), TenantId = null }));
        Assert.True(await RecordAsync(host.Services, fixture, request with { Kind = IntegrationInboundKind.SlashCommand, ExternalWorkspaceId = "T0OTHER" }));
        Assert.True(await RecordAsync(host.Services, fixture, request with { DeduplicationKey = "Ev0FOREIGN", TenantId = Guid.NewGuid() }));
        // An app without a tenant takes the installation's. A request's question is recorded with it.
        Assert.True(await RecordAsync(host.Services, fixture, request with
            { DeduplicationKey = "Ev0SHARED", TenantId = null, Question = IntegrationQuestionSource.ChannelMention }));

        // Concurrent deliveries of one request: one records, the others wait for its commit and record nothing.
        var concurrent = request with { DeduplicationKey = "Ev0EVE", Question = IntegrationQuestionSource.DirectMessage };
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => RecordAsync(host.Services, fixture, concurrent)));
        Assert.Single(outcomes, recorded => recorded);

        await using var db = fixture.SystemDb();
        var records = await db.IntegrationInboundRecords.AsNoTracking().OrderBy(x => x.ReceivedAt).ToListAsync(Ct);
        Assert.Equal(7, records.Count);
        var resolved = records.ToDictionary(x => (x.Kind.ToString(), x.DeduplicationKey, x.AppId), x => (x.TenantId, x.InstallationId));
        var own = (fixture.Tenant, (Guid?)installation.InstallationId);
        Assert.Equal(own, resolved[(nameof(IntegrationInboundKind.Event), "Ev0ADA", installation.AppId)]);
        Assert.Equal(own, resolved[(nameof(IntegrationInboundKind.BlockActions), "Ev0ADA", installation.AppId)]);
        Assert.Equal(own, resolved[(nameof(IntegrationInboundKind.Event), "Ev0EVE", installation.AppId)]);
        Assert.Equal(own, resolved[(nameof(IntegrationInboundKind.Event), "Ev0SHARED", installation.AppId)]);
        Assert.Equal(((Guid?)fixture.Tenant, (Guid?)null), resolved[(nameof(IntegrationInboundKind.SlashCommand), "Ev0ADA", installation.AppId)]);
        Assert.Null(resolved[(nameof(IntegrationInboundKind.Event), "Ev0FOREIGN", installation.AppId)].InstallationId);
        Assert.Equal(((Guid?)null, (Guid?)null), resolved.Single(x => x.Key.AppId != installation.AppId).Value);
        Assert.Equal([("Ev0EVE", Data.Entities.Integrations.IntegrationQuestionSource.DirectMessage), ("Ev0SHARED", Data.Entities.Integrations.IntegrationQuestionSource.ChannelMention)],
            records.Where(x => x.Question is not null).OrderBy(x => x.DeduplicationKey).Select(x => (x.DeduplicationKey, x.Question!.Value)));
        // Each record holds the first delivery's body and is due for processing on the inbound lease source, whose processes its commit woke.
        Assert.All(records, record => Assert.Equal("""{"event_id":"Ev0ADA"}""", record.Payload));
        var leases = await host.Services.GetRequiredService<LeaseOperations>().ReadManyAsync(IntegrationInboundLeases.Source, records.Select(x => x.InboundId), Ct);
        Assert.All(records, record => Assert.True(leases[record.InboundId] is { DueAt: not null, ExpiresAt: null }));
        await Corfedo.Testing.Processes.Eventual.UntilAsync(() => Task.FromResult(signals.Keys.Contains(IntegrationInboundLeases.Name)),
            "the inbound source's due signal", TimeSpan.FromSeconds(10));
    }

    // A Teams activity is keyed by its conversation and activity IDs, which together exceed Slack's identifiers.
    [Fact]
    public async Task A_teams_activity_is_recorded_with_its_provider_and_installation_under_a_long_key()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway);
        await host.StartAsync(Ct);
        var installation = await IntegrationTestData.TeamsInstallAsync(fixture);
        var key = "a:" + new string('x', 129) + ":" + "f:" + new string('1', 36);
        var request = new InboundRequest
        {
            AppId = installation.AppId, Provider = IntegrationProviderKind.Teams, Kind = IntegrationInboundKind.Activity, DeduplicationKey = key,
            TenantId = fixture.Tenant, ExternalWorkspaceId = installation.ExternalWorkspaceId, Question = IntegrationQuestionSource.DirectMessage, Payload = "{}"
        };

        Assert.True(await RecordAsync(host.Services, fixture, request));
        Assert.False(await RecordAsync(host.Services, fixture, request));
        await Assert.ThrowsAsync<ArgumentException>(() => RecordAsync(host.Services, fixture, request with { DeduplicationKey = new string('k', 257) }));

        await using var db = fixture.SystemDb();
        var record = await db.IntegrationInboundRecords.AsNoTracking().SingleAsync(Ct);
        Assert.Equal((IntegrationProvider.Teams, Data.Entities.Integrations.IntegrationInboundKind.Activity, key, (Guid?)installation.InstallationId),
            (record.Provider, record.Kind, record.DeduplicationKey, record.InstallationId));
    }

    private sealed class DueSignals : ISignalSubscriber
    {
        public ConcurrentBag<string> Keys { get; } = [];
        public void Received(string key) => Keys.Add(key);
        public void Resync() { }
    }

    private static async Task<bool> RecordAsync(IServiceProvider services, IdentityFixture fixture, InboundRequest request)
    {
        await using var scope = services.CreateAsyncScope();
        await using var db = fixture.SystemDb();
        return await IntegrationInbox.RecordAsync(db, scope.ServiceProvider.GetRequiredService<IWorkSignals>(), request, DateTimeOffset.UtcNow, Ct);
    }
}
