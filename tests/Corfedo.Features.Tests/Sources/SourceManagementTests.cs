using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Sources;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Sources.Connections;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Tests.Sources;

[Trait("Category", "Integration")]
public sealed class SourceManagementTests
{
    private static async Task<ForgeConnectionSnapshot> ConnectionAsync(ForgeTestFixture fixture, IGateway gateway) =>
        Assert.Single((await gateway.InvokeAsync(new ListForgeConnectionsRequest(), fixture.Identity.Authority, TestContext.Current.CancellationToken)).Connections);

    [Fact]
    public async Task Test_records_health_for_success_and_every_classified_failure()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var gateway = fixture.Gateway(true);
        var created = (await gateway.InvokeAsync(fixture.Input(), fixture.Identity.Authority, TestContext.Current.CancellationToken)).Connection;
        var test = new TestForgeConnectionRequest { ForgeConnectionId = created.ForgeConnectionId };
        (int Status, SourceErrorCategory Category, SourceHealth Health)[] failures =
        [
            (401, SourceErrorCategory.CredentialRejected, SourceHealth.NeedsAttention), (403, SourceErrorCategory.InsufficientAccess, SourceHealth.NeedsAttention),
            (404, SourceErrorCategory.NotFound, SourceHealth.NeedsAttention), (422, SourceErrorCategory.NotFound, SourceHealth.NeedsAttention),
            (429, SourceErrorCategory.RateLimited, SourceHealth.Healthy), (503, SourceErrorCategory.Unreachable, SourceHealth.Healthy),
            (400, SourceErrorCategory.InvalidResponse, SourceHealth.NeedsAttention)
        ];
        foreach (var (status, category, health) in failures)
        {
            fixture.ProviderStatus = status;
            var result = await gateway.InvokeAsync(test, fixture.Identity.Authority, TestContext.Current.CancellationToken);
            Assert.False(result.Succeeded); Assert.Equal(category, result.ErrorCategory);
            Assert.Equal(category, result.Connection.LastErrorCategory); Assert.Equal(health, result.Connection.Health);
            Assert.NotNull(result.Connection.LastErrorAt); Assert.Equal(created.LastSucceededAt, result.Connection.LastSucceededAt);
            Assert.Equal(created.Revision, result.Connection.Revision);
            // A 429 of the App token request blocks the scope; the block is let pass so the next case reaches the forge.
            await using var system = fixture.Identity.SystemDb();
            Assert.Equal(status == 429, await system.ForgeThrottles.ExecuteDeleteAsync(TestContext.Current.CancellationToken) > 0);
        }
        fixture.ProviderStatus = 201;
        var healthy = await gateway.InvokeAsync(test, fixture.Identity.Authority, TestContext.Current.CancellationToken);
        Assert.True(healthy.Succeeded); Assert.Null(healthy.ErrorCategory); Assert.Null(healthy.Connection.LastErrorCategory); Assert.Null(healthy.Connection.LastErrorAt);
        Assert.Equal(SourceHealth.Healthy, healthy.Connection.Health); Assert.True(healthy.Connection.LastSucceededAt > created.LastSucceededAt);
        await using var db = fixture.Identity.TenantDb();
        Assert.Equal(failures.Length + 1, await db.AuditEvents.CountAsync(x => x.Action == "forge.connection.tested", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_rejected_save_reports_the_failure_and_keeps_the_stored_credential()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var gateway = fixture.Gateway(true);
        var created = (await gateway.InvokeAsync(fixture.Input(), fixture.Identity.Authority, TestContext.Current.CancellationToken)).Connection;
        fixture.ProviderStatus = 401;
        var error = await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(fixture.Input() with
            { ForgeConnectionId = created.ForgeConnectionId, ExpectedRevision = 1 }, fixture.Identity.Authority, TestContext.Current.CancellationToken));
        Assert.Equal(FailureCode.PermissionDenied, error.Code); Assert.Equal("The forge rejected the credential.", error.Message);
        Assert.Equal(created, await ConnectionAsync(fixture, gateway));
        await using var db = fixture.Identity.TenantDb();
        Assert.Equal(created.ForgeConnectionId, (await db.ForgeConnections.SingleAsync(TestContext.Current.CancellationToken)).ForgeConnectionId);
        Assert.Single(await db.SecretEnvelopes.ToArrayAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Delete_removes_rules_runs_links_and_credential_and_keeps_repositories()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var gateway = fixture.Gateway(true);
        var rule = await fixture.CreateRuleAsync(true);
        await fixture.DiscoverAsync(rule, remote: true);
        var connection = await ConnectionAsync(fixture, gateway);
        Assert.Equal(1, connection.RepositoryCount); Assert.NotNull(connection.LastDiscoveryAt);
        var delete = new DeleteForgeConnectionRequest { ForgeConnectionId = connection.ForgeConnectionId, ExpectedRevision = connection.Revision + 1 };
        Assert.Equal(FailureCode.RevisionChanged, (await Assert.ThrowsAsync<OperationFailure>(async () =>
            await gateway.InvokeAsync(delete, fixture.Identity.Authority, TestContext.Current.CancellationToken))).Code);
        var removed = await gateway.InvokeAsync(delete with { ExpectedRevision = connection.Revision }, fixture.Identity.Authority, TestContext.Current.CancellationToken);
        Assert.Equal((1, 1, 1, 1), (removed.RemovedRuleCount, removed.RemovedRunCount, removed.RemovedDiscoveryLinkCount, removed.RemovedRepositoryLinkCount));
        await using var db = fixture.Identity.TenantDb(); var ct = TestContext.Current.CancellationToken;
        Assert.Empty(await db.ForgeConnections.ToArrayAsync(ct)); Assert.Empty(await db.SecretEnvelopes.ToArrayAsync(ct));
        Assert.Empty(await db.DiscoveryRules.ToArrayAsync(ct)); Assert.Empty(await db.DiscoveryRuns.ToArrayAsync(ct));
        Assert.Empty(await db.DiscoveryLinks.ToArrayAsync(ct)); Assert.Empty(await db.RepositoryConnections.ToArrayAsync(ct));
        Assert.Single(await db.Repositories.ToArrayAsync(ct));
        Assert.Single(await db.AuditEvents.Where(x => x.Action == "forge.connection.deleted" && x.SubjectKey == connection.ForgeConnectionId.ToString("D")).ToArrayAsync(ct));
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(
            new GetForgeConnectionRequest { ForgeConnectionId = connection.ForgeConnectionId }, fixture.Identity.Authority, ct))).Code);
    }

    [Fact]
    public async Task Rule_delete_removes_runs_and_links_and_keeps_repositories_and_their_connection_links()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var gateway = fixture.Gateway(true);
        var rule = await fixture.CreateRuleAsync(true);
        await fixture.DiscoverAsync(rule, remote: true);
        var delete = new DeleteDiscoveryRuleRequest { RuleId = rule.RuleId, ExpectedRevision = rule.Revision + 1 };
        Assert.Equal(FailureCode.RevisionChanged, (await Assert.ThrowsAsync<OperationFailure>(async () =>
            await gateway.InvokeAsync(delete, fixture.Identity.Authority, TestContext.Current.CancellationToken))).Code);
        var removed = await gateway.InvokeAsync(delete with { ExpectedRevision = rule.Revision }, fixture.Identity.Authority, TestContext.Current.CancellationToken);
        Assert.Equal((1, 1), (removed.RemovedRunCount, removed.RemovedLinkCount));
        await using var db = fixture.Identity.TenantDb(); var ct = TestContext.Current.CancellationToken;
        Assert.Empty(await db.DiscoveryRules.ToArrayAsync(ct)); Assert.Empty(await db.DiscoveryRuns.ToArrayAsync(ct)); Assert.Empty(await db.DiscoveryLinks.ToArrayAsync(ct));
        Assert.Single(await db.Repositories.ToArrayAsync(ct)); Assert.Single(await db.RepositoryConnections.ToArrayAsync(ct));
        Assert.Single(await db.ForgeConnections.ToArrayAsync(ct));
    }

    [Fact]
    public async Task Preview_filters_the_first_page_persists_nothing_and_records_health()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var gateway = fixture.Gateway(true);
        var connection = (await gateway.InvokeAsync(fixture.Input(), fixture.Identity.Authority, TestContext.Current.CancellationToken)).Connection;
        fixture.Pages[1] = new() { HasMore = true, Repositories = [ForgeTestFixture.Repository(1, "team/kept", fork: true, visibility: RepositoryVisibility.Public),
            ForgeTestFixture.Repository(2, "team/archived", archived: true), ForgeTestFixture.Repository(3, "team/disabled", disabled: true),
            ForgeTestFixture.Repository(4, "other/elsewhere")] };
        var preview = await gateway.InvokeAsync(new PreviewDiscoveryRuleRequest { ForgeConnectionId = connection.ForgeConnectionId, Owner = "Team" },
            fixture.Identity.Authority, TestContext.Current.CancellationToken);
        Assert.True(preview.More);
        var kept = Assert.Single(preview.Repositories); Assert.Equal(("team/kept", false, true, true), (kept.Name, kept.Archived, kept.Fork, kept.Public));
        var archived = await gateway.InvokeAsync(new PreviewDiscoveryRuleRequest { ForgeConnectionId = connection.ForgeConnectionId, IncludeArchived = true },
            fixture.Identity.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(["team/kept", "team/archived", "other/elsewhere"], archived.Repositories.Select(x => x.Name));
        Assert.True((await ConnectionAsync(fixture, gateway)).LastSucceededAt > connection.LastSucceededAt);
        fixture.ProviderStatus = 403;
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(
            new PreviewDiscoveryRuleRequest { ForgeConnectionId = connection.ForgeConnectionId }, fixture.Identity.Authority, TestContext.Current.CancellationToken))).Code);
        Assert.Equal(SourceErrorCategory.InsufficientAccess, (await ConnectionAsync(fixture, gateway)).LastErrorCategory);
        await using var db = fixture.Identity.TenantDb(); var ct = TestContext.Current.CancellationToken;
        Assert.Empty(await db.DiscoveryRules.ToArrayAsync(ct)); Assert.Empty(await db.DiscoveryRuns.ToArrayAsync(ct)); Assert.Empty(await db.Repositories.ToArrayAsync(ct));
    }

    // A rejected credential ends the run with its category and the connection needs attention; pages accepted before it stay.
    [Fact]
    public async Task Discovery_records_failures_on_the_run_and_connection_and_reports_added_and_no_longer_matched()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var gateway = fixture.Gateway(true);
        var rule = await fixture.CreateRuleAsync(true);
        var first = await fixture.DiscoverAsync(rule, remote: true);
        Assert.Equal((1, 0), (first.RepositoriesAdded, first.RepositoriesNoLongerMatched)); Assert.NotNull(first.CompletedAt);
        fixture.Pages[1] = new() { Repositories = [ForgeTestFixture.Repository(43)], HasMore = true };
        fixture.Pages[2] = new() { Repositories = [], HasMore = false };
        fixture.DuringPageCall = () => { fixture.DuringPageCall = null; fixture.ProviderStatus = 401; return Task.CompletedTask; };
        var failed = await fixture.DiscoverAsync(rule);
        Assert.Equal((SourceSyncStatus.Cancelled, SourceErrorCategory.CredentialRejected, 1), (failed.Status, failed.FailureCategory, failed.RepositoriesAdded));
        var connection = await ConnectionAsync(fixture, gateway);
        Assert.Equal((SourceErrorCategory.CredentialRejected, SourceHealth.NeedsAttention), (connection.LastErrorCategory, connection.Health));
        fixture.ProviderStatus = 201;
        var completed = await fixture.DiscoverAsync(rule);
        Assert.Equal(SourceSyncStatus.Completed, completed.Status); Assert.Null(completed.FailureCategory);
        Assert.Equal((0, 1), (completed.RepositoriesAdded, completed.RepositoriesNoLongerMatched));
        Assert.Null((await ConnectionAsync(fixture, gateway)).LastErrorCategory);
        await using var db = fixture.Identity.TenantDb();
        Assert.Equal(2, await db.DiscoveryLinks.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Sync_activity_pages_newest_first_and_filters_by_connection_rule_and_kind()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var gateway = fixture.Gateway(true);
        var ct = TestContext.Current.CancellationToken;
        var rule = await fixture.CreateRuleAsync(true); var other = await fixture.CreateRuleAsync(true);
        var started = new List<Guid>();
        foreach (var target in new[] { rule, rule, other }) started.Add((await fixture.DiscoverAsync(target)).RunId);
        // A manual change check is kept even when it requested nothing.
        var check = (await gateway.InvokeAsync(new RequestForgeSyncRequest { ForgeConnectionId = other.ForgeConnectionId, Kind = SourceSyncKind.ChangeCheck },
            fixture.Identity.Authority, ct)).Run;
        await fixture.SynchronizeAsync(other.ForgeConnectionId);
        started.Add(check.RunId);
        var first = await gateway.InvokeAsync(new ListSyncActivityRequest { Limit = 2 }, fixture.Identity.Authority, ct);
        Assert.Equal([started[3], started[2]], first.Runs.Select(x => x.RunId)); Assert.NotNull(first.NextCursor);
        Assert.Equal((SourceSyncKind.ChangeCheck, SourceSyncStatus.Completed, SourceSyncTrigger.Manual), (first.Runs[0].Kind, first.Runs[0].Status, first.Runs[0].Trigger));
        var second = await gateway.InvokeAsync(new ListSyncActivityRequest { Limit = 2, Cursor = first.NextCursor }, fixture.Identity.Authority, ct);
        Assert.Equal([started[1], started[0]], second.Runs.Select(x => x.RunId)); Assert.Null(second.NextCursor);
        var byRule = await gateway.InvokeAsync(new ListSyncActivityRequest { RuleId = rule.RuleId }, fixture.Identity.Authority, ct);
        Assert.Equal([started[1], started[0]], byRule.Runs.Select(x => x.RunId));
        Assert.All(byRule.Runs, x => Assert.Equal(("Discovery", SourceSyncTrigger.Manual, fixture.Identity.Actor), (x.RuleName, x.Trigger, x.RequestedBy!.Value)));
        var byConnection = await gateway.InvokeAsync(new ListSyncActivityRequest { ForgeConnectionId = other.ForgeConnectionId }, fixture.Identity.Authority, ct);
        Assert.Equal([started[3], started[2]], byConnection.Runs.Select(x => x.RunId));
        var checks = await gateway.InvokeAsync(new ListSyncActivityRequest { Kind = SourceSyncKind.ChangeCheck }, fixture.Identity.Authority, ct);
        Assert.Equal([started[3]], checks.Runs.Select(x => x.RunId));
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(
            new ListSyncActivityRequest { Cursor = "not-a-cursor" }, fixture.Identity.Authority, ct))).Code);
        await using var foreign = fixture.Identity.TenantDb(fixture.Identity.OtherTenant);
        Assert.Empty(await foreign.DiscoveryRuns.ToArrayAsync(ct)); Assert.Empty(await foreign.ChangeCheckRuns.ToArrayAsync(ct));
    }

    [Fact]
    public async Task Build_requests_record_connection_health_and_repositories_get_returns_the_revision()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var gateway = fixture.Gateway(true);
        var request = await fixture.CreateBuildRequestAsync();
        var repository = await gateway.InvokeAsync(new GetRepositoryRequest { RepositoryId = request.RepositoryId }, fixture.Identity.Authority, TestContext.Current.CancellationToken);
        Assert.Equal((request.RepositoryId, SourceProvider.GitHub, fixture.ForgeOrigin, "corfedo/repo42", 1L),
            (repository.RepositoryId, repository.Provider, repository.ForgeOrigin, repository.Name, repository.Revision));
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(
            new GetRepositoryRequest { RepositoryId = request.RepositoryId + 1000 }, fixture.Identity.Authority, TestContext.Current.CancellationToken))).Code);
        fixture.ProviderStatus = 404;
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () =>
            await gateway.InvokeAsync(request, fixture.Identity.Authority, TestContext.Current.CancellationToken))).Code);
        var failed = await ConnectionAsync(fixture, gateway);
        Assert.Equal((SourceErrorCategory.NotFound, SourceHealth.NeedsAttention), (failed.LastErrorCategory, failed.Health));
        fixture.ProviderStatus = 201;
        await gateway.InvokeAsync(request, fixture.Identity.Authority, TestContext.Current.CancellationToken);
        var healthy = await ConnectionAsync(fixture, gateway);
        Assert.Null(healthy.LastErrorCategory); Assert.True(healthy.LastSucceededAt > failed.LastErrorAt); Assert.Equal(failed.Revision, healthy.Revision);
    }
}

public sealed class SourceValueTests
{
    // Data and contract enums are cast by value, so they must declare the same members in the same order.
    [Fact]
    public void Persisted_and_contract_enums_declare_identical_members_in_order()
    {
        AssertSame<ForgeProvider, SourceProvider>(); AssertSame<ForgeCredentialKind, SourceCredentialKind>(); AssertSame<ForgeErrorCategory, SourceErrorCategory>();
        Assert.Equal(SourceProvider.AzureDevOps, SourceValues.Provider(ForgeProvider.AzureDevOps));
        Assert.Equal(ForgeCredentialKind.GiteaToken, SourceValues.Kind(SourceCredentialKind.GiteaToken));
        Assert.Equal(SourceErrorCategory.InvalidResponse, SourceValues.Category(ForgeErrorCategory.InvalidResponse));
    }

    private static void AssertSame<TData, TContract>() where TData : struct, Enum where TContract : struct, Enum =>
        Assert.Equal(Enum.GetValues<TData>().Select(x => (Convert.ToInt32(x, System.Globalization.CultureInfo.InvariantCulture), x.ToString())),
            Enum.GetValues<TContract>().Select(x => (Convert.ToInt32(x, System.Globalization.CultureInfo.InvariantCulture), x.ToString())));
}
