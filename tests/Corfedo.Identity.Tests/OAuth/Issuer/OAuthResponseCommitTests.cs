using System.Net;
using Corfedo.Data.Entities.Audit;
using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore.Models;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Corfedo.Identity.Tests.OAuth.Issuer;

[Trait("Category", "Integration")]
public sealed class OAuthResponseCommitTests : IAsyncLifetime
{
    private OAuthWorld _world = null!;
    private TestObserver _observer = null!;
    private IssuerServer _issuer = null!;
    private HttpClient _client = null!, _browser = null!;
    private readonly ApiKeySigningKey _key = new();
    private readonly DpopKey _proof = new();

    public async ValueTask InitializeAsync()
    {
        _world = await OAuthWorld.CreateAsync();
        await _world.RegisterClientAsync();
        _observer = new TestObserver();
        _issuer = await _world.StartIssuerAsync(_observer);
        _client = _issuer.Client(); _browser = _issuer.Client();
        await _issuer.SignInAsync(_browser);
    }

    public async ValueTask DisposeAsync() { _client.Dispose(); _browser.Dispose(); _key.Dispose(); _proof.Dispose(); await _world.DisposeAsync(); }

    private async Task<int> ConnectionsAsync() { await using var db = _world.Identity.SystemDb(); return await db.ClientConnections.IgnoreQueryFilters().CountAsync(); }
    private async Task<int> AuditAsync(string action) { await using var db = _world.Identity.SystemDb(); return await db.AuditEvents.IgnoreQueryFilters().CountAsync(x => x.Action == action); }

    [Fact]
    public async Task Failure_before_commit_on_the_authorization_response_rolls_back_the_decision_and_delivers_no_code()
    {
        var start = await OAuthClient.BeginAsync(_browser);
        _observer.FailBeforeCommit = true;
        var failed = await OAuthClient.SubmitAsync(_browser, start);
        _observer.FailBeforeCommit = false;
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Null(failed.Headers.Location);
        Assert.Equal(0, await ConnectionsAsync());
        Assert.Equal(0, await AuditAsync("oauth.connection.authorized"));
        // The single-use interaction rolled back with the decision, so the user can simply try again.
        var retry = await OAuthClient.SubmitAsync(_browser, start);
        Assert.Equal(HttpStatusCode.Redirect, retry.StatusCode);
        Assert.Equal(1, await ConnectionsAsync());
    }

    [Fact]
    public async Task Failure_before_commit_on_code_exchange_leaves_the_code_unconsumed()
    {
        var start = await OAuthClient.BeginAsync(_browser);
        var code = OAuthClient.Code(await OAuthClient.SubmitAsync(_browser, start))!;
        _observer.FailBeforeCommit = true;
        var failed = await OAuthClient.ExchangeAsync(_client, code, start.Verifier);
        _observer.FailBeforeCommit = false;
        Assert.Equal(HttpStatusCode.InternalServerError, failed.Status);
        Assert.Null(failed.AccessToken);
        var retry = await OAuthClient.ExchangeAsync(_client, code, start.Verifier);
        Assert.True(retry.Succeeded, retry.Error);
    }

    [Fact]
    public async Task Failure_after_commit_returns_no_token_keeps_committed_state_and_a_retry_revokes_the_undelivered_family()
    {
        var start = await OAuthClient.BeginAsync(_browser);
        var code = OAuthClient.Code(await OAuthClient.SubmitAsync(_browser, start))!;
        _observer.FailAfterCommit = true;
        var lost = await OAuthClient.ExchangeAsync(_client, code, start.Verifier);
        _observer.FailAfterCommit = false;
        Assert.Equal(HttpStatusCode.InternalServerError, lost.Status);
        Assert.Null(lost.AccessToken);
        await using var db = _world.Identity.SystemDb();
        var connection = await db.ClientConnections.IgnoreQueryFilters().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, await db.Set<OpenIddictEntityFrameworkCoreToken<Guid>>().CountAsync(x => x.Authorization!.Id == connection.AuthorizationId
            && x.Type == TokenTypeIdentifiers.RefreshToken && x.Status == Statuses.Valid, cancellationToken: TestContext.Current.CancellationToken));
        // Humans reauthorize: retrying the redeemed code fails and revokes the undelivered tokens.
        Assert.Equal("invalid_grant", (await OAuthClient.ExchangeAsync(_client, code, start.Verifier)).Error);
        Assert.Equal(0, await db.Set<OpenIddictEntityFrameworkCoreToken<Guid>>().CountAsync(x => x.Authorization!.Id == connection.AuthorizationId
            && x.Type == TokenTypeIdentifiers.RefreshToken && x.Status == Statuses.Valid, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Failure_after_commit_on_api_key_issuance_requires_a_new_assertion_and_keeps_the_grant()
    {
        var created = await ApiKeyWorld.CreateAsync(_world, "Response", _world.Identity.Tenant, _key);
        var assertion = _key.Assertion(created.ClientId);
        _observer.FailAfterCommit = true;
        var lost = await OAuthClient.AssertionAsync(_client, created.ClientId, assertion, proofKey: _proof);
        _observer.FailAfterCommit = false;
        Assert.Equal(HttpStatusCode.InternalServerError, lost.Status);
        Assert.Equal("invalid_client", (await OAuthClient.AssertionAsync(_client, created.ClientId, assertion, proofKey: _proof)).Error);
        Assert.True((await OAuthClient.AssertionAsync(_client, created.ClientId, _key.Assertion(created.ClientId), proofKey: _proof)).Succeeded);
        await using var db = _world.Identity.SystemDb();
        Assert.Equal(1, await db.Set<OpenIddictEntityFrameworkCoreAuthorization<Guid>>().CountAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Client_abort_before_the_commit_boundary_rolls_back_undelivered_issuance()
    {
        var start = await OAuthClient.BeginAsync(_browser);
        var code = OAuthClient.Code(await OAuthClient.SubmitAsync(_browser, start))!;
        _observer.AwaitAbort = true;
        _observer.AtCommit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var cancel = new CancellationTokenSource())
        {
            var pending = OAuthClient.TokenAsync(_client, new()
            {
                ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = start.Verifier, ["client_id"] = OAuthWorld.DefaultClientId, ["redirect_uri"] = OAuthClient.Redirect
            }, cancel.Token);
            await _observer.AtCommit.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        _observer.AwaitAbort = false;
        // The retry waits on the parent-row lock until the aborted transaction rolled back, then succeeds with the same code.
        await _observer.AbortObserved.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var retry = await OAuthClient.ExchangeAsync(_client, code, start.Verifier);
        Assert.True(retry.Succeeded, retry.Error);
    }

    [Fact]
    public async Task Replay_detected_before_the_client_disconnects_still_commits_the_family_revocation()
    {
        var issued = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.Tenant);
        var winner = await OAuthClient.RefreshAsync(_client, issued.RefreshToken);
        Assert.True(winner.Succeeded, winner.Error);
        _observer.AwaitAbort = true;
        _observer.AtCommit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        var replay = OAuthClient.TokenAsync(_client, new()
        {
            ["grant_type"] = "refresh_token", ["refresh_token"] = issued.RefreshToken, ["client_id"] = OAuthWorld.DefaultClientId
        }, cancel.Token);
        await _observer.AtCommit.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => replay);
        _observer.AwaitAbort = false;
        await using var db = _world.Identity.SystemDb();
        await Corfedo.Testing.Processes.Eventual.UntilAsync(async () => !await db.Set<OpenIddictEntityFrameworkCoreToken<Guid>>().AsNoTracking()
            .AnyAsync(x => x.Authorization!.Id == issued.Authorization && x.Type == TokenTypeIdentifiers.RefreshToken && x.Status == Statuses.Valid),
            "replay revocation to commit despite the client disconnect");
        await _observer.AbortObserved.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var audit = await db.AuditEvents.IgnoreQueryFilters().SingleAsync(x => x.Action == "oauth.connection.replay_revoked", cancellationToken: TestContext.Current.CancellationToken);
        // The system actor revokes; the connection presenting the token is the credential and its owner is referenced.
        Assert.Equal((issued.Tenant, _world.SystemActor, issued.Connection.ToString("D"), AuditSourceKind.OAuth, AuditCredentialKind.ClientConnection, issued.Connection),
            (audit.TenantId, audit.ActorId, audit.SubjectKey, audit.Source, audit.CredentialKind, audit.CredentialReference));
        Assert.True(await db.AuditEventReferences.IgnoreQueryFilters().AnyAsync(x => x.AuditEventId == audit.AuditEventId && x.Role == AuditReferenceRole.Owner
            && x.Key == _world.Identity.Actor.ToString("D"), TestContext.Current.CancellationToken));
        // The connection reads as its app, named from the application the token request already loaded.
        Assert.Equal("Native client", audit.SubjectLabel);
        var app = await db.AuditEventReferences.IgnoreQueryFilters().SingleAsync(x => x.AuditEventId == audit.AuditEventId && x.Role == AuditReferenceRole.Client,
            TestContext.Current.CancellationToken);
        Assert.Equal((AuditObjectKind.Client, OAuthWorld.DefaultClientId, "Native client"), (app.Kind, app.Key, app.Label));
        Assert.Equal("invalid_grant", (await OAuthClient.RefreshAsync(_client, winner.RefreshToken!)).Error);
    }
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task A_failed_replay_parent_write_rolls_back_the_whole_decision_including_after_disconnect(bool disconnect)
    {
        var failure = new FailingWrites(x => x is OpenIddictEntityFrameworkCoreAuthorization<Guid>) { Enabled = false };
        var observer = new TestObserver();
        var issuer = await _world.StartIssuerAsync(observer, overrides: builder => builder.InterceptProductDatabase(failure));
        var issued = await Flows.AuthorizeAsync(_world, issuer, _world.Identity.Tenant);
        using var client = issuer.Client();
        var winner = await OAuthClient.RefreshAsync(client, issued.RefreshToken);
        Assert.True(winner.Succeeded);
        failure.Enabled = true;
        if (disconnect)
        {
            observer.AwaitReplayAbort = true;
            observer.AtCommit = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancellation = new CancellationTokenSource();
            var replay = OAuthClient.TokenAsync(client, new() { ["grant_type"] = "refresh_token", ["refresh_token"] = issued.RefreshToken, ["client_id"] = OAuthWorld.DefaultClientId }, cancellation.Token);
            await observer.AtCommit.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => replay);
            await Corfedo.Testing.Processes.Eventual.UntilAsync(() => Task.FromResult(failure.Fired), "the disconnected replay to check the failed parent write");
        }
        else
        {
            using var response = await client.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
                { ["grant_type"] = "refresh_token", ["refresh_token"] = issued.RefreshToken, ["client_id"] = OAuthWorld.DefaultClientId }), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.True(failure.Fired);
        }
        failure.Enabled = false;
        await using var db = _world.Identity.SystemDb();
        // Acquiring the parent lock also waits for the failed request's rollback after disconnect.
        await using var transaction = await db.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM oauth.authorizations WHERE \"Id\" = {issued.Authorization} FOR UPDATE", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("valid", (await db.Set<OpenIddictEntityFrameworkCoreAuthorization<Guid>>().SingleAsync(x => x.Id == issued.Authorization, cancellationToken: TestContext.Current.CancellationToken)).Status);
        Assert.Equal(3, (await db.ClientConnections.IgnoreQueryFilters().SingleAsync(x => x.AuthorizationId == issued.Authorization, cancellationToken: TestContext.Current.CancellationToken)).Revision);
        Assert.Empty(await db.AuditEvents.IgnoreQueryFilters().Where(x => x.Action == "oauth.connection.replay_revoked").ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        await transaction.RollbackAsync(TestContext.Current.CancellationToken);
        Assert.True((await OAuthClient.RefreshAsync(client, winner.RefreshToken!)).Succeeded);
    }

    [Fact]
    public async Task A_failed_token_write_during_replay_revocation_rolls_back_the_whole_decision()
    {
        var failure = new FailingWrites(x => x is OpenIddictEntityFrameworkCoreToken<Guid>);
        var issuer = await _world.StartIssuerAsync(overrides: builder => builder.InterceptProductDatabase(failure));
        var issued = await Flows.AuthorizeAsync(_world, issuer, _world.Identity.Tenant);
        using var client = issuer.Client();
        var winner = await OAuthClient.RefreshAsync(client, issued.RefreshToken);
        Assert.True(winner.Succeeded, winner.Error);
        var ct = TestContext.Current.CancellationToken;
        await using var db = _world.Identity.SystemDb();
        var family = db.Set<OpenIddictEntityFrameworkCoreToken<Guid>>().AsNoTracking().Where(x => x.Authorization!.Id == issued.Authorization)
            .OrderBy(x => x.Id).Select(x => new { x.Id, x.Status, x.ConcurrencyToken });
        var connection = db.ClientConnections.IgnoreQueryFilters().AsNoTracking().Where(x => x.ClientConnectionId == issued.Connection);
        var feed = db.ChangeFeed.IgnoreQueryFilters().Where(x => x.Key == issued.Connection.ToString());
        var tokens = await family.ToListAsync(ct);
        var before = (Revision: await connection.Select(x => x.Revision).SingleAsync(ct), Feed: await feed.CountAsync(ct));

        failure.Enabled = true;
        // The framework revokes the authorization, fails to revoke one of its tokens, logs the failure and continues.
        Assert.Equal(HttpStatusCode.InternalServerError, (await OAuthClient.RefreshAsync(client, issued.RefreshToken)).Status);
        Assert.True(failure.Fired);
        failure.Enabled = false;

        Assert.Equal(Statuses.Valid, (await db.Set<OpenIddictEntityFrameworkCoreAuthorization<Guid>>().AsNoTracking()
            .SingleAsync(x => x.Id == issued.Authorization, ct)).Status);
        Assert.Equal(tokens, await family.ToListAsync(ct));
        Assert.Equal(before, (await connection.Select(x => x.Revision).SingleAsync(ct), await feed.CountAsync(ct)));
        Assert.Equal(0, await AuditAsync("oauth.connection.replay_revoked"));
        Assert.True((await OAuthClient.RefreshAsync(client, winner.RefreshToken!)).Succeeded);
    }
}
