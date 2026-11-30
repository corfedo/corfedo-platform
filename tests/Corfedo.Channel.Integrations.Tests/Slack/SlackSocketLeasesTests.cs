using Corfedo.Data.Execution;
using Corfedo.Data.Context;
using System.Security.Cryptography;
using Corfedo.Channel.Integrations.Slack.SocketMode;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Channel.Integrations.Inbound.Inbox;
using Corfedo.Contracts.Integrations;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Integrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Corfedo.Work;
using IntegrationInboundKind = Corfedo.Contracts.Integrations.IntegrationInboundKind;

namespace Corfedo.Channel.Integrations.Tests.Slack;

[Trait("Category", "Integration")]
public sealed class SlackSocketLeasesTests
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Slots_are_claimed_below_the_count_renewed_by_their_owner_and_taken_over_only_after_expiry()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var encryption = Encryption();
        var app = await IntegrationTestData.SocketAppAsync(fixture, encryption, "A0SOCK", "xapp-one");
        await using var leases = new CorfedoDbContext(ProductDatabaseOptions.Create(fixture.Database.ConnectionString), new DatabaseAccessScope { Kind = DatabaseAccessKind.System });
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();

        var zero = await SlackSocketLeases.ClaimAsync(leases, app.AppId, 2, first, Lease, Ct);
        var one = await SlackSocketLeases.ClaimAsync(leases, app.AppId, 2, second, Lease, Ct);
        Assert.Equal((0, 1L, 1, 1L), (zero!.Slot, zero.Generation, one!.Slot, one.Generation));
        Assert.Null(await SlackSocketLeases.ClaimAsync(leases, app.AppId, 2, first, Lease, Ct));
        Assert.True(await SlackSocketLeases.RenewAsync(leases, zero, first, Lease, Ct));
        Assert.False(await SlackSocketLeases.RenewAsync(leases, zero, second, Lease, Ct));

        // An expired lease is taken over at the next generation; its former owner can neither renew nor release it.
        await ExpireAsync(fixture, app.AppId, 0);
        Assert.False(await SlackSocketLeases.RenewAsync(leases, zero, first, Lease, Ct));
        var taken = await SlackSocketLeases.ClaimAsync(leases, app.AppId, 2, second, Lease, Ct);
        Assert.Equal((0, 2L), (taken!.Slot, taken.Generation));
        await SlackSocketLeases.ReleaseAsync(leases, zero, first, Ct);
        await SlackSocketLeases.ReleaseAsync(leases, one, second, Ct);
        Assert.Equal([(0, second, 2L)], await HeldAsync(fixture, app.AppId));
        Assert.Equal((1, 1L), (await SlackSocketLeases.ClaimAsync(leases, app.AppId, 2, first, Lease, Ct) is { } again ? (again.Slot, again.Generation) : default));
    }

    [Fact]
    public async Task A_request_is_recorded_only_while_the_lease_is_held_and_the_app_is_ready_with_the_connections_token()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway);
        await host.StartAsync(Ct);
        using var encryption = Encryption();
        var app = await IntegrationTestData.SocketAppAsync(fixture, encryption, "A0SOCK", "xapp-one");
        var token = app.AppTokenSecretId!.Value;
        await using var leases = new CorfedoDbContext(ProductDatabaseOptions.Create(fixture.Database.ConnectionString), new DatabaseAccessScope { Kind = DatabaseAccessKind.System });
        var owner = Guid.NewGuid();
        var lease = (await SlackSocketLeases.ClaimAsync(leases, app.AppId, 1, owner, Lease, Ct))!;

        Assert.True(await RecordAsync(host.Services, fixture, app, "Ev1", lease, owner, token));
        // Another owner's generation, another app-level token, a draft or disabled app, and an expired lease record nothing.
        await Assert.ThrowsAsync<SlackSocketLeaseLost>(() => RecordAsync(host.Services, fixture, app, "Ev2", lease, Guid.NewGuid(), token));
        await Assert.ThrowsAsync<SlackSocketLeaseLost>(() => RecordAsync(host.Services, fixture, app, "Ev2", lease, owner, Guid.NewGuid()));
        foreach (var state in new[] { IntegrationAppState.Draft, IntegrationAppState.Disabled })
        {
            await SetStateAsync(fixture, app.AppId, state);
            await Assert.ThrowsAsync<SlackSocketLeaseLost>(() => RecordAsync(host.Services, fixture, app, "Ev2", lease, owner, token));
        }
        await SetStateAsync(fixture, app.AppId, IntegrationAppState.Ready);
        await ExpireAsync(fixture, app.AppId, 0);
        await Assert.ThrowsAsync<SlackSocketLeaseLost>(() => RecordAsync(host.Services, fixture, app, "Ev2", lease, owner, token));

        await using var db = fixture.SystemDb();
        Assert.Equal(["Ev1"], await db.IntegrationInboundRecords.Select(x => x.DeduplicationKey).ToArrayAsync(Ct));
    }

    private static async Task<bool> RecordAsync(IServiceProvider services, IdentityFixture fixture, SlackApp app, string eventId, SlackSocketSlotLease lease,
        Guid owner, Guid token)
    {
        await using var scope = services.CreateAsyncScope();
        await using var db = fixture.SystemDb();
        return await IntegrationInbox.RecordAsync(db, scope.ServiceProvider.GetRequiredService<IWorkSignals>(), new InboundRequest
        {
            AppId = app.AppId, Provider = IntegrationProviderKind.Slack, Kind = IntegrationInboundKind.Event, DeduplicationKey = eventId, TenantId = app.TenantId, Payload = "{}"
        }, DateTimeOffset.UtcNow, Ct, (transaction, ct) => SlackSocketLeases.RequireAsync(transaction, lease, owner, token, ct));
    }

    private static async Task ExpireAsync(IdentityFixture fixture, Guid app, int slot)
    {
        await using var db = fixture.SystemDb();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE channels.slack_socket_leases SET \"ExpiresAt\" = clock_timestamp() - interval '1 second' WHERE \"AppId\" = {app} AND \"Slot\" = {slot}", Ct);
    }

    private static async Task SetStateAsync(IdentityFixture fixture, Guid app, IntegrationAppState state)
    {
        await using var db = fixture.SystemDb();
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE channels.integration_apps SET \"State\" = {(int)state} WHERE \"AppId\" = {app}", Ct);
    }

    private static async Task<(int, Guid, long)[]> HeldAsync(IdentityFixture fixture, Guid app)
    {
        await using var db = fixture.SystemDb();
        var leases = await db.SlackSocketLeases.AsNoTracking().Where(x => x.AppId == app).OrderBy(x => x.Slot).ToListAsync(Ct);
        return [.. leases.Select(x => (x.Slot, x.OwnerId, x.Generation))];
    }

    private static SecretEncryption Encryption() => new("test", new Dictionary<string, byte[]> { ["test"] = RandomNumberGenerator.GetBytes(32) });
}
