using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.System;
using Corfedo.Data.Execution;
using Corfedo.Identity.ClientConnections;
using Corfedo.Testing.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.Tests.ClientConnections;

[Trait("Category", "Integration")]
public sealed class RemoveRepositoryFromClientConnectionsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_deleted_repository_leaves_every_selection_and_each_changed_connection_is_announced_once()
    {
        await using var f = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var deleted = await CatalogTestData.AddRepositoryAsync(f.Identity, external: "deleted");
        var kept = await CatalogTestData.AddRepositoryAsync(f.Identity, external: "kept");
        var both = await ClientConnectionSeed.ConnectionAsync(f.Identity, f.Identity.Actor, repositories: [deleted, kept]);
        var only = await ClientConnectionSeed.ConnectionAsync(f.Identity, f.Identity.Actor, repositories: [deleted]);
        var other = await ClientConnectionSeed.ConnectionAsync(f.Identity, f.Identity.Actor, repositories: [kept]);
        var request = new RemoveRepositoryFromClientConnections { TenantId = f.Identity.Tenant, RepositoryId = deleted };

        Assert.True(await HandleAsync(f, request));
        await using (var check = f.Identity.TenantDb())
        {
            var selections = await check.ClientConnectionRepositories.OrderBy(x => x.ClientConnectionId).Select(x => new { x.ClientConnectionId, x.RepositoryId })
                .ToArrayAsync(Ct);
            Assert.Equal(new[] { (both.ConnectionId, kept), (other.ConnectionId, kept) }.OrderBy(x => x.Item1),
                selections.Select(x => (x.ClientConnectionId, x.RepositoryId)));
        }
        Assert.Equal(new[] { both.ConnectionId.ToString("D"), only.ConnectionId.ToString("D") }.Order(StringComparer.Ordinal),
            (await AnnouncedAsync(f)).Order(StringComparer.Ordinal));

        // A redelivered event finds nothing to remove and announces nothing.
        Assert.False(await HandleAsync(f, request));
        Assert.Equal(2, (await AnnouncedAsync(f)).Length);
    }

    private static async Task<string?[]> AnnouncedAsync(ForgeTestFixture f)
    {
        await using var db = f.Identity.SystemDb();
        return await db.ChangeFeed.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).Where(x => x.Kind == ChangeKind.ClientConnection)
            .Select(x => x.Key).ToArrayAsync(Ct);
    }

    // The operation runs bound to the event's tenant, as the subscriber invokes it.
    private static async Task<bool> HandleAsync(ForgeTestFixture f, RemoveRepositoryFromClientConnections request)
    {
        await using var db = new CorfedoDbContext(ProductDatabaseOptions.Create(f.Identity.Database.ConnectionString),
            new() { Kind = DatabaseAccessKind.System, TenantId = request.TenantId });
        return await new RemoveRepositoryFromClientConnectionsHandler(db).Handle(request, Ct);
    }
}
