using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Identity.ApiKeys;
using Corfedo.Identity.ClientConnections;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Corfedo.Identity.Tests.OAuth.Issuer;

/// <summary>
/// A member restriction against a concurrent issuance (token exchange, interactive authorization, API-key creation), in both lock orders: an issuance that holds the member locks first commits and is
/// then revoked by the restriction; one that waits behind the restriction is refused. No usable credential survives either way.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RestrictionIssuanceTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private OAuthWorld _world = null!;
    private TestObserver _observer = null!;
    private IssuerServer _issuer = null!;
    private HttpClient _client = null!;
    private readonly ApiKeySigningKey _key = new();

    public async ValueTask InitializeAsync()
    {
        _world = await OAuthWorld.CreateAsync();
        await _world.RegisterClientAsync();
        _observer = new TestObserver();
        _issuer = await _world.StartIssuerAsync(_observer);
        _client = _issuer.Client();
    }

    public async ValueTask DisposeAsync() { _client.Dispose(); _key.Dispose(); await _world.DisposeAsync(); }

    [Theory]
    [InlineData("code", true)] [InlineData("code", false)]
    [InlineData("refresh", true)] [InlineData("refresh", false)]
    public async Task A_suspension_and_a_token_exchange_never_leave_a_usable_grant(string grant, bool exchangeFirst)
    {
        Func<Task<TokenResult>> exchange;
        Guid authorization;
        if (grant == "code")
        {
            var browser = _issuer.Client();
            await _issuer.SignInAsync(browser);
            var start = await OAuthClient.BeginAsync(browser);
            var code = OAuthClient.Code(await OAuthClient.SubmitAsync(browser, start))!;
            await using var db = _world.Identity.SystemDb();
            authorization = (await db.ClientConnections.IgnoreQueryFilters().SingleAsync(Ct)).AuthorizationId;
            exchange = () => OAuthClient.ExchangeAsync(_client, code, start.Verifier);
        }
        else
        {
            var issued = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.Tenant);
            authorization = issued.Authorization;
            exchange = () => OAuthClient.RefreshAsync(_client, issued.RefreshToken);
        }
        TokenResult result;
        if (exchangeFirst)
        {
            _observer.AfterLock = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _observer.ReleaseLock = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = exchange();
            await _observer.AfterLock.Task.WaitAsync(Wait, Ct);
            var suspension = SuspendAsync(null, null);
            await _world.WaitForBlockedTransactionAsync();
            Assert.False(suspension.IsCompleted, "The suspension waits for the exchange's member locks.");
            _observer.AfterLock = null;
            _observer.ReleaseLock.SetResult();
            result = await pending;
            Assert.True(result.Succeeded, result.Error);
            await suspension;
            Assert.Equal("invalid_grant", (await OAuthClient.RefreshAsync(_client, result.RefreshToken!)).Error);
        }
        else
        {
            var (locked, release) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            var suspension = SuspendAsync(locked, release.Task);
            await locked.Task.WaitAsync(Wait, Ct);
            _observer.BeforeLock = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _observer.ReleaseBeforeLock = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = exchange();
            await _observer.BeforeLock.Task.WaitAsync(Wait, Ct);
            _observer.BeforeLock = null;
            _observer.ReleaseBeforeLock.SetResult();
            await _world.WaitForBlockedTransactionAsync();
            Assert.False(pending.IsCompleted, "The exchange waits for the suspension's tenant access lock.");
            release.SetResult();
            await suspension;
            result = await pending;
            Assert.Equal("invalid_grant", result.Error);
        }
        Assert.Equal(0, await ValidTokensAsync(authorization));
        Assert.Equal(Statuses.Revoked, await AuthorizationStatusAsync(authorization));
    }

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task A_suspension_and_an_interactive_authorization_never_leave_a_usable_connection(bool authorizationFirst)
    {
        var browser = _issuer.Client();
        await _issuer.SignInAsync(browser);
        var start = await OAuthClient.BeginAsync(browser);
        if (authorizationFirst)
        {
            _observer.AtCommit = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _observer.ReleaseCommit = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var submit = OAuthClient.SubmitAsync(browser, start);
            await _observer.AtCommit.Task.WaitAsync(Wait, Ct);
            var suspension = SuspendAsync(null, null);
            await _world.WaitForBlockedTransactionAsync();
            Assert.False(suspension.IsCompleted, "The suspension waits for the authorization's member locks.");
            _observer.AtCommit = null;
            _observer.ReleaseCommit.SetResult();
            var code = OAuthClient.Code(await submit);
            Assert.NotNull(code);
            await suspension;
            Assert.Equal("invalid_grant", (await OAuthClient.ExchangeAsync(_client, code, start.Verifier)).Error);
            await using var db = _world.Identity.SystemDb();
            var connection = await db.ClientConnections.IgnoreQueryFilters().SingleAsync(x => x.ActorId == _world.Identity.Actor, Ct);
            Assert.Equal(Statuses.Revoked, await AuthorizationStatusAsync(connection.AuthorizationId));
        }
        else
        {
            var (locked, release) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            var suspension = SuspendAsync(locked, release.Task);
            await locked.Task.WaitAsync(Wait, Ct);
            var submit = OAuthClient.SubmitAsync(browser, start);
            await _world.WaitForBlockedTransactionAsync();
            Assert.False(submit.IsCompleted, "The authorization waits for the suspension's tenant access lock.");
            release.SetResult();
            await suspension;
            Assert.Null(OAuthClient.Code(await submit));
            await using var db = _world.Identity.SystemDb();
            Assert.False(await db.ClientConnections.IgnoreQueryFilters().AnyAsync(x => x.ActorId == _world.Identity.Actor, Ct));
        }
    }

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task A_suspension_and_an_api_key_creation_never_leave_a_usable_key(bool creationFirst)
    {
        var (locked, release) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        if (creationFirst)
        {
            var creation = CreateKeyAsync(locked, release.Task);
            await locked.Task.WaitAsync(Wait, Ct);
            var suspension = SuspendAsync(null, null);
            await _world.WaitForBlockedTransactionAsync();
            Assert.False(suspension.IsCompleted, "The suspension waits for the creation's member locks.");
            release.SetResult();
            var created = await creation;
            await suspension;
            await using var db = _world.Identity.SystemDb();
            var connection = await db.ClientConnections.IgnoreQueryFilters().SingleAsync(x => x.ClientConnectionId == created.ClientConnectionId, Ct);
            Assert.Equal(Statuses.Revoked, await AuthorizationStatusAsync(connection.AuthorizationId));
            using var proof = new DpopKey();
            Assert.NotNull((await OAuthClient.AssertionAsync(_client, created.ClientId, _key.Assertion(created.ClientId), proofKey: proof)).Error);
        }
        else
        {
            var suspension = SuspendAsync(locked, release.Task);
            await locked.Task.WaitAsync(Wait, Ct);
            var creation = CreateKeyAsync(null, null);
            await _world.WaitForBlockedTransactionAsync();
            Assert.False(creation.IsCompleted, "The creation waits for the suspension's tenant access lock.");
            release.SetResult();
            await suspension;
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => creation)).Code);
            await using var db = _world.Identity.SystemDb();
            Assert.False(await db.ClientConnections.IgnoreQueryFilters().AnyAsync(x => x.ActorId == _world.Identity.Actor, Ct));
        }
    }

    /// <summary>Suspends the fixture's actor in its workspace as the membership change does, holding the transaction until released.</summary>
    private Task<bool> SuspendAsync(TaskCompletionSource? locked, Task? release) => _world.OperatorServicesAsync(async services =>
    {
        var db = services.GetRequiredService<CorfedoDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        // The setup host's context is not bound to the workspace, so the lock reads past the tenant filter.
        await db.TenantAccessStates.FromSqlInterpolated($"SELECT * FROM identity.tenant_access WHERE \"TenantId\" = {_world.Identity.Tenant} FOR UPDATE")
            .IgnoreQueryFilters().SingleAsync();
        var member = await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == _world.Identity.Tenant && x.ActorId == _world.Identity.Actor);
        member.State = MembershipState.Suspended;
        await services.GetRequiredService<MemberCredentialRevocation>().RevokeAsync(member, _world.Operator("suspend"), MemberRestriction.Suspended, default);
        locked?.SetResult();
        if (release is not null) await release.WaitAsync(Wait);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return true;
    });

    /// <summary>Creates a personal API key for the fixture's actor, holding the transaction until released.</summary>
    private Task<ApiKeyCreated> CreateKeyAsync(TaskCompletionSource? locked, Task? release) => _world.OperatorServicesAsync(async services =>
    {
        var db = services.GetRequiredService<CorfedoDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var created = await ApiKeyProvisioning.CreateAsync(db, services.GetRequiredService<IOpenIddictApplicationManager>(),
            services.GetRequiredService<IOpenIddictAuthorizationManager>(), _world.Settings().ApiKeys, OAuthWorld.Hosting, services.GetRequiredService<AuditLog>(),
            _world.Operator("api-key create"), _world.Identity.Tenant, _world.Identity.Actor, "Race", [ClientScopes.RepositoriesCodeRead],
            ResourceKindSelection.All, _key.Public, DateTimeOffset.UtcNow.AddDays(30), null, DateTimeOffset.UtcNow, default);
        locked?.SetResult();
        if (release is not null) await release.WaitAsync(Wait);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return created;
    });

    private async Task<int> ValidTokensAsync(Guid authorization)
    {
        await using var db = _world.Identity.SystemDb();
        return await db.Set<OpenIddictEntityFrameworkCoreToken<Guid>>().CountAsync(x => x.Authorization!.Id == authorization && x.Status == Statuses.Valid, Ct);
    }

    private async Task<string?> AuthorizationStatusAsync(Guid authorization)
    {
        await using var db = _world.Identity.SystemDb();
        return await db.Set<OpenIddictEntityFrameworkCoreAuthorization<Guid>>().Where(x => x.Id == authorization).Select(x => x.Status).SingleAsync(Ct);
    }
}
