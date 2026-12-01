using Corfedo.Testing.Postgres;
using System.Security.Cryptography;
using System.Text.Json;
using Corfedo.Contracts.Sources;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Corfedo.Testing.Application.Execution;
using Corfedo.Testing.Audit;

namespace Corfedo.Features.Tests.Sources.Connections;

[Trait("Category", "Integration")]
public sealed class ForgeConnectionTests
{
    [Fact]
    public async Task Encrypted_connection_creation_rotation_disablement_and_listing_work_at_both_boundaries()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register, observeSessions: true); var gateway = fixture.Gateway(false);
        var input = fixture.Input();
        var created = (await gateway.InvokeAsync(input, fixture.Identity.Authority, TestContext.Current.CancellationToken)).Connection;
        Assert.Equal("Forge", created.Name); Assert.Equal(1, created.Revision); Assert.True(created.Enabled);
        Assert.Equal(created, Assert.Single((await gateway.InvokeAsync(new ListForgeConnectionsRequest(), fixture.Identity.Authority, TestContext.Current.CancellationToken)).Connections));
        await using var db = fixture.Identity.TenantDb();
        var row = await db.ForgeConnections.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        var secret = await db.SecretEnvelopes.SingleAsync(cancellationToken: TestContext.Current.CancellationToken); Assert.Equal(secret.SecretId, row.CredentialRef);
        Assert.Equal("forge.github-app", secret.Purpose);
        var plaintext = fixture.Encryption.Decrypt(secret.SecretId, fixture.Identity.Tenant, secret.Purpose,
            new() { KeyId = secret.KeyId, Nonce = secret.Nonce, Tag = secret.Tag, Ciphertext = secret.Ciphertext });
        try
        {
            var stored = JsonSerializer.Deserialize<Corfedo.Features.Sources.Forge.GitHubAppCredential>(plaintext)!; var supplied = (GitHubAppCredentialInput)input.Credential!;
            Assert.Equal((supplied.AppId, supplied.InstallationId, supplied.PrivateKeyPem), (stored.AppId, stored.InstallationId, stored.PrivateKeyPem));
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
        Assert.DoesNotContain("PRIVATE KEY", JsonSerializer.Serialize(created));
        Assert.Equal(SourceHealth.Healthy, created.Health); Assert.NotNull(created.LastSucceededAt); Assert.Equal(SourceLiveSync.NotConfigured, created.LiveSync);
        Assert.Equal(0, created.RepositoryCount); Assert.Null(created.LastDiscoveryAt);
        Assert.Equal(created, (await gateway.InvokeAsync(new GetForgeConnectionRequest { ForgeConnectionId = created.ForgeConnectionId }, fixture.Identity.Authority,
            TestContext.Current.CancellationToken)).Connection);
        var rotated = (await gateway.InvokeAsync(input with { ForgeConnectionId = created.ForgeConnectionId, ExpectedRevision = 1,
            Credential = fixture.Credential(installationId: 100) }, fixture.Identity.Authority, TestContext.Current.CancellationToken)).Connection;
        Assert.Equal(2, rotated.Revision); Assert.True(rotated.CredentialRotatedAt >= created.CredentialRotatedAt);
        var disabled = (await gateway.InvokeAsync(input with { ForgeConnectionId = created.ForgeConnectionId, ExpectedRevision = 2,
            Credential = null, Enabled = false }, fixture.Identity.Authority, TestContext.Current.CancellationToken)).Connection;
        // Each check mints the App token, lists the installation, mints a token for its first (private) repository and probes it.
        Assert.Equal(3, disabled.Revision); Assert.False(disabled.Enabled); Assert.Equal(8, fixture.ProviderCalls);
        db.ChangeTracker.Clear();
        // Rotation replaces the envelope in the same transaction; the superseded one is gone.
        var current = (await db.ForgeConnections.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).CredentialRef;
        Assert.NotEqual(secret.SecretId, current);
        Assert.Equal(current, (await db.SecretEnvelopes.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).SecretId);
        Assert.Equal([
                ("forge.connection.created", $$"""{"credentialKind":"git_hub_app","origin":"{{row.ForgeOrigin}}","provider":"git_hub"}"""),
                ("forge.connection.changed", """{"credentialReplaced":true}"""),
                ("forge.connection.changed", """{"credentialReplaced":false,"enabled":{"from":true,"to":false}}""")],
            (await db.AuditEvents.OrderBy(x => x.CreatedAt).Select(x => new { x.Action, x.Detail }).ToArrayAsync(TestContext.Current.CancellationToken))
                .Select(x => (x.Action, AuditJson.Canonical(x.Detail))));
        await using var foreign = fixture.Identity.TenantDb(fixture.Identity.OtherTenant);
        Assert.Empty(await foreign.ForgeConnections.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(Enumerable.Repeat(0, 8), fixture.Observation.ConnectionsDuringProviderCall);
    }

    [Fact]
    public async Task Origins_are_entered_with_the_connection_canonicalized_and_immutable()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var gateway = fixture.Gateway(true);
        var ct = TestContext.Current.CancellationToken;
        // The fixture's repositories are on its own origin, so the installation lists none here and no resolution path is probed.
        fixture.Pages[1] = new() { Repositories = [], HasMore = false };
        async Task<FailureCode> Rejected(SaveForgeConnectionRequest request) =>
            (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(request, fixture.Identity.Authority, ct))).Code;
        var cloud = (await gateway.InvokeAsync(fixture.Input() with { ForgeOrigin = null }, fixture.Identity.Authority, ct)).Connection;
        Assert.Equal("https://github.com", cloud.ForgeOrigin);
        var server = (await gateway.InvokeAsync(fixture.Input() with { ForgeOrigin = " https://GitHub.Example.com:443/ " }, fixture.Identity.Authority, ct)).Connection;
        Assert.Equal("https://github.example.com", server.ForgeOrigin);
        var change = fixture.Input() with { ForgeConnectionId = server.ForgeConnectionId, ExpectedRevision = 1, Credential = null, Name = "Renamed" };
        Assert.Equal("https://github.example.com", (await gateway.InvokeAsync(change with { ForgeOrigin = "https://github.example.com/" }, fixture.Identity.Authority, ct)).Connection.ForgeOrigin);
        Assert.Equal(FailureCode.InvalidArgument, await Rejected(change with { ExpectedRevision = 2, ForgeOrigin = "https://other.example.com" }));
        Assert.Equal(FailureCode.InvalidArgument, await Rejected(fixture.Input() with { ForgeOrigin = "https://10.0.0.1" }));
        var gitea = new SaveForgeConnectionRequest { Provider = SourceProvider.Gitea, CredentialKind = SourceCredentialKind.GiteaToken, Name = "Gitea",
            Credential = new GiteaTokenCredentialInput { Username = "user", Token = "token" } };
        Assert.Equal(FailureCode.InvalidArgument, await Rejected(gitea));
        Assert.Equal(FailureCode.InvalidArgument, await Rejected(new SaveForgeConnectionRequest { Provider = SourceProvider.BitbucketCloud,
            CredentialKind = SourceCredentialKind.BitbucketCloudToken, Name = "Bitbucket", ForgeOrigin = "https://bitbucket.example.com",
            Credential = new BitbucketCloudTokenCredentialInput { Workspace = "acme", Token = "token" } }));
        Assert.Equal(4, fixture.ProviderCalls);
    }

    [Fact]
    public async Task Actor_disable_during_provider_work_prevents_commit_and_no_product_connection_is_retained()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register, observeSessions: true);
        fixture.DuringProviderCall = async () =>
        {
            await using var db = fixture.Identity.SystemDb();
            (await db.Actors.SingleAsync(x => x.ActorId == fixture.Identity.Actor)).State = ActorState.Disabled;
            await db.SaveChangesAsync();
        };
        var failure = await Assert.ThrowsAsync<OperationFailure>(async () => await fixture.Gateway(false).InvokeAsync(fixture.Input(), fixture.Identity.Authority, TestContext.Current.CancellationToken));
        Assert.Equal(FailureCode.PermissionDenied, failure.Code);
        await using var check = fixture.Identity.TenantDb();
        Assert.Empty(await check.ForgeConnections.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Empty(await check.SecretEnvelopes.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Empty(await check.AuditEvents.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(Enumerable.Repeat(0, 4), fixture.Observation.ConnectionsDuringProviderCall);
    }

    [Fact]
    public async Task Current_management_permission_and_foreign_connection_ownership_are_required()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var gateway = fixture.Gateway(false);
        var created = (await gateway.InvokeAsync(fixture.Input(), fixture.Identity.Authority, TestContext.Current.CancellationToken)).Connection;
        await using (var db = fixture.Identity.TenantDb(fixture.Identity.OtherTenant))
        { (await db.Memberships.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Role = MembershipRole.Administrator; await db.SaveChangesAsync(TestContext.Current.CancellationToken); }
        var other = (await gateway.InvokeAsync(fixture.Input(), fixture.Identity.Authority with { TenantId = fixture.Identity.OtherTenant }, TestContext.Current.CancellationToken)).Connection;
        Assert.Equal(created, Assert.Single((await gateway.InvokeAsync(new ListForgeConnectionsRequest(), fixture.Identity.Authority, TestContext.Current.CancellationToken)).Connections));
        var foreign = fixture.Input() with { ForgeConnectionId = other.ForgeConnectionId, ExpectedRevision = 1, Credential = null };
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(foreign, fixture.Identity.Authority, TestContext.Current.CancellationToken))).Code);
        await using (var db = fixture.Identity.TenantDb())
        { (await db.Memberships.SingleAsync(x => x.ActorId == fixture.Identity.Actor, cancellationToken: TestContext.Current.CancellationToken)).Role = MembershipRole.Member; await db.SaveChangesAsync(TestContext.Current.CancellationToken); }
        await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(new ListForgeConnectionsRequest(), fixture.Identity.Authority, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(fixture.Input(), fixture.Identity.Authority, TestContext.Current.CancellationToken));
        Assert.Equal(8, fixture.ProviderCalls);
    }

    [Fact]
    public async Task Provider_failure_cannot_store_an_unverified_credential()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); fixture.ProviderStatus = 401;
        var error = await Assert.ThrowsAsync<OperationFailure>(async () => await fixture.Gateway(true).InvokeAsync(fixture.Input(), fixture.Identity.Authority, TestContext.Current.CancellationToken));
        Assert.Equal(FailureCode.PermissionDenied, error.Code);
        await using var db = fixture.Identity.TenantDb();
        Assert.Empty(await db.ForgeConnections.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Empty(await db.SecretEnvelopes.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Empty(await db.AuditEvents.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Racing_rotations_recheck_revision_after_external_work()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var gateway = fixture.Gateway(true);
        var created = (await gateway.InvokeAsync(fixture.Input(), fixture.Identity.Authority, TestContext.Current.CancellationToken)).Connection;
        var bothArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); int arrivals = 0;
        fixture.DuringProviderCall = async () =>
        { if (Interlocked.Increment(ref arrivals) == 2) bothArrived.TrySetResult(); await bothArrived.Task.WaitAsync(TimeSpan.FromSeconds(10)); };
        async Task<string> Rotate()
        {
            try { await gateway.InvokeAsync(fixture.Input() with { ForgeConnectionId = created.ForgeConnectionId, ExpectedRevision = 1 }, fixture.Identity.Authority); return "committed"; }
            catch (OperationFailure error) { return error.Code.PublicName(); }
        }
        Assert.Equal(new[] { "committed", "revision_changed" }, (await Task.WhenAll(Rotate(), Rotate())).Order());
        await using var db = fixture.Identity.TenantDb();
        Assert.Equal(2, (await db.ForgeConnections.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision); Assert.Equal(1, await db.SecretEnvelopes.CountAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Equal(2, await db.AuditEvents.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Credential_connection_and_required_audit_rollback_together()
    {
        var fault = new RollbackAfterSave(async (db, cancellation) =>
        {
            Assert.Single(await db.ForgeConnections.ToArrayAsync(cancellation));
            Assert.Single(await db.SecretEnvelopes.ToArrayAsync(cancellation));
            Assert.Single(await db.AuditEvents.ToArrayAsync(cancellation));
        });
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register, fault);
        await InvocationFailures.InternalAsync<InjectedCommitFailure>(async () => await fixture.Gateway(false).InvokeAsync(fixture.Input(), fixture.Identity.Authority, TestContext.Current.CancellationToken));
        Assert.True(fault.Observed);
        await using var check = fixture.Identity.TenantDb();
        Assert.Empty(await check.ForgeConnections.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Empty(await check.SecretEnvelopes.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Empty(await check.AuditEvents.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // The Overview's "Rate limited until" is the scope's hard block, or without one the latest reset among exhausted buckets.
    [Fact]
    public async Task A_connection_is_rate_limited_until_its_hard_block_or_the_latest_reset_of_an_exhausted_bucket()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var gateway = fixture.Gateway(false);
        var created = (await gateway.InvokeAsync(fixture.Input(), fixture.Identity.Authority, ct)).Connection;
        string scope;
        await using (var tenant = fixture.Identity.TenantDb()) scope = (await tenant.ForgeConnections.SingleAsync(ct)).BudgetScope;
        var now = DateTimeOffset.UtcNow;
        async Task<DateTimeOffset?> LimitedAsync() => (await gateway.InvokeAsync(new GetForgeConnectionRequest { ForgeConnectionId = created.ForgeConnectionId },
            fixture.Identity.Authority, ct)).Connection.RateLimitedUntil;
        await using (var db = fixture.Identity.SystemDb())
        {
            db.ForgeThrottles.AddRange(
                new() { BudgetScope = scope, Bucket = "core", Remaining = 0, Limit = 5000, ResetAt = now.AddMinutes(30), ObservedAt = now },
                new() { BudgetScope = scope, Bucket = "graphql", Remaining = 0, Limit = 5000, ResetAt = now.AddMinutes(40), ObservedAt = now },
                new() { BudgetScope = scope, Bucket = "search", Remaining = 3, Limit = 30, ResetAt = now.AddMinutes(50), ObservedAt = now });
            await db.SaveChangesAsync(ct);
        }
        Assert.Equal(now.AddMinutes(40), (await LimitedAsync())!.Value, TimeSpan.FromMilliseconds(1));
        await using (var db = fixture.Identity.SystemDb())
            await db.ForgeThrottles.Where(x => x.Bucket == "core").ExecuteUpdateAsync(x => x.SetProperty(t => t.BlockedUntil, now.AddMinutes(5)), ct);
        Assert.Equal(now.AddMinutes(5), (await LimitedAsync())!.Value, TimeSpan.FromMilliseconds(1));
        await using (var db = fixture.Identity.SystemDb()) await db.ForgeThrottles.ExecuteDeleteAsync(ct);
        Assert.Null(await LimitedAsync());
    }

    // Builds, previews and connection tests are admitted without a reserve. One the budget refuses is not sent and fails with the
    // rate-limit failure without recording health: an exhausted core bucket refuses the REST calls of a preview, a build request and
    // a test, which lists the installation to probe the resolution path; a hard block also refuses their App JWT calls.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Requests_refused_by_the_budget_fail_rate_limited_without_recording_health(bool hardBlock)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var gateway = fixture.Gateway(false);
        var build = await fixture.CreateBuildRequestAsync();
        ForgeConnection connection;
        await using (var tenant = fixture.Identity.TenantDb()) connection = await tenant.ForgeConnections.AsNoTracking().SingleAsync(ct);
        var now = DateTimeOffset.UtcNow;
        await using (var db = fixture.Identity.SystemDb())
        {
            db.ForgeThrottles.Add(new() { BudgetScope = connection.BudgetScope, Bucket = "core", Remaining = 0, Limit = 5000, ResetAt = now.AddMinutes(30),
                BlockedUntil = hardBlock ? now.AddMinutes(5) : null, ObservedAt = now });
            await db.SaveChangesAsync(ct);
        }
        var calls = fixture.ProviderCalls;
        async Task RefusedAsync<T>(IOperation<T> operation)
        {
            var error = await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(operation, fixture.Identity.Authority, ct));
            Assert.Equal((FailureCode.Unavailable, "The forge rate limit is exhausted. Retry later."), (error.Code, error.Message));
        }
        await RefusedAsync(build);
        await RefusedAsync(new PreviewDiscoveryRuleRequest { ForgeConnectionId = connection.ForgeConnectionId });
        await RefusedAsync(new TestForgeConnectionRequest { ForgeConnectionId = connection.ForgeConnectionId });
        // Without a hard block only the App token requests were sent, which spend no allowance.
        Assert.Equal(calls + (hardBlock ? 0 : 3), fixture.ProviderCalls);
        await using (var tenant = fixture.Identity.TenantDb())
        {
            var current = await tenant.ForgeConnections.AsNoTracking().SingleAsync(ct);
            Assert.Equal((connection.LastCheckedAt, connection.LastErrorCategory, (DateTimeOffset?)null), (current.LastCheckedAt, current.LastErrorCategory, current.LastErrorAt));
        }
    }

    // A save's forge check spends the supplied credential's allowance: a GitHub App credential is admitted against its installation's
    // scope, whatever scope the connection spent before, and a check the forge rate-limits records its block under that scope.
    [Fact]
    public async Task A_save_is_admitted_against_the_scope_of_the_supplied_credential()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var gateway = fixture.Gateway(false);
        var input = fixture.Input();
        var created = (await gateway.InvokeAsync(input, fixture.Identity.Authority, ct)).Connection;
        string blocked;
        await using (var tenant = fixture.Identity.TenantDb()) blocked = (await tenant.ForgeConnections.SingleAsync(ct)).BudgetScope;
        await using (var db = fixture.Identity.SystemDb())
        {
            db.ForgeThrottles.Add(new() { BudgetScope = blocked, Bucket = "none", BlockedUntil = DateTimeOffset.UtcNow.AddMinutes(5), ObservedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(ct);
        }
        async Task<OperationFailure> RejectedAsync(SaveForgeConnectionRequest request) =>
            await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(request, fixture.Identity.Authority, ct));
        // A new connection with the blocked installation is refused without a request.
        var calls = fixture.ProviderCalls;
        var refused = await RejectedAsync(input with { Name = "Second" });
        Assert.Equal((FailureCode.Unavailable, "The forge rate limit is exhausted. Retry later."), (refused.Code, refused.Message));
        Assert.Equal(calls, fixture.ProviderCalls);
        // A rotation to another installation is admitted although the connection's previous scope is blocked.
        var rotated = (await gateway.InvokeAsync(input with { ForgeConnectionId = created.ForgeConnectionId, ExpectedRevision = 1,
            Credential = fixture.Credential(installationId: 100) }, fixture.Identity.Authority, ct)).Connection;
        Assert.Equal(2, rotated.Revision);
        // A secondary limit on the token request of a third installation fails the save and blocks that installation's scope.
        fixture.RespondAsync = async context =>
        {
            if (context.Request.Method != "POST") return false;
            context.Response.StatusCode = 403; context.Response.Headers.RetryAfter = "60";
            await context.Response.WriteAsync("""{"message":"You have exceeded a secondary rate limit."}""", ct);
            return true;
        };
        var limited = await RejectedAsync(input with { ForgeConnectionId = created.ForgeConnectionId, ExpectedRevision = 2, Credential = fixture.Credential(installationId: 101) });
        Assert.Equal((FailureCode.Unavailable, "The forge rate limit is exhausted. Retry later."), (limited.Code, limited.Message));
        await using (var tenant = fixture.Identity.TenantDb())
        {
            var connection = await tenant.ForgeConnections.SingleAsync(ct);
            Assert.Equal(2, connection.Revision);
            await using var db = fixture.Identity.SystemDb();
            var row = await db.ForgeThrottles.SingleAsync(x => x.BudgetScope != blocked, ct);
            Assert.NotEqual(connection.BudgetScope, row.BudgetScope);
            Assert.Equal("none", row.Bucket);
            Assert.True(row.BlockedUntil > DateTimeOffset.UtcNow.AddSeconds(30));
        }
    }
}
