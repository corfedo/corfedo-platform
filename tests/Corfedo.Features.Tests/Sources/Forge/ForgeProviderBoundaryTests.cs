using Corfedo.Troupe.Testing;
using Corfedo.Contracts.Indexing;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Sources;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Sources.Forge;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Tests.Sources.Forge;

[Trait("Category", "Integration")]
public sealed class ForgeProviderBoundaryTests
{
    [Fact]
    public async Task Shared_discovery_and_build_requests_use_the_adapter_of_the_credential_kind_with_opaque_ids_and_cursors()
    {
        var adapter = new ControlledAdapter();
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register, overrides: builder => Replace(builder, adapter),
            workerOverrides: builder => Replace(builder, adapter));
        var connectionId = await AddConnectionAsync(fixture, ForgeProvider.GitLab, ForgeCredentialKind.GitLabToken, "https://git.example");
        var gateway = fixture.Gateway(true);
        var connection = Assert.Single((await gateway.InvokeAsync(new ListForgeConnectionsRequest(), fixture.Identity.Authority, TestContext.Current.CancellationToken)).Connections);
        Assert.Equal(SourceProvider.GitLab, connection.Provider); Assert.Equal(SourceCredentialKind.GitLabToken, connection.CredentialKind);
        Assert.Equal(SourceLiveSync.Unsupported, connection.LiveSync);
        var rule = (await gateway.InvokeAsync(new SaveDiscoveryRuleRequest { ForgeConnectionId = connectionId, Name = "Controlled provider", Owner = "team/nested" }, fixture.Identity.Authority, TestContext.Current.CancellationToken)).Rule;
        var run = await fixture.DiscoverAsync(rule, remote: true);
        Assert.Equal((SourceSyncStatus.Completed, 3), (run.Status, run.NextPage));
        Assert.Equal(new string?[] { null, "opaque:next-page" }, adapter.Cursors); Assert.Equal(["team/nested", "team/nested"], adapter.Owners);
        var repository = Assert.Single((await gateway.InvokeAsync(new ListRepositoriesRequest(), fixture.Identity.Authority, TestContext.Current.CancellationToken)).Repositories);
        var build = (await gateway.InvokeAsync(new RequestIndexBuildRequest { RepositoryId = repository.RepositoryId, ExpectedConfigurationRevision = 1,
            IdempotencyKey = Guid.NewGuid() }, fixture.Identity.Authority, TestContext.Current.CancellationToken)).Build;
        Assert.Equal(new string('a', 40), build.PinnedCommit); Assert.Equal("opaque:repository/identity", adapter.ResolvedId);
        Assert.Equal("team/nested/project", adapter.ResolvedName);
        Assert.Equal(["controlled-token", "controlled-token", "controlled-token"], adapter.Tokens);
        Assert.Equal(0, fixture.ProviderCalls);
        await using var check = fixture.Identity.TenantDb(); Assert.Equal(ForgeProvider.GitLab, (await check.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Provider);
    }

    [Fact]
    public async Task A_list_rule_rejects_invalid_lines_and_records_an_outcome_per_entry()
    {
        var adapter = new ControlledAdapter(); var ct = TestContext.Current.CancellationToken;
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register, overrides: builder => Replace(builder, adapter),
            workerOverrides: builder => Replace(builder, adapter));
        var connectionId = await AddConnectionAsync(fixture, ForgeProvider.GitLab, ForgeCredentialKind.GitLabToken, "https://git.example");
        var gateway = fixture.Gateway(true);
        var invalid = await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(new SaveDiscoveryRuleRequest { ForgeConnectionId = connectionId,
            Name = "Pasted", Repositories = ["team/nested/project", "https://other.example/team/project", "team"] }, fixture.Identity.Authority, ct));
        Assert.Equal(FailureCode.InvalidArgument, invalid.Code); Assert.EndsWith(": 2, 3.", invalid.Message);
        var rule = (await gateway.InvokeAsync(new SaveDiscoveryRuleRequest { ForgeConnectionId = connectionId, Name = "Pasted",
            Repositories = ["https://git.example/team/nested/project.git", "git.example/team/hidden", "team/missing", "TEAM/NESTED/PROJECT"] }, fixture.Identity.Authority, ct)).Rule;
        Assert.Equal(3, rule.ListedRepositories);
        var run = await fixture.DiscoverAsync(rule, remote: true);
        Assert.Equal((SourceSyncStatus.Completed, 1, 1, 2), (run.Status, run.RepositoriesSelected, run.RepositoriesAdded, run.RepositoriesUnavailable));
        Assert.Empty(adapter.Cursors);
        var entries = (await gateway.InvokeAsync(new ListDiscoveryRuleEntriesRequest { RuleId = rule.RuleId }, fixture.Identity.Authority, ct)).Entries;
        Assert.Equal([("team/nested/project", DiscoveryEntryOutcome.Added), ("team/hidden", DiscoveryEntryOutcome.NoAccess), ("team/missing", DiscoveryEntryOutcome.NotFound)],
            entries.Select(x => (x.Repository, x.Outcome!.Value)));
        Assert.NotNull(entries[0].RepositoryId); Assert.Null(entries[1].RepositoryId);
        await fixture.DiscoverAsync(rule);
        entries = (await gateway.InvokeAsync(new ListDiscoveryRuleEntriesRequest { RuleId = rule.RuleId }, fixture.Identity.Authority, ct)).Entries;
        Assert.Equal(DiscoveryEntryOutcome.AlreadyPresent, entries[0].Outcome);
        Assert.Single((await gateway.InvokeAsync(new ListRepositoriesRequest(), fixture.Identity.Authority, ct)).Repositories);
        await gateway.InvokeAsync(new DeleteDiscoveryRuleRequest { RuleId = rule.RuleId, ExpectedRevision = 1 }, fixture.Identity.Authority, ct);
        await using var check = fixture.Identity.TenantDb(); Assert.Empty(await check.DiscoveryRuleEntries.ToArrayAsync(ct));
    }

    [Fact]
    public async Task A_connection_without_an_origin_uses_the_provider_default_and_a_change_keeps_its_origin()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var ct = TestContext.Current.CancellationToken;
        // The fixture's repositories are on its own origin, so the installation lists none here and no resolution path is probed.
        fixture.Pages[1] = new() { Repositories = [], HasMore = false };
        var gateway = fixture.Gateway(true);
        var created = (await gateway.InvokeAsync(fixture.Input() with { ForgeOrigin = null }, fixture.Identity.Authority, ct)).Connection;
        Assert.Equal("https://github.com", created.ForgeOrigin);
        var changed = (await gateway.InvokeAsync(new SaveForgeConnectionRequest { ForgeConnectionId = created.ForgeConnectionId, ExpectedRevision = created.Revision,
            Provider = created.Provider, CredentialKind = created.CredentialKind, Name = "Renamed" }, fixture.Identity.Authority, ct)).Connection;
        Assert.Equal(("https://github.com", "Renamed"), (changed.ForgeOrigin, changed.Name));
    }

    // An approaching expiry needs attention only for kinds whose stored credential expires; App installation tokens are not stored.
    [Theory]
    [InlineData(ForgeCapabilities.ExpiringCredential, SourceHealth.NeedsAttention)]
    [InlineData(ForgeCapabilities.Webhooks, SourceHealth.Healthy)]
    public void Credential_expiry_warns_only_for_expiring_credential_kinds(ForgeCapabilities capabilities, SourceHealth expected)
    {
        var now = DateTimeOffset.UtcNow;
        var connection = new ForgeConnection { CredentialExpiresAt = now.AddDays(3) };
        Assert.Equal(expected, Corfedo.Features.Sources.Connections.ForgeHealth.Health(connection, now, capabilities));
    }

    // The controlled adapter takes the place of the GitLab token adapter in the adapters the Gateway selects from.
    private static void Replace(Microsoft.Extensions.Hosting.IHostApplicationBuilder builder, ControlledAdapter adapter) =>
        builder.ReplaceForTest<Corfedo.Features.Sources.Forge.ForgeAdapters>(ProfileHost.Owner, ServiceDescriptor.Transient(provider =>
            new Corfedo.Features.Sources.Forge.ForgeAdapters(provider.GetServices<IForgeAdapter>().Where(x => x is not GitLabTokenAdapter).Append(adapter))));

    private static async Task<Guid> AddConnectionAsync(ForgeTestFixture fixture, ForgeProvider provider, ForgeCredentialKind kind, string origin)
    {
        var id = Guid.NewGuid();
        await using var db = fixture.Identity.TenantDb();
        var secret = new SecretStorage(db, fixture.Encryption).AddTenant(fixture.Identity.Tenant, ForgeCredentialKinds.SecretPurpose(kind), "controlled-token"u8);
        db.ForgeConnections.Add(new() { TenantId = fixture.Identity.Tenant, ForgeConnectionId = id, Provider = provider, ForgeOrigin = origin,
            Name = provider.ToString(), CredentialKind = kind, CredentialRef = secret, BudgetScope = origin + " token:controlled" });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return id;
    }

    [Fact]
    public async Task A_provider_its_credential_kind_does_not_serve_is_explicitly_rejected_without_falling_back_to_GitHub()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var id = await AddConnectionAsync(fixture, ForgeProvider.GitHub, ForgeCredentialKind.GitLabToken, "https://forge.example");
        var rule = (await fixture.Gateway(false).InvokeAsync(new SaveDiscoveryRuleRequest { ForgeConnectionId = id, Name = "Unsupported" }, fixture.Identity.Authority, TestContext.Current.CancellationToken)).Rule;
        await fixture.Gateway(true).InvokeAsync(new RequestForgeSyncRequest { ForgeConnectionId = id, Kind = SourceSyncKind.Discovery },
            fixture.Identity.Authority, TestContext.Current.CancellationToken);
        var failure = await Assert.ThrowsAsync<OperationFailure>(() => fixture.RunSyncSliceAsync(id));
        Assert.Equal(FailureCode.InvalidArgument, failure.Code); Assert.Equal(0, fixture.ProviderCalls);
        await using var check = fixture.Identity.TenantDb();
        Assert.Equal(DiscoveryState.Active, (await check.DiscoveryRuns.SingleAsync(TestContext.Current.CancellationToken)).State);
    }

    private sealed record ControlledCredential(string Token) : ForgeCredential;
    private sealed class ControlledAdapter : IForgeAdapter
    {
        public ForgeCredentialKind Kind => ForgeCredentialKind.GitLabToken;
        public ForgeCapabilities Capabilities => ForgeCapabilities.None;
        public List<string?> Cursors { get; } = [];
        public List<string> Tokens { get; } = [];
        public string? ResolvedId { get; private set; }
        private static ForgeRepository Repository => new() { ExternalRepositoryId = "opaque:repository/identity", Name = "team/nested/project",
            CloneUrl = "https://git.example/team/project.git", Archived = false, Disabled = false, Fork = false, Visibility = RepositoryVisibility.Private };
        public ForgeCredential Decode(ReadOnlySpan<byte> payload) => new ControlledCredential(System.Text.Encoding.UTF8.GetString(payload));
        public byte[] Encode(ForgeCredential credential) => System.Text.Encoding.UTF8.GetBytes(((ControlledCredential)credential).Token);
        public Task<ForgeCheck> TestAsync(string origin, ForgeCredential credential, CancellationToken cancellationToken) => Task.FromResult(new ForgeCheck { BudgetScope = origin + " token:controlled" });
        public List<string?> Owners { get; } = [];
        public string? ResolvedName { get; private set; }
        public Task<ForgeRepositoryPage> DiscoverAsync(string origin, ForgeCredential credential, string? owner, string? cursor, CancellationToken cancellationToken)
        {
            Cursors.Add(cursor); Owners.Add(owner); Tokens.Add(((ControlledCredential)credential).Token);
            return Task.FromResult(new ForgeRepositoryPage { Repositories = cursor is null ? [Repository] : [], NextCursor = cursor is null ? "opaque:next-page" : null });
        }
        public Task<ForgeCloneAccess> IssueCloneAccessAsync(string origin, ForgeCredential credential, ForgeRepositoryKey repository, CancellationToken cancellationToken)
            => Task.FromResult(new ForgeCloneAccess { Repository = Repository });
        public Task<ForgeRevision> ResolveRevisionAsync(string origin, ForgeCredential credential, ForgeRepositoryKey repository, string reference, CancellationToken cancellationToken)
        {
            ResolvedId = repository.ExternalRepositoryId; ResolvedName = repository.Name; Tokens.Add(((ControlledCredential)credential).Token);
            return Task.FromResult(new ForgeRevision { Repository = Repository, Commit = new('a', 40) });
        }
        public string ParseReference(string origin, string text) => ForgeReferences.Parse(origin, text, 2, 20);
        // The controlled repository is found by its name; "team/hidden" has no access, anything else is missing.
        public Task<IReadOnlyList<ForgeLookup>> LookupAsync(string origin, ForgeCredential credential, IReadOnlyList<string> names, Func<bool> proceed,
            CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<ForgeLookup>>(names.Select(name => name == Repository.Name ? new ForgeLookup { Name = name, Repository = Repository }
                : new ForgeLookup { Name = name, Failure = name == "team/hidden" ? ForgeErrorCategory.InsufficientAccess : ForgeErrorCategory.NotFound }).ToArray());
    }
}
