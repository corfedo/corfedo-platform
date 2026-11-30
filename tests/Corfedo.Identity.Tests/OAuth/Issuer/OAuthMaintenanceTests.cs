using Corfedo.Data.Entities.System;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Corfedo.Identity.OAuth.Issuer;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.EntityFrameworkCore.Models;
using Corfedo.Troupe.Testing;

namespace Corfedo.Identity.Tests.OAuth.Issuer;

[Trait("Category", "Integration")]
public sealed class OAuthMaintenanceTests : IAsyncLifetime
{
    private OAuthWorld _world = null!;
    private IssuerServer _issuer = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        _world = await OAuthWorld.CreateAsync();
        await _world.RegisterClientAsync();
        _issuer = await _world.StartIssuerAsync();
        _client = _issuer.Client();
    }

    public async ValueTask DisposeAsync() { _client.Dispose(); await _world.DisposeAsync(); }

    // The issuer's maintenance, with the maintenance settings of options and a clock shifted by offset.
    private Task<OAuthMaintenanceResult> RunAsync(TimeSpan? offset = null, OAuthTestSettings? options = null, CancellationToken cancellation = default) =>
        _world.IssuerServicesAsync(services => services.GetRequiredService<OAuthMaintenance>().RunAsync(cancellation),
            options is null ? null : ProfileHost.Values(options.Maintenance), offset is null ? null : new OffsetTime(offset.Value));

    private async Task Sql(FormattableString sql) { await using var db = _world.Identity.SystemDb(); await db.Database.ExecuteSqlInterpolatedAsync(sql); }

    private async Task<string> AuthorizationStatus(Guid id) { await using var db = _world.Identity.SystemDb(); return (await db.Set<OpenIddictEntityFrameworkCoreAuthorization<Guid>>().SingleAsync(x => x.Id == id)).Status!; }

    [Fact]
    public async Task Elapsed_connection_deadlines_revoke_through_the_framework_and_live_connections_are_untouched()
    {
        var expiring = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.Tenant);
        var idle = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.Tenant);
        var live = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.Tenant, scope: "corfedo:repositories:code:read");
        await Sql($"UPDATE oauth.client_connections SET \"AbsoluteExpiresAt\" = now() - interval '1 minute' WHERE \"ClientConnectionId\" = {expiring.Connection}");
        await Sql($"UPDATE oauth.client_connections SET \"InactivityExpiresAt\" = now() - interval '1 minute' WHERE \"ClientConnectionId\" = {idle.Connection}");
        var result = await RunAsync(cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(2, result.Expired);
        Assert.Equal("revoked", await AuthorizationStatus(expiring.Authorization));
        Assert.Equal("revoked", await AuthorizationStatus(idle.Authorization));
        // A connection without a refresh token is not expired merely for lacking one.
        Assert.Equal("valid", await AuthorizationStatus(live.Authorization));
        Assert.Equal("invalid_grant", (await OAuthClient.RefreshAsync(_client, expiring.RefreshToken)).Error);
        await using var db = _world.Identity.SystemDb();
        Assert.Equal(2, await db.AuditEvents.IgnoreQueryFilters().CountAsync(x => x.Action == "oauth.connection.revoked", cancellationToken: TestContext.Current.CancellationToken));
        Assert.True(await db.ChangeFeed.IgnoreQueryFilters().AnyAsync(x => x.Kind == ChangeKind.ClientConnection && x.Key == expiring.Connection.ToString() && x.Revision > 1, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Api_key_connections_and_authorizations_with_delivered_codes_are_not_treated_as_orphans()
    {
        using var key = new ApiKeySigningKey();
        using var proof = new DpopKey();
        var created = await ApiKeyWorld.CreateAsync(_world, "Maintenance", _world.Identity.Tenant, key);
        Assert.True((await OAuthClient.AssertionAsync(_client, created.ClientId, key.Assertion(created.ClientId), proofKey: proof)).Succeeded);
        var noRefresh = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.Tenant, scope: "corfedo:repositories:code:read");

        // An authorization whose code response was never delivered: committed, never exchanged.
        using var browser = _issuer.Client();
        await _issuer.SignInAsync(browser);
        var start = await OAuthClient.BeginAsync(browser);
        Assert.NotNull(OAuthClient.Code(await OAuthClient.SubmitAsync(browser, start)));
        Guid undelivered;
        await using (var db = _world.Identity.SystemDb())
            undelivered = (await db.ClientConnections.IgnoreQueryFilters().OrderByDescending(x => x.CreatedAt).FirstAsync(cancellationToken: TestContext.Current.CancellationToken)).AuthorizationId;

        Assert.Equal(0, (await RunAsync(cancellation: TestContext.Current.CancellationToken)).Orphaned);
        var result = await RunAsync(TimeSpan.FromMinutes(10), cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(1, result.Orphaned);
        Assert.Equal("revoked", await AuthorizationStatus(undelivered));
        Assert.Equal("valid", await AuthorizationStatus(noRefresh.Authorization));
        await using var check = _world.Identity.SystemDb();
        Assert.Equal("valid", (await check.Set<OpenIddictEntityFrameworkCoreAuthorization<Guid>>().Where(x => x.Subject != _world.Identity.Actor.ToString("D")).SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task Retention_covers_every_refresh_lifetime_and_pruning_never_shortens_replay_protection()
    {
        var options = _world.Settings();
        Assert.Throws<InvalidOperationException>(() => (options.Maintenance with { LongestIssuedRefreshLifetime = TimeSpan.FromDays(1) }).ValidateRetention(options.OAuth));
        Assert.True(options.Maintenance.PruneAge(options.OAuth.Human) > options.OAuth.Human.InactivityExpiry);
        // Previously issued longer-lived refresh tokens keep their replay protection when the configured lifetime is reduced.
        var longer = options.Maintenance with { LongestIssuedRefreshLifetime = TimeSpan.FromDays(60) };
        Assert.True(longer.PruneAge(options.OAuth.Human) > TimeSpan.FromDays(60));

        var issued = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.Tenant);
        var rotated = await OAuthClient.RefreshAsync(_client, issued.RefreshToken);
        Assert.True(rotated.Succeeded);
        var early = await RunAsync(TimeSpan.FromDays(2), cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(0, early.Pruned);
        // Within retention a redeemed refresh token's replay still revokes the family.
        Assert.Equal("invalid_grant", (await OAuthClient.RefreshAsync(_client, issued.RefreshToken)).Error);
        Assert.Equal("invalid_grant", (await OAuthClient.RefreshAsync(_client, rotated.RefreshToken!)).Error);

        var late = await RunAsync(TimeSpan.FromDays(90), cancellation: TestContext.Current.CancellationToken);
        Assert.True(late.Pruned > 0);
        await using var db = _world.Identity.SystemDb();
        Assert.Equal(0, await db.Set<OpenIddictEntityFrameworkCoreToken<Guid>>().CountAsync(x => x.Authorization!.Id == issued.Authorization, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("invalid_grant", (await OAuthClient.RefreshAsync(_client, rotated.RefreshToken!)).Error);
        Assert.True(await db.AuditEvents.IgnoreQueryFilters().AnyAsync(x => x.Action == "oauth.connection.authorized", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Assertion_cleanup_removes_only_expired_identifiers_and_a_retained_one_still_denies_replay()
    {
        using var key = new ApiKeySigningKey();
        using var proof = new DpopKey();
        var created = await ApiKeyWorld.CreateAsync(_world, "Maintenance", _world.Identity.Tenant, key);
        var fresh = key.Assertion(created.ClientId);
        Assert.True((await OAuthClient.AssertionAsync(_client, created.ClientId, fresh, proofKey: proof)).Succeeded);
        await Sql($"INSERT INTO oauth.client_assertion_uses (\"ClientId\", \"Jti\", \"ExpiresAt\") VALUES ({created.ClientId}, 'old', now() - interval '1 minute')");
        var result = await RunAsync(cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(1, result.AssertionsRemoved);
        await using var db = _world.Identity.SystemDb();
        Assert.Equal(1, await db.ClientAssertionUses.IgnoreQueryFilters().CountAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("invalid_client", (await OAuthClient.AssertionAsync(_client, created.ClientId, fresh, proofKey: proof)).Error);
    }

    [Fact]
    public async Task Runs_are_bounded_cancellable_and_safe_to_overlap()
    {
        for (var i = 0; i < 3; i++)
        {
            var issued = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.Tenant);
            await Sql($"UPDATE oauth.client_connections SET \"AbsoluteExpiresAt\" = now() - interval '1 minute' WHERE \"ClientConnectionId\" = {issued.Connection}");
        }
        var small = _world.Settings(o => o.Maintenance = o.Maintenance with { BatchSize = 2 });
        var first = await RunAsync(options: small, cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(2, first.Expired);
        var overlapping = await Task.WhenAll(RunAsync(options: small, cancellation: TestContext.Current.CancellationToken), RunAsync(options: small, cancellation: TestContext.Current.CancellationToken));
        Assert.Equal(1, overlapping.Sum(x => x.Expired));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(cancellation: cancelled.Token));
    }

    // One run at a time per installation: a run skips while another holds the maintenance lock, and two issuer replicas that expire and
    // prune the same grants at once neither fail nor leave a token of them, since the framework's pruning batches would fail on each other.
    [Fact]
    public async Task Runs_on_two_issuers_take_turns_and_expire_and_prune_the_same_grants_once()
    {
        var authorizations = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            var issued = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.Tenant);
            Assert.True((await OAuthClient.RefreshAsync(_client, issued.RefreshToken)).Succeeded);
            authorizations.Add(issued.Authorization);
        }
        await using (var holder = _world.Identity.SystemDb())
        {
            await holder.Database.OpenConnectionAsync(TestContext.Current.CancellationToken);
            await holder.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_lock(hashtextextended({OAuthMaintenance.LockKey}, 0))",
                TestContext.Current.CancellationToken);
            var held = await RunAsync(TimeSpan.FromDays(90), cancellation: TestContext.Current.CancellationToken);
            Assert.Equal((true, false, 0, 0L), (held.Skipped, held.Complete, held.Expired, held.Pruned));
            await holder.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_unlock(hashtextextended({OAuthMaintenance.LockKey}, 0))",
                TestContext.Current.CancellationToken);
        }

        var runs = await Task.WhenAll(RunAsync(TimeSpan.FromDays(90), cancellation: TestContext.Current.CancellationToken),
            RunAsync(TimeSpan.FromDays(90), cancellation: TestContext.Current.CancellationToken));
        Assert.All(runs, run => Assert.True(run.Complete != run.Skipped));
        Assert.Equal(authorizations.Count, runs.Sum(x => x.Expired));
        Assert.True(runs.Sum(x => x.Pruned) > 0);
        await using var db = _world.Identity.SystemDb();
        Assert.Equal(0, await db.Set<OpenIddictEntityFrameworkCoreToken<Guid>>().CountAsync(x => authorizations.Contains(x.Authorization!.Id),
            cancellationToken: TestContext.Current.CancellationToken));
    }
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Candidates_are_rechecked_after_refresh_or_code_exchange_completes(bool orphan)
    {
        using var browser = _issuer.Client();
        await _issuer.SignInAsync(browser);
        var start = await OAuthClient.BeginAsync(browser);
        var code = OAuthClient.Code(await OAuthClient.SubmitAsync(browser, start))!;
        TokenResult? initial = orphan ? null : await OAuthClient.ExchangeAsync(_client, code, start.Verifier);
        await using var db = _world.Identity.SystemDb();
        var connection = await db.ClientConnections.IgnoreQueryFilters().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        if (!orphan) await Sql($"UPDATE oauth.client_connections SET \"InactivityExpiresAt\" = now() + interval '1 minute' WHERE \"ClientConnectionId\" = {connection.ClientConnectionId}");
        var observer = new SelectionGate(orphan);
        var maintenance = _world.IssuerServicesAsync(services => services.GetRequiredService<OAuthMaintenance>().RunAsync(default),
            time: new OffsetTime(orphan ? TimeSpan.FromMinutes(10) : TimeSpan.FromHours(1)),
            overrides: builder => builder.TestServices(ProfileHost.Owner, services => services.AddSingleton<IOAuthMaintenanceObserver>(observer)));
        await observer.Selected.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Contains(connection.ClientConnectionId, observer.Ids);
        var delivered = orphan ? await OAuthClient.ExchangeAsync(_client, code, start.Verifier) : await OAuthClient.RefreshAsync(_client, initial!.RefreshToken!);
        Assert.True(delivered.Succeeded, delivered.Error);
        observer.Release.SetResult();
        var result = await maintenance;
        Assert.Equal(0, result.Expired + result.Orphaned);
        Assert.Equal("valid", await AuthorizationStatus(connection.AuthorizationId));
        Assert.True((await OAuthClient.RefreshAsync(_client, delivered.RefreshToken!)).Succeeded);
    }

    private sealed class SelectionGate(bool orphan) : IOAuthMaintenanceObserver
    {
        public TaskCompletionSource Selected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<Guid> Ids { get; private set; } = [];
        public async ValueTask CandidatesSelectedAsync(bool orphanPass, IReadOnlyList<Guid> connections)
        {
            if (orphanPass != orphan || connections.Count == 0) return;
            Ids = connections;
            Selected.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Database_expiry_denies_delayed_interactions_even_when_the_issuer_clock_still_accepts_the_form(bool completed)
    {
        var time = new OffsetTime(TimeSpan.Zero);
        var issuer = await _world.StartIssuerAsync(time: time);
        using var browser = issuer.Client();
        await issuer.SignInAsync(browser);
        var start = await OAuthClient.BeginAsync(browser);
        if (completed) Assert.NotNull(OAuthClient.Code(await OAuthClient.SubmitAsync(browser, start)));
        // The protected form and replay row expire in database time while the issuer clock still accepts the form.
        var expiredAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        var protector = issuer.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("Corfedo.OAuth.Interaction.v1");
        var state = JsonNode.Parse(protector.Unprotect(OAuthClient.HiddenFields(start.Html)["Interaction"]))!;
        state["ExpiresAt"] = JsonSerializer.SerializeToNode(expiredAt);
        var expiredInteraction = protector.Protect(state.ToJsonString());
        if (completed) await Sql($"UPDATE oauth.authorization_interaction_uses SET \"ExpiresAt\" = {expiredAt}");
        time.Offset = TimeSpan.FromMinutes(-2);
        var result = await RunAsync(cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(completed ? 1 : 0, result.AssertionsRemoved);
        Assert.Equal(HttpStatusCode.BadRequest, (await OAuthClient.SubmitAsync(browser, start, interaction: expiredInteraction)).StatusCode);
        await using var db = _world.Identity.SystemDb();
        Assert.Equal(completed ? 1 : 0, await db.ClientConnections.IgnoreQueryFilters().CountAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, await db.AuthorizationInteractionUses.IgnoreQueryFilters().CountAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

}
