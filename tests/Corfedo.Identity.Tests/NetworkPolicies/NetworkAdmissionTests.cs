using System.Net;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Identity.ApiKeys;
using Corfedo.Identity.ClientConnections;
using Corfedo.Identity.NetworkPolicies;
using Corfedo.Identity.Sessions;
using Corfedo.Runtime.Audit;
using Corfedo.Testing.Processes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Identity.Tests.NetworkPolicies;

/// <summary>
/// Workspace and API key network allowlists at the token endpoint, API admission and browser sessions. Test servers listen on loopback, so
/// a list with <c>127.0.0.1</c> and <c>::1</c> allows the test client and <c>10.0.0.0/8</c> refuses it.
/// </summary>
[Trait("Category", "Integration")]
public sealed class NetworkAdmissionTests : IAsyncLifetime
{
    private static readonly string[] Loopback = ["127.0.0.1", "::1"];
    private static readonly string[] Private = ["10.0.0.0/8"];
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private OAuthWorld _world = null!;
    private IssuerServer _issuer = null!;
    private HttpClient _client = null!;
    private readonly ApiKeySigningKey _key = new();
    private readonly DpopKey _proof = new();

    public async ValueTask InitializeAsync()
    {
        _world = await OAuthWorld.CreateAsync();
        _issuer = await _world.StartIssuerAsync();
        _client = _issuer.Client();
    }

    public async ValueTask DisposeAsync() { _client.Dispose(); _key.Dispose(); _proof.Dispose(); await _world.DisposeAsync(); }

    private Task<TokenResult> IssueAsync(ApiKeyCreated key) =>
        OAuthClient.AssertionAsync(_client, key.ClientId, _key.Assertion(key.ClientId), proofKey: _proof);

    // Replaces the workspace list as the policy operation does, without its self-exclusion check.
    private async Task SetWorkspaceAsync(IReadOnlyList<string>? networks)
    {
        long revision;
        await using (var current = _world.Identity.SystemDb())
            revision = await current.NetworkPolicies.IgnoreQueryFilters().Where(x => x.TenantId == _world.Identity.Tenant).Select(x => x.Revision).SingleOrDefaultAsync(Ct);
        await _world.OperatorServicesAsync(async services =>
        {
            var db = services.GetRequiredService<CorfedoDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(Ct);
            var access = await db.TenantAccessStates.FromSqlInterpolated($"SELECT * FROM identity.tenant_access WHERE \"TenantId\" = {_world.Identity.Tenant} FOR UPDATE")
                .IgnoreQueryFilters([CorfedoQueryFilters.TenantIsolation]).SingleAsync(Ct);
            await NetworkPolicyMutation.SetAsync(db, access, networks is null ? null : NetworkAllowlists.Parse(networks, NetworkAllowlists.MaximumWorkspaceEntries),
                revision, services.GetRequiredService<AuditLog>(), _world.Operator("test"), Ct);
            await db.SaveChangesAsync(Ct);
            await transaction.CommitAsync(Ct);
            return true;
        });
    }

    private Task<SetApiKeyNetworksResponse> SetKeyAsync(ApiKeyCreated key, IReadOnlyList<string>? networks) => _world.OperatorServicesAsync(async services =>
    {
        var db = services.GetRequiredService<CorfedoDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        var revision = await db.ClientConnectionsInScope().Where(x => x.ClientConnectionId == key.ClientConnectionId).Select(x => x.Revision).SingleAsync(Ct);
        var result = await ApiKeyProvisioning.SetNetworksAsync(db, services.GetRequiredService<ClientConnectionRevocation>(), key.ClientConnectionId, networks,
            revision, services.GetRequiredService<AuditLog>(), _world.Operator("test"), DateTimeOffset.UtcNow, Ct);
        await db.SaveChangesAsync(Ct);
        await transaction.CommitAsync(Ct);
        return result;
    });

    private static async Task AssertNetworkNotAllowedAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("\"network_not_allowed\"", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Api_key_lists_apply_at_the_token_endpoint_and_to_existing_tokens()
    {
        var allowed = await ApiKeyWorld.CreateAsync(_world, "Loopback", _world.Identity.Tenant, _key, networks: Loopback);
        var refused = await ApiKeyWorld.CreateAsync(_world, "Private", _world.Identity.Tenant, _key, networks: Private);
        Assert.Equal(["127.0.0.1/32", "::1/128"], allowed.Networks);
        Assert.Equal("unauthorized_client", (await IssueAsync(refused)).Error);
        var issued = await IssueAsync(allowed);
        Assert.True(issued.Succeeded, issued.Error);

        var api = await _world.StartApiAsync();
        using var reader = _proof.Client(api, issued.AccessToken!);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/v1/connection", Ct)).StatusCode);
        var changed = await SetKeyAsync(allowed, Private);
        Assert.Equal(["10.0.0.0/8"], changed.Networks);
        await api.WaitForFeedAsync();
        using (var response = await reader.GetAsync("/api/v1/connection", Ct)) await AssertNetworkNotAllowedAsync(response);
        Assert.Equal("unauthorized_client", (await IssueAsync(allowed)).Error);

        // Removing the key's list restores access; the change is audited each time.
        await SetKeyAsync(allowed, null);
        await api.WaitForFeedAsync();
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/v1/connection", Ct)).StatusCode);
        await using var db = _world.Identity.SystemDb();
        Assert.Equal(2, await db.AuditEvents.IgnoreQueryFilters().CountAsync(x => x.Action == AuditActions.ApiKeyNetworksChanged.Name, Ct));
    }

    [Fact]
    public async Task The_workspace_and_key_lists_intersect()
    {
        var unrestricted = await ApiKeyWorld.CreateAsync(_world, "Unrestricted", _world.Identity.Tenant, _key);
        var loopback = await ApiKeyWorld.CreateAsync(_world, "Loopback", _world.Identity.Tenant, _key, networks: Loopback);
        var disjoint = await ApiKeyWorld.CreateAsync(_world, "Private", _world.Identity.Tenant, _key, networks: Private);
        var issued = await IssueAsync(unrestricted);
        Assert.True(issued.Succeeded, issued.Error);
        var api = await _world.StartApiAsync();
        using var reader = _proof.Client(api, issued.AccessToken!);

        await SetWorkspaceAsync(Loopback);
        await api.WaitForFeedAsync();
        Assert.True((await IssueAsync(unrestricted)).Succeeded);
        Assert.True((await IssueAsync(loopback)).Succeeded);
        Assert.Equal("unauthorized_client", (await IssueAsync(disjoint)).Error);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/v1/connection", Ct)).StatusCode);

        // A workspace list refuses every key, however wide its own list.
        await SetWorkspaceAsync(Private);
        await api.WaitForFeedAsync();
        Assert.Equal("unauthorized_client", (await IssueAsync(unrestricted)).Error);
        Assert.Equal("unauthorized_client", (await IssueAsync(loopback)).Error);
        using (var response = await reader.GetAsync("/api/v1/connection", Ct)) await AssertNetworkNotAllowedAsync(response);

        await SetWorkspaceAsync(null);
        await api.WaitForFeedAsync();
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/v1/connection", Ct)).StatusCode);
    }

    [Fact]
    public async Task Interactive_refresh_and_tokens_follow_the_workspace_list()
    {
        await _world.RegisterClientAsync();
        var connection = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.Tenant);
        var api = await _world.StartApiAsync();
        using var reader = api.Client();
        reader.DefaultRequestHeaders.Authorization = new("Bearer", connection.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/v1/connection", Ct)).StatusCode);

        await SetWorkspaceAsync(Private);
        await api.WaitForFeedAsync();
        Assert.Equal("invalid_grant", (await OAuthClient.RefreshAsync(_client, connection.RefreshToken)).Error);
        using (var response = await reader.GetAsync("/api/v1/connection", Ct)) await AssertNetworkNotAllowedAsync(response);

        await SetWorkspaceAsync(Loopback);
        var refreshed = await OAuthClient.RefreshAsync(_client, connection.RefreshToken);
        Assert.True(refreshed.Succeeded, refreshed.Error);
    }

    [Fact]
    public async Task Browser_sessions_and_sign_in_completion_answer_network_not_allowed()
    {
        using var browser = _issuer.Client();
        var session = await _issuer.SignInAsync(browser);
        await using (var db = _world.Identity.SystemDb())
        {
            var reference = await db.AuthenticationSessions.IgnoreQueryFilters().Where(x => x.SessionId == session)
                .Select(x => new SessionReference { SessionId = x.SessionId, ActorId = x.ActorId, ConnectionId = x.ConnectionId }).SingleAsync(Ct);
            var sessions = _issuer.Services.GetRequiredService<AuthenticationSessions>();
            await SetWorkspaceAsync(Private);
            await Eventual.UntilAsync(async () =>
            {
                try { await sessions.RequireTenantSessionAsync(reference, _world.Identity.Tenant, IPAddress.Loopback, Ct); return false; }
                catch (OperationFailure failure) when (failure.Code == FailureCode.NetworkNotAllowed) { return true; }
            }, "the workspace list at the issuer");
            Assert.NotNull(await sessions.RequireTenantSessionAsync(reference, _world.Identity.Tenant, IPAddress.Parse("::ffff:10.1.2.3"), Ct));
            Assert.Equal(FailureCode.NetworkNotAllowed, (await Assert.ThrowsAsync<OperationFailure>(() =>
                sessions.RequireTenantSessionAsync(reference, _world.Identity.Tenant, null, Ct))).Code);
        }

        // A new sign-in from outside the list does not create an admitted session and names the reason.
        using var other = _issuer.Client();
        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => _issuer.SignInAsync(other));
        Assert.Contains(SignInFailure.NetworkNotAllowed, failed.Message);
    }

    [Fact]
    public async Task A_trusted_proxy_supplies_the_address_and_only_its_own_hop_counts()
    {
        var key = await ApiKeyWorld.CreateAsync(_world, "Proxied", _world.Identity.Tenant, _key);
        var issued = await IssueAsync(key);
        Assert.True(issued.Succeeded, issued.Error);
        await SetWorkspaceAsync(Private);
        // The fixture trusts loopback as a proxy, one hop deep.
        var api = await _world.StartApiAsync();
        await api.WaitForFeedAsync();

        using var viaProxy = _proof.Client(api, issued.AccessToken!);
        viaProxy.DefaultRequestHeaders.Add("X-Forwarded-For", "10.1.2.3");
        Assert.Equal(HttpStatusCode.OK, (await viaProxy.GetAsync("/api/v1/connection", Ct)).StatusCode);
        using var direct = _proof.Client(api, issued.AccessToken!);
        using (var response = await direct.GetAsync("/api/v1/connection", Ct)) await AssertNetworkNotAllowedAsync(response);
        // A client that prepends an allowed address is seen as the address the proxy appended.
        using var spoofed = _proof.Client(api, issued.AccessToken!);
        spoofed.DefaultRequestHeaders.Add("X-Forwarded-For", "10.1.2.3, 192.0.2.50");
        using (var response = await spoofed.GetAsync("/api/v1/connection", Ct)) await AssertNetworkNotAllowedAsync(response);
    }
}
