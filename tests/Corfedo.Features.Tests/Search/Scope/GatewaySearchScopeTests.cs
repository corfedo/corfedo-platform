using Corfedo.Testing.Catalog;
using Corfedo.Testing.Postgres;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.Reads;
using Corfedo.Features.Search.Scope;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Tests.Search.Scope;

[Trait("Category", "Integration")]
public sealed class GatewaySearchScopeTests
{
    // A parsed owned context narrows the typed includes without granting its private members, then excludes subtract; warm preparation/confirmation uses two compact statements.
    [Fact]
    public async Task Typed_and_parsed_scope_share_cached_admission_and_confirmation()
    {
        var capture = new DatabaseCommandCapture(); await using var f = await ServingFixture.CreateAsync(TestOperations.Register, gatewayInterceptor: capture);
        var extra = await CatalogTestData.AddRepositoryAsync(f.Forge.Identity, external: "extra");
        var excluded = await CatalogTestData.AddRepositoryAsync(f.Forge.Identity, external: "excluded");
        var inaccessible = await CatalogTestData.AddRepositoryAsync(f.Forge.Identity, external: "private");
        var context = await ContextAsync(f, [f.RepositoryId, excluded, inaccessible]);
        var parsed = CodeQueryParser.Parse("context:mine NOT repo:owner/excluded needle");
        await using (var db = f.Forge.Identity.TenantDb())
        {
            (await db.Repositories.SingleAsync(x => x.RepositoryId == excluded, cancellationToken: TestContext.Current.CancellationToken)).CurrentName = "owner/excluded";
            (await db.Memberships.SingleAsync(x => x.ActorId == f.Forge.Identity.Actor, cancellationToken: TestContext.Current.CancellationToken)).Role = MembershipRole.Member;
            db.RepositoryActorGrants.AddRange(new[] { f.RepositoryId, extra, excluded }.Select(id => new RepositoryActorGrant
                { TenantId = f.Tenant, ActorId = f.Forge.Identity.Actor, RepositoryId = id }));
            (await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision++; await db.SaveAuthorityAsync();
        }
        var request = new PrepareCodeRead { Scope = new() { Repositories = [new RepositoryIdSelector { RepositoryId = f.RepositoryId },
            new RepositoryIdSelector { RepositoryId = extra }, new RepositoryIdSelector { RepositoryId = excluded },
            new RepositoryNameSelector { Name = "unknown/name" }] }, Qualifiers = parsed.Scope };
        await PrepareAsync(f, request); capture.Reset();
        var admitted = await PrepareAsync(f, request); var confirmed = await ConfirmAsync(f, admitted);
        Assert.Equal(f.RepositoryId, Assert.Single(confirmed.Repositories).RepositoryId);
        Assert.All(confirmed.Repositories, x => { Assert.Null(x.BuildId); Assert.Empty(x.Replicas); });
        var selection = Assert.IsType<SelectedSearchScope>(confirmed.Selection);
        Assert.Equal(confirmed.Repositories.Select(x => x.RepositoryId), selection.View.Included.Select(x => x.RepositoryId));
        Assert.Equal(excluded, Assert.Single(selection.View.Excluded).RepositoryId);
        Assert.Equal("owner/excluded", selection.View.Excluded[0].Name);
        Assert.Single(selection.View.Ignored);
        Assert.Equal(context, Assert.Single(selection.Contexts).ContextId);
        Assert.Empty(capture.Commands);
        Assert.Equal(0, capture.TransactionStarts); Assert.Equal(0, capture.TransactionCommits); Assert.Equal(0, capture.TransactionRollbacks);
    }

    // Directory scope selects exactly one authorized repository through preparation and confirmation.
    [Fact]
    public async Task Directory_scope_survives_preparation_and_confirmation()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        await CatalogTestData.AddRepositoryAsync(f.Forge.Identity, external: "other");
        var request = new PrepareCodeRead { Scope = new() { Directory = new() { RepositoryId = f.RepositoryId, Prefix = "src/core" } } };
        var admitted = await PrepareAsync(f, request); var confirmed = await ConfirmAsync(f, admitted);
        Assert.Equal(f.RepositoryId, Assert.Single(confirmed.Repositories).RepositoryId);
        Assert.Equal("src/core", confirmed.Selection!.Directory!.Prefix);
    }

    // Revoked included and excluded repositories disappear from response metadata, current authorized names refresh, and later grants never enter the captured scope.
    [Fact]
    public async Task Confirmation_filters_all_resolved_names_without_adding_new_members()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var kept = await CatalogTestData.AddRepositoryAsync(f.Forge.Identity, external: "kept");
        var excluded = await CatalogTestData.AddRepositoryAsync(f.Forge.Identity, external: "excluded");
        var newlyGranted = await CatalogTestData.AddRepositoryAsync(f.Forge.Identity, external: "new");
        await using (var db = f.Forge.Identity.TenantDb())
        {
            (await db.Memberships.SingleAsync(x => x.ActorId == f.Forge.Identity.Actor, cancellationToken: TestContext.Current.CancellationToken)).Role = MembershipRole.Member;
            db.RepositoryActorGrants.AddRange(new[] { f.RepositoryId, kept, excluded }.Select(id => new RepositoryActorGrant
                { TenantId = f.Tenant, ActorId = f.Forge.Identity.Actor, RepositoryId = id }));
            (await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision++; await db.SaveAuthorityAsync();
        }
        var admitted = await PrepareAsync(f, new() { Scope = new() { ExcludedRepositories = [new RepositoryIdSelector { RepositoryId = excluded }] } });
        await using (var db = f.Forge.Identity.TenantDb())
        await using (var transaction = await db.Database.BeginTransactionAsync(TestContext.Current.CancellationToken))
        {
            await db.RepositoryActorGrants.Where(x => x.RepositoryId != kept).ExecuteDeleteAsync(cancellationToken: TestContext.Current.CancellationToken);
            db.RepositoryActorGrants.Add(new() { TenantId = f.Tenant, ActorId = f.Forge.Identity.Actor, RepositoryId = newlyGranted });
            (await db.Repositories.SingleAsync(x => x.RepositoryId == kept, cancellationToken: TestContext.Current.CancellationToken)).CurrentName = "renamed/kept";
            (await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision++; await db.SaveAuthorityAsync(); await transaction.CommitAsync(TestContext.Current.CancellationToken);
        }
        var confirmed = await ConfirmAsync(f, admitted);
        Assert.True(confirmed.ScopeReduced); Assert.Equal(kept, Assert.Single(confirmed.Repositories).RepositoryId);
        Assert.Equal("renamed/kept", Assert.Single(confirmed.Selection!.View.Included).Name); Assert.Empty(confirmed.Selection.View.Excluded);
        Assert.Equal(2, admitted.Selection!.View.Included.Count); Assert.Single(admitted.Selection.View.Excluded);
        await using (var db = f.Forge.Identity.TenantDb())
        {
            (await db.Memberships.SingleAsync(x => x.ActorId == f.Forge.Identity.Actor, cancellationToken: TestContext.Current.CancellationToken)).Role = MembershipRole.Administrator;
            (await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision++; await db.SaveAuthorityAsync();
        }
        var descendant = await ConfirmAsync(f, confirmed);
        Assert.Equal(kept, Assert.Single(descendant.Selection!.View.Included).RepositoryId); Assert.Empty(descendant.Selection.View.Excluded);
    }

    // Any membership revision change or deletion of a selected owned context rejects the captured selection; unchanged authorization cannot silently refresh its repository set.
    [Theory]
    [InlineData("add")] [InlineData("remove")] [InlineData("delete")]
    public async Task Context_changes_require_a_new_search(string mutation)
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var extra = await CatalogTestData.AddRepositoryAsync(f.Forge.Identity, external: "extra");
        var context = await ContextAsync(f, [f.RepositoryId]);
        var admitted = await PrepareAsync(f, new() { Scope = new() { ContextIds = [context] } });
        await using (var db = f.Forge.Identity.TenantDb())
        {
            if (mutation == "add")
            {
                db.SavedContextRepositories.Add(new() { TenantId = f.Tenant, ContextId = context, RepositoryId = extra });
                await db.SaveAuthorityAsync();
            }
            else
            {
                await db.SavedContextRepositories.Where(x => x.ContextId == context).ExecuteDeleteAsync(cancellationToken: TestContext.Current.CancellationToken);
                if (mutation == "delete") await db.SavedRepositoryContexts.Where(x => x.ContextId == context).ExecuteDeleteAsync(cancellationToken: TestContext.Current.CancellationToken);
                await CatalogTestData.RecordContextChangesAsync(db, f.Tenant, [context], membership: true);
            }
        }
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() => ConfirmAsync(f, admitted))).Code);
        Assert.Equal(f.RepositoryId, Assert.Single(admitted.Repositories).RepositoryId);
    }

    // Strict content identities cannot be mixed with search selection or qualifiers, and contradictory selector forms fail without querying authority.
    [Fact]
    public async Task Strict_pins_and_search_scope_are_distinct_before_database_admission()
    {
        var capture = new DatabaseCommandCapture(); await using var f = await ServingFixture.CreateAsync(TestOperations.Register, gatewayInterceptor: capture);
        // Input validation is measured independently of the routing loader's background SQL. The loader stops once the fixture's changes are
        // installed: a stopped loader never settles changes applied after its stop.
        await f.Forge.WaitForReadStateAsync();
        await f.Forge.GatewayServices.GetRequiredService<Corfedo.Features.Search.State.RoutingStore>().StopAsync(CancellationToken.None);
        capture.Reset();
        foreach (var request in new PrepareCodeRead[]
        {
            new() { RepositoryIds = [f.RepositoryId], Scope = new() },
            new() { RepositoryIds = [f.RepositoryId], Qualifiers = [] },
            new() { Selectors = [], Scope = new() }
        })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () => await f.Forge.GatewayReads.PrepareAsync(request, TestContext.Current.CancellationToken))).Code);
        Assert.Empty(capture.Commands);
    }

    private static async Task<PreparedCodeRead> PrepareAsync(ServingFixture f, PrepareCodeRead request)
    {
        await f.Forge.WaitForReadStateAsync();
        return await f.Forge.GatewayReads.PrepareAsync(request);
    }
    private static async Task<PreparedCodeRead> ConfirmAsync(ServingFixture f, PreparedCodeRead snapshot)
    {
        await f.Forge.WaitForReadStateAsync();
        return await f.Forge.GatewayReads.ConfirmAsync(new ConfirmCodeRead { Snapshot = snapshot, AllowScopeReduction = true });
    }
    private static async Task<Guid> ContextAsync(ServingFixture f, long[] repositories)
    {
        await using var db = f.Forge.Identity.TenantDb(); var id = Guid.NewGuid();
        db.SavedRepositoryContexts.Add(new() { TenantId = f.Tenant, ActorId = f.Forge.Identity.Actor, ContextId = id, Name = "mine" });
        db.SavedContextRepositories.AddRange(repositories.Select(repository => new SavedContextRepository { TenantId = f.Tenant, ContextId = id, RepositoryId = repository }));
        await db.SaveAuthorityAsync(); return id;
    }
}
