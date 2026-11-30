using Corfedo.Testing.Catalog;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;
using System.Data.Common;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Search;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Tests.Search.Scope;

[Trait("Category", "Integration")]
public sealed class ScopeNameLookupTests
{
    // Both application transports return only authorized repository names and the actor's own contexts, with a shared finite result bound and case-insensitive prefixes.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Prefix_lookup_is_bounded_private_and_equivalent_over_authenticated_transports(bool remote)
    {
        await using var identity = await IdentityFixture.CreateAsync();
        var ids = await SeedAsync(identity, 65, duplicateForgeName: true); var (mine, shared) = (Guid.NewGuid(), Guid.NewGuid());
        await using (var db = identity.TenantDb())
        {
            db.Memberships.Add(new() { TenantId = identity.Tenant, ActorId = identity.OtherActor });
            db.SavedRepositoryContexts.AddRange(new() { TenantId = identity.Tenant, ActorId = identity.Actor, ContextId = mine, Name = "Owner/backend" },
                new() { TenantId = identity.Tenant, ActorId = identity.OtherActor, ContextId = Guid.NewGuid(), Name = "Owner/hidden-context" },
                new() { TenantId = identity.Tenant, ContextId = Guid.NewGuid(), Name = "OWNER/BACKEND" },
                new() { TenantId = identity.Tenant, ContextId = shared, Name = "Owner/shared" });
            db.RepositoryActorGrants.AddRange(ids.Take(60).Select(id => new RepositoryActorGrant { TenantId = identity.Tenant, ActorId = identity.Actor, RepositoryId = id }));
            (await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision++; await db.SaveAuthorityAsync();
        }
        await using (var db = identity.TenantDb(identity.OtherTenant))
        {
            db.SavedRepositoryContexts.Add(new() { TenantId = identity.OtherTenant, ActorId = identity.Actor, ContextId = Guid.NewGuid(), Name = "Owner/foreign-context" });
            await db.SaveAuthorityAsync();
        }
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register); var gateway = remote ? transport.RemoteCatalog : transport.LocalCatalog;
        var repositories = await gateway.InvokeAsync(new LookupScopeNamesRequest { Prefix = "OWNER/", Limit = 50 }, identity.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(50, repositories.Matches.Count);
        Assert.All(repositories.Matches, value =>
        {
            var repository = Assert.IsType<RepositoryNameSuggestion>(value); Assert.Contains(repository.RepositoryId, ids.Take(60));
            Assert.Equal(repository.RepositoryId == ids[1] ? "enterprise.example" : "github.com", repository.ForgeHost); Assert.Equal("GitHub", repository.Provider);
        });
        Assert.Equal(repositories.Matches.Select(x => x.Name).Order(StringComparer.OrdinalIgnoreCase), repositories.Matches.Select(x => x.Name));
        var contexts = await gateway.InvokeAsync(new LookupScopeNamesRequest { Prefix = "owner/", Target = ScopeNameTarget.Contexts }, identity.Authority, TestContext.Current.CancellationToken);
        // The personal context hides the workspace context of the same name, which the name does not resolve to.
        Assert.Equal([(mine, SavedContextOwner.Personal), (shared, SavedContextOwner.Workspace)],
            contexts.Matches.Cast<ContextNameSuggestion>().Select(x => (x.ContextId, x.Owner)));
        Assert.Empty((await gateway.InvokeAsync(new LookupScopeNamesRequest { Prefix = "owner/*" }, identity.Authority, TestContext.Current.CancellationToken)).Matches);
        Assert.Empty((await gateway.InvokeAsync(new LookupScopeNamesRequest { Prefix = "owner/repository-06" }, identity.Authority, TestContext.Current.CancellationToken)).Matches);
        Assert.Equal(2, (await gateway.InvokeAsync(new LookupScopeNamesRequest { Prefix = "owner/repository-000" }, identity.Authority, TestContext.Current.CancellationToken)).Matches.Count);
        Assert.Empty((await gateway.InvokeAsync(new LookupScopeNamesRequest { Prefix = "owner/hidden", Target = ScopeNameTarget.All }, identity.Authority, TestContext.Current.CancellationToken)).Matches);
        Assert.Single((await gateway.InvokeAsync(new LookupScopeNamesRequest { Prefix = "", Target = ScopeNameTarget.All, Limit = 1 }, identity.Authority, TestContext.Current.CancellationToken)).Matches);
    }

    // Owners are the authorized repositories' whole namespaces: spellings that differ only in case are one owner, names without a namespace give none,
    // and each owner counts its authorized repositories. All does not include owners.
    [Fact]
    public async Task Owner_lookup_groups_authorized_namespaces()
    {
        await using var identity = await IdentityFixture.CreateAsync();
        string[] names = ["acme/api", "Acme/web", "acme/platform/core", "globex/api", "standalone", "acme/hidden", "acmeco/api"];
        var ids = await SeedAsync(identity, names.Length, names: names);
        await using (var db = identity.TenantDb())
        {
            db.RepositoryActorGrants.AddRange(ids.Where((_, i) => names[i] != "acme/hidden")
                .Select(id => new RepositoryActorGrant { TenantId = identity.Tenant, ActorId = identity.Actor, RepositoryId = id }));
            (await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision++; await db.SaveAuthorityAsync();
        }
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register);
        async Task<(string, int)[]> Owners(string prefix, int limit = 20) => (await transport.LocalCatalog.InvokeAsync(new LookupScopeNamesRequest
            { Prefix = prefix, Target = ScopeNameTarget.Owners, Limit = limit }, identity.Authority, TestContext.Current.CancellationToken))
            .Matches.Cast<OwnerNameSuggestion>().Select(x => (x.Name, x.RepositoryCount)).ToArray();
        Assert.Equal([("Acme", 2), ("acme/platform", 1), ("acmeco", 1), ("globex", 1)], await Owners(""));
        Assert.Equal([("Acme", 2), ("acme/platform", 1), ("acmeco", 1)], await Owners("ACME"));
        Assert.Equal([("acme/platform", 1)], await Owners("acme/"));
        Assert.Equal([("Acme", 2)], await Owners("a", 1));
        Assert.Empty(await Owners("standalone"));
        Assert.DoesNotContain((await transport.LocalCatalog.InvokeAsync(new LookupScopeNamesRequest { Target = ScopeNameTarget.All }, identity.Authority,
            TestContext.Current.CancellationToken)).Matches, x => x is OwnerNameSuggestion);
    }

    // Warm lookup uses no database commands or transactions; invalid inputs issue no SQL and a disabled actor cannot reuse cached names.
    [Fact]
    public async Task Warm_lookup_uses_no_commands_and_actor_feed_revokes_access()
    {
        await using var identity = await AccessTestData.AdministratorAsync(); await SeedAsync(identity, 2);
        var capture = new DatabaseCommandCapture(); var connection = await identity.Database.CreateRuntimeConnectionAsync();
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register, connectionOverride: connection, interceptor: capture);
        var gateway = transport.LocalCatalog; var request = new LookupScopeNamesRequest { Prefix = "owner/", Target = ScopeNameTarget.All };
        await gateway.InvokeAsync(request, identity.Authority, TestContext.Current.CancellationToken); capture.Reset();
        Assert.Equal(2, (await gateway.InvokeAsync(request, identity.Authority, TestContext.Current.CancellationToken)).Matches.Count);
        Assert.Empty(capture.Commands);
        Assert.Equal(0, capture.TransactionStarts); Assert.Equal(0, capture.TransactionCommits); Assert.Equal(0, capture.TransactionRollbacks);
        capture.Reset();
        foreach (var invalid in new[] { request with { Limit = 0 }, request with { Limit = 51 }, request with { Prefix = new string('a', 257) },
            request with { Prefix = "a\nb" }, request with { Target = (ScopeNameTarget)42 } })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(invalid, identity.Authority, TestContext.Current.CancellationToken))).Code);
        Assert.Empty(capture.Commands);
        await using (var db = identity.SystemDb())
        { (await db.Actors.SingleAsync(x => x.ActorId == identity.Actor, cancellationToken: TestContext.Current.CancellationToken)).State = Corfedo.Data.Entities.Identity.ActorState.Disabled; await db.SaveAuthorityAsync(); }
        await transport.WaitForFeedAsync(identity);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(request, identity.Authority, TestContext.Current.CancellationToken))).Code);
    }

    // Revocation and context removal between selection and confirmation suppress those names; newly granted repositories cannot be added to that response.
    [Fact]
    public async Task Invalidation_during_cold_selection_rebuilds_grants_and_contexts()
    {
        await using var identity = await IdentityFixture.CreateAsync(); var ids = await SeedAsync(identity, 2); var context = Guid.NewGuid();
        await using (var db = identity.TenantDb())
        {
            db.RepositoryActorGrants.Add(new() { TenantId = identity.Tenant, ActorId = identity.Actor, RepositoryId = ids[0] });
            db.SavedRepositoryContexts.Add(new() { TenantId = identity.Tenant, ActorId = identity.Actor, ContextId = context, Name = "Owner/context" });
            await db.SaveAuthorityAsync();
        }
        using var barrier = new ConfirmationBarrier(); var connection = await identity.Database.CreateRuntimeConnectionAsync();
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register, connectionOverride: connection, interceptor: barrier);
        var gateway = transport.LocalCatalog; var request = new LookupScopeNamesRequest { Target = ScopeNameTarget.All };
        Assert.Equal(2, (await gateway.InvokeAsync(request, identity.Authority, TestContext.Current.CancellationToken)).Matches.Count);
        // The rename starts a refresh that is held before it reads; the lookup arrives after the rename and waits for it.
        barrier.Arm();
        await using (var changed = identity.TenantDb())
        {
            (await changed.SavedRepositoryContexts.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Name = "Owner/current";
            await changed.SaveAuthorityAsync();
        }
        await transport.WaitForFeedAsync(identity);
        await barrier.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var pending = gateway.InvokeAsync(request, identity.Authority, TestContext.Current.CancellationToken).AsTask();
        await using (var db = identity.TenantDb())
        await using (var transaction = await db.Database.BeginTransactionAsync(TestContext.Current.CancellationToken))
        {
            await db.RepositoryActorGrants.ExecuteDeleteAsync(cancellationToken: TestContext.Current.CancellationToken); await CatalogTestData.RecordContextChangesAsync(db, identity.Tenant, await db.SavedRepositoryContexts.Select(x => x.ContextId).ToArrayAsync(TestContext.Current.CancellationToken)); await db.SavedRepositoryContexts.ExecuteDeleteAsync(cancellationToken: TestContext.Current.CancellationToken);
            db.RepositoryActorGrants.Add(new() { TenantId = identity.Tenant, ActorId = identity.Actor, RepositoryId = ids[1] });
            (await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision++; await db.SaveAuthorityAsync(); await transaction.CommitAsync(TestContext.Current.CancellationToken);
        }
        await transport.WaitForFeedAsync(identity);
        barrier.Continue.TrySetResult();
        Assert.Equal(ids[1], Assert.IsType<RepositoryNameSuggestion>(Assert.Single((await pending).Matches)).RepositoryId);
        Assert.Equal(ids[1], Assert.IsType<RepositoryNameSuggestion>(Assert.Single((await gateway.InvokeAsync(request, identity.Authority, TestContext.Current.CancellationToken)).Matches)).RepositoryId);
    }

    // The lookup's shared request deadline and finite matching allowance reject exhausted work without returning a partial suggestion list.
    [Fact]
    public async Task Lookup_obeys_configured_work_admission()
    {
        await using var identity = await AccessTestData.AdministratorAsync(); await SeedAsync(identity, 1);
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register, configuration: new Dictionary<string, string?> { ["Search:Reads:MaximumWorkUnits"] = "1" });
        Assert.Equal(FailureCode.ResourceExhausted, (await Assert.ThrowsAsync<OperationFailure>(async () =>
            await transport.LocalCatalog.InvokeAsync(new LookupScopeNamesRequest(), identity.Authority, TestContext.Current.CancellationToken))).Code);
    }

    private static async Task<long[]> SeedAsync(IdentityFixture identity, int count, bool duplicateForgeName = false, string[]? names = null)
    {
        await using var db = identity.TenantDb(); var rows = Enumerable.Range(0, count).Select(i => CatalogTestData.NewRepository(identity.Tenant, i.ToString())).ToArray();
        for (var i = 0; i < rows.Length; i++) rows[i].CurrentName = names?[i] ?? $"Owner/repository-{i:D3}";
        if (duplicateForgeName) { rows[1].CurrentName = rows[0].CurrentName; rows[1].ForgeOrigin = "https://enterprise.example"; }
        db.AddRange(rows); await db.SaveAuthorityAsync(); return rows.Select(x => x.RepositoryId).ToArray();
    }
    private sealed class ConfirmationBarrier : DbCommandInterceptor, IDisposable
    {
        private int _remaining;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Arm() => Volatile.Write(ref _remaining, 1);
        public void Dispose() => Continue.TrySetResult();
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData data,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("Tenant authorization access revision", StringComparison.Ordinal) && Volatile.Read(ref _remaining) > 0
                && Interlocked.Decrement(ref _remaining) == 0)
            { Entered.TrySetResult(); await Continue.Task.WaitAsync(cancellationToken); }
            return result;
        }
    }
}
