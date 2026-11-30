using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Testing.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Tests.Repositories.Names;

[Trait("Category", "Integration")]
public sealed class RepositoryChoicesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Choices list identifiable repositories by canonical name (case-insensitively, then ordinally) and ID, with code read flags, the number
    // of matches and those before each page; a member sees only repositories it can identify, and a cursor continues only its own query.
    [Fact]
    public async Task Choices_search_identifiable_repositories_in_name_order_with_bound_cursors()
    {
        await using var identity = await AccessTestData.AdministratorAsync();
        await using (var tenant = identity.TenantDb())
        {
            var repositories = new[] { "gamma", "alpha", "Alpha", "beta-x", "delta", "hidden" }.Select(x => CatalogTestData.NewRepository(identity.Tenant, x)).ToArray();
            tenant.AddRange(repositories);
            await tenant.SaveChangesAsync(Ct);
            var byName = repositories.ToDictionary(x => x.CurrentName, x => x.RepositoryId);
            tenant.AddRange(
                new RepositoryActorGrant { TenantId = identity.Tenant, ActorId = identity.OtherActor, RepositoryId = byName["corfedo/alpha"], Role = RepositoryRole.Reader },
                new RepositoryActorGrant { TenantId = identity.Tenant, ActorId = identity.OtherActor, RepositoryId = byName["corfedo/Alpha"], Role = RepositoryRole.SecurityReader },
                new RepositoryActorGrant { TenantId = identity.Tenant, ActorId = identity.OtherActor, RepositoryId = byName["corfedo/beta-x"], Role = RepositoryRole.SecurityReader });
            (await tenant.TenantAccessStates.SingleAsync(Ct)).Revision++;
            await tenant.SaveAuthorityAsync();
        }
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register);
        var gateway = transport.LocalCatalog;
        var member = identity.Authority with { ActorId = identity.OtherActor, ContinuityId = Guid.NewGuid() };
        async Task<RepositoryChoice[]> All(InvocationAuthority caller, string? query)
        {
            var choices = new List<RepositoryChoice>(); long? total = null;
            var request = new ListRepositoryChoicesRequest { Query = query, Limit = 2 };
            while (true)
            {
                var page = await gateway.InvokeAsync(request, caller, Ct);
                Assert.True(page.Repositories.Count <= 2);
                Assert.Equal(choices.Count, page.Start);
                Assert.Equal(total ??= page.Total, page.Total);
                choices.AddRange(page.Repositories);
                if (page.NextCursor is null) { Assert.Equal(choices.Count, page.Total); return [.. choices]; }
                Assert.Equal(2, page.Repositories.Count);
                request = request with { Cursor = page.NextCursor };
            }
        }

        var all = await All(identity.Authority, null);
        Assert.Equal(["github.com/corfedo/Alpha", "github.com/corfedo/alpha", "github.com/corfedo/beta-x", "github.com/corfedo/delta",
            "github.com/corfedo/gamma", "github.com/corfedo/hidden"], all.Select(x => x.Name));
        Assert.All(all, x => Assert.Equal(("GitHub", "github.com", true, null, null), (x.Provider, x.ForgeHost, x.CodeReadable, x.IndexedRef, x.Commit)));
        Assert.Equal(["github.com/corfedo/Alpha", "github.com/corfedo/alpha"], (await All(identity.Authority, "ALPHA")).Select(x => x.Name));
        Assert.Equal(["github.com/corfedo/beta-x"], (await All(identity.Authority, "A-X")).Select(x => x.Name));
        Assert.Empty(await All(identity.Authority, "corfedo/zzz"));

        Assert.Equal([("github.com/corfedo/Alpha", false), ("github.com/corfedo/alpha", true), ("github.com/corfedo/beta-x", false)],
            (await All(member, "")).Select(x => (x.Name, x.CodeReadable)));
        Assert.Empty(await All(member, "gamma"));

        var first = await gateway.InvokeAsync(new ListRepositoryChoicesRequest { Query = "a", Limit = 1 }, identity.Authority, Ct);
        Assert.NotNull(first.NextCursor);
        foreach (var request in new[] { new ListRepositoryChoicesRequest { Query = "b", Cursor = first.NextCursor }, new ListRepositoryChoicesRequest { Cursor = first.NextCursor },
            new ListRepositoryChoicesRequest { Query = "a", Cursor = "not-a-cursor" }, new ListRepositoryChoicesRequest { Limit = 0 },
            new ListRepositoryChoicesRequest { Query = "a\nb" } })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(request, identity.Authority, Ct))).Code);
    }

    // A code-readable repository with a serving build has that build's ref and commit.
    [Fact]
    public async Task A_served_repository_has_its_serving_build_ref_and_commit()
    {
        await using var f = await SearchWorld.CallFixture.CreateAsync(TestOperations.Register);
        string commit;
        await using (var db = f.Serving.Forge.Identity.TenantDb())
            commit = await (from publication in db.RepositoryPublications
                            join build in db.IndexBuilds on publication.ServingBuildId equals build.BuildId
                            where publication.RepositoryId == f.Serving.RepositoryId
                            select build.PinnedCommit).SingleAsync(Ct);

        var page = await f.Serving.Forge.Gateway(false).InvokeAsync(new ListRepositoryChoicesRequest(), f.Authority, Ct);
        var choice = Assert.Single(page.Repositories, x => x.RepositoryId == f.Serving.RepositoryId);
        Assert.Equal((true, "HEAD", commit), (choice.CodeReadable, choice.IndexedRef, choice.Commit));
    }

    // The indexed ref, commit and commit date are repository details: a caller without code read, such as a connection granted only
    // dependency read, sees them too.
    [Fact]
    public async Task A_caller_without_code_read_sees_the_serving_build_ref_and_commit()
    {
        await using var f = await SearchWorld.CallFixture.CreateAsync(TestOperations.Register);
        IndexBuild serving;
        await using (var db = f.Serving.Forge.Identity.TenantDb())
            serving = await (from publication in db.RepositoryPublications
                             join build in db.IndexBuilds on publication.ServingBuildId equals build.BuildId
                             where publication.RepositoryId == f.Serving.RepositoryId
                             select build).AsNoTracking().SingleAsync(Ct);
        var dependencies = f.Authority with
        {
            Permissions = f.Authority.Permissions with { Repository = RepositoryPermissions.MetadataRead | RepositoryPermissions.DependenciesRead }
        };

        var page = await f.Serving.Forge.Gateway(false).InvokeAsync(new ListRepositoryChoicesRequest(), dependencies, Ct);
        var choice = Assert.Single(page.Repositories, x => x.RepositoryId == f.Serving.RepositoryId);
        Assert.Equal((false, "HEAD", serving.PinnedCommit, serving.CommittedAt), (choice.CodeReadable, choice.IndexedRef, choice.Commit, choice.CommittedAt));
    }

    // With a permission, the pages hold and the total counts only repositories the caller holds it on: a member's code read covers its
    // Reader repositories, its security read also its SecurityReader ones, and a connection without security read has none.
    [Fact]
    public async Task Choices_by_permission_page_and_count_only_repositories_with_that_permission()
    {
        await using var identity = await AccessTestData.AdministratorAsync();
        await using (var tenant = identity.TenantDb())
        {
            var repositories = new[] { "a", "b", "c", "d", "e", "f" }.Select(x => CatalogTestData.NewRepository(identity.Tenant, x)).ToArray();
            tenant.AddRange(repositories);
            await tenant.SaveChangesAsync(Ct);
            tenant.AddRange(repositories.Select((x, i) => new RepositoryActorGrant { TenantId = identity.Tenant, ActorId = identity.OtherActor,
                RepositoryId = x.RepositoryId, Role = i % 2 == 0 ? RepositoryRole.SecurityReader : RepositoryRole.Reader }));
            (await tenant.TenantAccessStates.SingleAsync(Ct)).Revision++;
            await tenant.SaveAuthorityAsync();
        }
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register);
        var gateway = transport.LocalCatalog;
        var member = identity.Authority with { ActorId = identity.OtherActor, ContinuityId = Guid.NewGuid() };
        var code = member with
        {
            Permissions = member.Permissions with { Repository = RepositoryPermissions.MetadataRead | RepositoryPermissions.CodeRead }
        };
        async Task<(string[] Names, long Total)> All(InvocationAuthority caller, RepositoryPermissions permission)
        {
            var names = new List<string>(); long? total = null;
            var request = new ListRepositoryChoicesRequest { Permission = permission, Limit = 2 };
            while (true)
            {
                var page = await gateway.InvokeAsync(request, caller, Ct);
                Assert.Equal(total ??= page.Total, page.Total);
                names.AddRange(page.Repositories.Select(x => x.Name["github.com/corfedo/".Length..]));
                if (page.NextCursor is null) return ([.. names], page.Total);
                Assert.Equal(2, page.Repositories.Count);
                request = request with { Cursor = page.NextCursor };
            }
        }

        var readable = await All(member, RepositoryPermissions.CodeRead);
        Assert.Equal(["b", "d", "f"], readable.Names);
        Assert.Equal(3, readable.Total);
        Assert.Equal(["a", "b", "c", "d", "e", "f"], (await All(member, RepositoryPermissions.SecurityRead)).Names);
        Assert.Equal(["a", "b", "c", "d", "e", "f"], (await All(code, RepositoryPermissions.MetadataRead)).Names);
        var hidden = await All(code, RepositoryPermissions.SecurityRead);
        Assert.Empty(hidden.Names);
        Assert.Equal(0, hidden.Total);

        var first = await gateway.InvokeAsync(new ListRepositoryChoicesRequest { Limit = 2 }, member, Ct);
        foreach (var request in new[] { new ListRepositoryChoicesRequest { Permission = RepositoryPermissions.SecurityRead, Cursor = first.NextCursor },
            new ListRepositoryChoicesRequest { Permission = RepositoryPermissions.SecurityWrite } })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(request, member, Ct))).Code);
    }
}
