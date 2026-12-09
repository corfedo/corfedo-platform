using Corfedo.Data.Context;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Audit;
using Corfedo.Identity.ClientConnections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore.Models;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Corfedo.Identity.Tests.OAuth.Issuer;

[Trait("Category", "Integration")]
public sealed class AuthorizationLockTests : IAsyncLifetime
{
    private OAuthWorld _world = null!;
    private TestObserver _observer = null!;
    private IssuerServer _issuer = null!;
    private HttpClient _client = null!;
    private readonly ApiKeySigningKey _key = new();
    private readonly DpopKey _proof = new();

    public async ValueTask InitializeAsync()
    {
        _world = await OAuthWorld.CreateAsync();
        await _world.RegisterClientAsync();
        _observer = new TestObserver();
        _issuer = await _world.StartIssuerAsync(_observer);
        _client = _issuer.Client();
    }

    public async ValueTask DisposeAsync() { _client.Dispose(); _key.Dispose(); _proof.Dispose(); await _world.DisposeAsync(); }

    private Task<bool> RevokeAsync(Guid connection) => _world.RevokeConnectionAsync(connection);

    private async Task<int> ValidCredentialsAsync(Guid authorization)
    {
        await using var db = _world.Identity.SystemDb();
        return await db.Set<OpenIddictEntityFrameworkCoreToken<Guid>>().CountAsync(x => x.Authorization!.Id == authorization && x.Status == Statuses.Valid);
    }

    [Fact]
    public async Task Refresh_that_won_the_lock_commits_first_and_the_revocation_then_revokes_its_replacement()
    {
        var issued = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.Tenant);
        _observer.AfterLock = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _observer.ReleaseLock = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = OAuthClient.RefreshAsync(_client, issued.RefreshToken);
        await _observer.AfterLock.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var revoke = RevokeAsync(issued.Connection);
        await _world.WaitForBlockedTransactionAsync();
        Assert.False(revoke.IsCompleted, "Revocation must wait for the authorization lock.");
        _observer.AfterLock = null;
        _observer.ReleaseLock.SetResult();
        var result = await refresh;
        await revoke;
        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(0, await ValidCredentialsAsync(issued.Authorization));
        Assert.Equal("invalid_grant", (await OAuthClient.RefreshAsync(_client, result.RefreshToken!)).Error);
    }

    [Fact]
    public async Task Two_concurrent_presentations_of_a_used_refresh_token_record_one_replay_revocation()
    {
        var issued = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.Tenant);
        Assert.True((await OAuthClient.RefreshAsync(_client, issued.RefreshToken)).Succeeded);
        var ct = TestContext.Current.CancellationToken;
        await using var db = _world.Identity.SystemDb();
        var connection = db.ClientConnections.IgnoreQueryFilters().AsNoTracking().Where(x => x.ClientConnectionId == issued.Connection);
        var before = await connection.Select(x => x.Revision).SingleAsync(ct);
        var other = await _world.StartIssuerAsync();
        using var otherClient = other.Client();
        _observer.AfterLock = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _observer.ReleaseLock = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = OAuthClient.RefreshAsync(_client, issued.RefreshToken);
        await _observer.AfterLock.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        var second = OAuthClient.RefreshAsync(otherClient, issued.RefreshToken);
        await _world.WaitForBlockedTransactionAsync();
        Assert.False(second.IsCompleted, "The second presentation must wait for the first one's locks.");
        _observer.AfterLock = null;
        _observer.ReleaseLock.SetResult();
        Assert.Equal(["invalid_grant", "invalid_grant"], (await Task.WhenAll(first, second)).Select(x => x.Error));
        // The first presentation revoked the family; the second found the authorization revoked under the lock and changed nothing.
        Assert.Equal(Statuses.Revoked, (await db.Set<OpenIddictEntityFrameworkCoreAuthorization<Guid>>().AsNoTracking()
            .SingleAsync(x => x.Id == issued.Authorization, ct)).Status);
        Assert.Equal(before + 1, await connection.Select(x => x.Revision).SingleAsync(ct));
        Assert.Equal([before + 1], await db.ChangeFeed.IgnoreQueryFilters().Where(x => x.Kind == ChangeKind.ClientConnection
            && x.Key == issued.Connection.ToString() && x.Revision > before).Select(x => x.Revision).ToListAsync(ct));
        Assert.Equal(1, await db.AuditEvents.IgnoreQueryFilters().CountAsync(x => x.Action == "oauth.connection.replay_revoked"
            && x.SubjectKey == issued.Connection.ToString(), ct));
    }

    [Fact]
    public async Task Revocation_that_won_the_lock_denies_a_code_exchange_that_had_already_resolved_the_code_before_locking()
    {
        var browser = _issuer.Client();
        await _issuer.SignInAsync(browser);
        var start = await OAuthClient.BeginAsync(browser);
        var code = OAuthClient.Code(await OAuthClient.SubmitAsync(browser, start))!;
        await using var db = _world.Identity.SystemDb();
        var connection = (await db.ClientConnections.IgnoreQueryFilters().SingleAsync(cancellationToken: TestContext.Current.CancellationToken));
        _observer.BeforeLock = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _observer.ReleaseBeforeLock = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var exchange = OAuthClient.ExchangeAsync(_client, code, start.Verifier);
        await _observer.BeforeLock.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await RevokeAsync(connection.ClientConnectionId);
        _observer.BeforeLock = null;
        _observer.ReleaseBeforeLock.SetResult();
        var result = await exchange;
        Assert.Equal("invalid_grant", result.Error);
        Assert.Equal(0, await ValidCredentialsAsync(connection.AuthorizationId));
    }

    /// <summary>Deletes the client's registration row while its authorizations and tokens remain.</summary>
    private async Task RemoveClientAsync()
    {
        await using var db = _world.Identity.SystemDb();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE oauth.tokens SET "ApplicationId" = NULL WHERE "ApplicationId" = (SELECT "Id" FROM oauth.applications WHERE "ClientId" = {OAuthWorld.DefaultClientId});
            UPDATE oauth.authorizations SET "ApplicationId" = NULL WHERE "ApplicationId" = (SELECT "Id" FROM oauth.applications WHERE "ClientId" = {OAuthWorld.DefaultClientId});
            DELETE FROM oauth.applications WHERE "ClientId" = {OAuthWorld.DefaultClientId};
            """, TestContext.Current.CancellationToken);
    }

    private async Task<TokenResult> RemoveClientBeforeLockAsync(Func<Task<TokenResult>> request)
    {
        _observer.BeforeLock = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _observer.ReleaseBeforeLock = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = request();
        await _observer.BeforeLock.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await RemoveClientAsync();
        _observer.BeforeLock = null;
        _observer.ReleaseBeforeLock.SetResult();
        return await pending;
    }

    private async Task<List<(string? Type, string? Status)>> TokensAsync(Guid authorization)
    {
        await using var db = _world.Identity.SystemDb();
        return (await db.Set<OpenIddictEntityFrameworkCoreToken<Guid>>().Where(x => x.Authorization!.Id == authorization)
            .OrderBy(x => x.Id).Select(x => new { x.Type, x.Status }).ToListAsync(TestContext.Current.CancellationToken))
            .Select(x => (x.Type, x.Status)).ToList();
    }

    [Fact]
    public async Task Code_exchange_for_a_client_removed_before_the_lock_is_invalid_client_and_leaves_the_code_unredeemed()
    {
        var browser = _issuer.Client();
        await _issuer.SignInAsync(browser);
        var start = await OAuthClient.BeginAsync(browser);
        var code = OAuthClient.Code(await OAuthClient.SubmitAsync(browser, start))!;
        await using var db = _world.Identity.SystemDb();
        var authorization = (await db.ClientConnections.IgnoreQueryFilters().SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).AuthorizationId;
        var before = await TokensAsync(authorization);
        Assert.Equal([(TokenTypeIdentifiers.Private.AuthorizationCode, Statuses.Valid)], before);
        var result = await RemoveClientBeforeLockAsync(() => OAuthClient.ExchangeAsync(_client, code, start.Verifier));
        Assert.Equal("invalid_client", result.Error);
        Assert.Null(result.AccessToken);
        Assert.Equal(before, await TokensAsync(authorization));
    }

    [Fact]
    public async Task Refresh_for_a_client_removed_before_the_lock_is_invalid_client_and_leaves_the_refresh_token_unredeemed()
    {
        var issued = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.Tenant);
        var before = await TokensAsync(issued.Authorization);
        var result = await RemoveClientBeforeLockAsync(() => OAuthClient.RefreshAsync(_client, issued.RefreshToken));
        Assert.Equal("invalid_client", result.Error);
        Assert.Null(result.AccessToken);
        Assert.Null(result.RefreshToken);
        Assert.Equal(before, await TokensAsync(issued.Authorization));
        Assert.Contains((TokenTypeIdentifiers.RefreshToken, Statuses.Valid), before);
    }

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task Overlapping_api_key_issuance_and_revocation_respect_both_lock_orders(bool issuanceFirst)
    {
        var created = await ApiKeyWorld.CreateAsync(_world, "Race", _world.Identity.Tenant, _key);
        var otherIssuer = await _world.StartIssuerAsync(_observer);
        using var otherClient = otherIssuer.Client();
        await using var db = _world.Identity.SystemDb();
        var connection = await db.ClientConnections.IgnoreQueryFilters().SingleAsync(x => x.ClientId == created.ClientId, cancellationToken: TestContext.Current.CancellationToken);
        TokenResult result;
        if (issuanceFirst)
        {
            _observer.AfterLock = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _observer.ReleaseLock = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var issuance = OAuthClient.AssertionAsync(_client, created.ClientId, _key.Assertion(created.ClientId), proofKey: _proof);
            await _observer.AfterLock.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            var revoke = RevokeAsync(connection.ClientConnectionId);
            await _world.WaitForBlockedTransactionAsync();
            Assert.False(revoke.IsCompleted);
            _observer.AfterLock = null;
            _observer.ReleaseLock.SetResult();
            result = await issuance;
            Assert.True(result.Succeeded, result.Error);
            await revoke;
        }
        else
        {
            var locked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var revoke = _world.OperatorServicesAsync(async services =>
            {
                var context = services.GetRequiredService<CorfedoDbContext>();
                var revocation = services.GetRequiredService<ClientConnectionRevocation>();
                await using var transaction = await context.Database.BeginTransactionAsync();
                var parent = await revocation.LockAsync(connection.ClientConnectionId, default);
                await revocation.RevokeLockedAsync(parent!, _world.Operator("oauth-connection revoke"), ConnectionRevocationCause.Requested, default);
                locked.SetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await context.SaveChangesAsync();
                await transaction.CommitAsync();
                return true;
            });
            await locked.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            _observer.BeforeLock = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _observer.ReleaseBeforeLock = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var issuance = OAuthClient.AssertionAsync(otherClient, created.ClientId, _key.Assertion(created.ClientId), proofKey: _proof);
            await _observer.BeforeLock.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            _observer.BeforeLock = null;
            _observer.ReleaseBeforeLock.SetResult();
            await _world.WaitForBlockedTransactionAsync();
            Assert.False(issuance.IsCompleted);
            release.SetResult();
            await revoke;
            result = await issuance;
            Assert.False(result.Succeeded);
        }
        Assert.Equal(0, await ValidCredentialsAsync(connection.AuthorizationId));
        if (result.AccessToken is { } access)
        {
            var api = await _world.StartApiAsync();
            using var reader = _proof.Client(api, access);
            var response = await reader.GetAsync("/api/v1/connection", TestContext.Current.CancellationToken);
            Assert.True(response.StatusCode == System.Net.HttpStatusCode.Unauthorized, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }
        Assert.NotNull((await OAuthClient.AssertionAsync(otherClient, created.ClientId, _key.Assertion(created.ClientId), proofKey: _proof)).Error);
    }
}
