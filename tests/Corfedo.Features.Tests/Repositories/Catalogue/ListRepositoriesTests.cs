using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Data.Execution;
using Corfedo.Features.Search.Scope;
using Corfedo.Features.Fleet;
using Corfedo.Features.Search;
using Corfedo.Runtime.Authorization;
using Corfedo.Runtime.Paging;
using Corfedo.Testing.Catalog;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Tests.Repositories.Catalogue;

[Trait("Category", "Integration")]
public sealed class ListRepositoriesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Every actor, ceiling and selection gets the pages, permissions and serving revisions of the transactional listing query.
    [Fact]
    public async Task Pages_equal_the_transactional_listing()
    {
        await using var identity = await AccessTestData.AdministratorAsync();
        var world = await SeedAsync(identity);
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register);
        var gateway = transport.LocalCatalog;
        var selections = new[] { ResourceKindSelection.All,
            new ResourceKindSelection { Mode = ResourceSelectionMode.Only, Ids = [world.Repositories[0], world.Repositories[2], world.Repositories[5], 999_999] } };
        var ceilings = new[] { RepositoryPermissions.ActiveAll, RepositoryPermissions.MetadataRead | RepositoryPermissions.CodeRead, RepositoryPermissions.MetadataRead };
        var listed = 0;
        foreach (var actor in world.Actors)
            foreach (var selection in selections)
                foreach (var ceiling in ceilings)
                {
                    var caller = identity.Authority with { ActorId = actor, ContinuityId = Guid.NewGuid(),
                        Selection = new() { Repositories = selection },
                        Permissions = identity.Authority.Permissions with { Repository = ceiling } };
                    if (world.Denied.Contains(actor))
                    {
                        Assert.Empty((await ReferenceAsync(identity, caller, new())).Repositories);
                        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(new ListRepositoriesRequest(), caller, Ct))).Code);
                        continue;
                    }
                    var request = new ListRepositoriesRequest { Limit = 2 };
                    do
                    {
                        var expected = await ReferenceAsync(identity, caller, request);
                        var actual = await gateway.InvokeAsync(request, caller, Ct);
                        Assert.Equal(expected.Repositories, actual.Repositories);
                        Assert.Equal(expected.NextCursor, actual.NextCursor);
                        listed += actual.Repositories.Count;
                        request = request with { Cursor = actual.NextCursor };
                    } while (request.Cursor is not null);
                }
        Assert.True(listed > 0);
        // The fixture lists a serving revision, a repository without one and a grant-only repository.
        var all = await gateway.InvokeAsync(new ListRepositoriesRequest { Limit = 100 }, identity.Authority, Ct);
        Assert.Equal(world.Repositories.Take(world.Repositories.Length - 1), all.Repositories.Select(x => x.RepositoryId));
        Assert.Equal((new string('a', 40), (DateTimeOffset?)Committed), (all.Repositories[0].Revision, all.Repositories[0].CommittedAt));
        Assert.Equal(((string?)null, (DateTimeOffset?)null), (all.Repositories[1].Revision, all.Repositories[1].CommittedAt));
        Assert.Equal("github.com/corfedo/r0", all.Repositories[0].Name);
        var member = await gateway.InvokeAsync(new ListRepositoriesRequest { Limit = 100 }, identity.Authority with { ActorId = identity.OtherActor, ContinuityId = Guid.NewGuid() }, Ct);
        Assert.Equal([world.Repositories[0], world.Repositories[1]], member.Repositories.Select(x => x.RepositoryId));
    }

    // A warm listing issues no commands or transactions. Renames and publications reach later pages through background refreshes only.
    [Fact]
    public async Task Warm_listing_issues_no_commands_and_follows_catalogue_and_routing_changes()
    {
        await using var identity = await AccessTestData.AdministratorAsync();
        var world = await SeedAsync(identity);
        var capture = new DatabaseCommandCapture(); var connection = await identity.Database.CreateRuntimeConnectionAsync();
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register, connectionOverride: connection, interceptor: capture);
        var gateway = transport.LocalCatalog;
        var request = new ListRepositoriesRequest { Limit = 100 };
        await gateway.InvokeAsync(request, identity.Authority, Ct);
        capture.ScopeToRequests(); capture.Reset();
        Assert.Equal(world.Repositories.Length - 1, (await gateway.InvokeAsync(request, identity.Authority, Ct)).Repositories.Count);
        Assert.Empty(capture.Commands);
        Assert.Equal(0, capture.TransactionStarts);

        var commit = new string('c', 40);
        capture.Reset();
        await using (var db = identity.TenantDb())
        {
            (await db.Repositories.SingleAsync(x => x.RepositoryId == world.Repositories[0], Ct)).CurrentName = "corfedo/renamed";
            var build = Build(identity, world.Repositories[1], commit); db.Add(build);
            await db.SaveAuthorityAsync();
            db.Add(new RepositoryPublication { TenantId = identity.Tenant, RepositoryId = world.Repositories[1], TargetBuildId = build.BuildId, ServingBuildId = build.BuildId,
                ServingCommittedAt = build.CommittedAt });
            await FleetTransitions.AdvanceRoutingAsync(db, identity.Tenant, world.Repositories[1], Ct);
            await db.SaveChangesAsync(Ct);
        }
        await transport.WaitForFeedAsync(identity);
        await Corfedo.Testing.Processes.Eventual.UntilAsync(async () =>
        {
            var page = await gateway.InvokeAsync(request, identity.Authority, Ct);
            return page.Repositories[0].Name == "github.com/corfedo/renamed" && page.Repositories[1].Revision == commit;
        }, "renamed and published repositories listed");
        Assert.Empty(capture.Commands);
        Assert.NotEmpty(capture.BackgroundCommands);
    }

    // The listing query the in-memory listing must equal: permissions over active repositories, the serving build's commit and repository ID order.
    private static async Task<ListRepositoriesResponse> ReferenceAsync(IdentityFixture identity, InvocationAuthority caller, ListRepositoriesRequest request)
    {
        await using var db = new CorfedoDbContext(ProductDatabaseOptions.Create(identity.Database.ConnectionString),
            new() { Kind = DatabaseAccessKind.Tenant, TenantId = identity.Tenant, ActorId = caller.ActorId });
        var delegated = caller.Permissions.Repository;
        var required = RepositoryPermissions.MetadataRead;
        var all = caller.Selection.Repositories.Mode == ResourceSelectionMode.All;
        var ids = caller.Selection.Repositories.Ids.ToArray();
        var after = KeysetPosition<long>.ReadUnkeyed(request.Cursor, "catalog-repositories", "")?.Id;
        var rows = await (from allowed in ProductAccessQueries.Repositories(db, identity.Tenant, caller.ActorId)
            where ((long)allowed.Permissions & (long)delegated & (long)required) == (long)required && (all || ids.Contains(allowed.RepositoryId))
            join repository in db.Repositories.AsNoTracking() on allowed.RepositoryId equals repository.RepositoryId
            join publication in db.RepositoryPublications.AsNoTracking() on repository.RepositoryId equals publication.RepositoryId into publications
            from publication in publications.DefaultIfEmpty()
            join build in db.IndexBuilds.AsNoTracking() on new { RepositoryId = (long?)publication.RepositoryId, BuildId = publication.ServingBuildId }
                equals new { RepositoryId = (long?)build.RepositoryId, BuildId = (Guid?)build.BuildId } into builds
            from build in builds.DefaultIfEmpty()
            where after == null || allowed.RepositoryId > after
            orderby allowed.RepositoryId
            select new { allowed.RepositoryId, Permissions = (RepositoryPermissions)((long)allowed.Permissions & (long)delegated), repository.ForgeOrigin,
                repository.CurrentName, Revision = build == null ? null : build.PinnedCommit, CommittedAt = build == null ? null : build.CommittedAt })
            .Take(request.Limit + 1).ToArrayAsync(Ct);
        return new() { Repositories = rows.Take(request.Limit).Select(x => new RepositoryListing { RepositoryId = x.RepositoryId,
                Name = RepositoryScopeResolution.CanonicalName(x.ForgeOrigin, x.CurrentName), Revision = x.Revision, CommittedAt = x.CommittedAt,
                Permissions = x.Permissions }).ToArray(),
            NextCursor = rows.Length > request.Limit ? KeysetPosition<long>.WriteUnkeyed(rows[request.Limit - 1].RepositoryId, "catalog-repositories", "") : null };
    }

    // Administrator, member with direct grants, group member with direct and group grants, service account with a tenant role, and denied actors.
    private static async Task<SeededListing> SeedAsync(IdentityFixture identity)
    {
        var (grouped, service, suspended, disabled) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (readers, services) = (Guid.NewGuid(), Guid.NewGuid());
        await using (var db = identity.SystemDb())
        {
            db.AddRange(new Actor { ActorId = grouped }, new Actor { ActorId = service, Kind = ActorKind.ServiceAccount },
                new Actor { ActorId = suspended }, new Actor { ActorId = disabled, State = ActorState.Disabled });
            await db.SaveChangesAsync(Ct);
        }
        await using var tenant = identity.TenantDb();
        var repositories = Enumerable.Range(0, 7).Select(i => CatalogTestData.NewRepository(identity.Tenant, "r" + i)).ToArray();
        repositories[6].Lifecycle = RepositoryLifecycle.Deleting;
        tenant.AddRange(repositories);
        await tenant.SaveAuthorityAsync();
        var r = repositories.Select(x => x.RepositoryId).ToArray();
        tenant.AddRange(
            new TenantMembership { TenantId = identity.Tenant, ActorId = grouped },
            new TenantMembership { TenantId = identity.Tenant, ActorId = service },
            new TenantMembership { TenantId = identity.Tenant, ActorId = suspended, State = MembershipState.Suspended },
            new TenantMembership { TenantId = identity.Tenant, ActorId = disabled },
            new Group { TenantId = identity.Tenant, GroupId = readers, Name = "readers" },
            new Group { TenantId = identity.Tenant, GroupId = services, Name = "services" },
            new GroupMember { TenantId = identity.Tenant, GroupId = readers, ActorId = grouped },
            new GroupMember { TenantId = identity.Tenant, GroupId = services, ActorId = service },
            new TenantGroupGrant { TenantId = identity.Tenant, GroupId = services, Role = TenantRole.RepositoryReader },
            new RepositoryActorGrant { TenantId = identity.Tenant, ActorId = identity.OtherActor, RepositoryId = r[0], Role = RepositoryRole.Reader },
            new RepositoryActorGrant { TenantId = identity.Tenant, ActorId = identity.OtherActor, RepositoryId = r[1], Role = RepositoryRole.Admin },
            new RepositoryActorGrant { TenantId = identity.Tenant, ActorId = identity.OtherActor, RepositoryId = r[6], Role = RepositoryRole.Admin },
            new RepositoryActorGrant { TenantId = identity.Tenant, ActorId = grouped, RepositoryId = r[2], Role = RepositoryRole.Reader },
            new RepositoryActorGrant { TenantId = identity.Tenant, ActorId = suspended, RepositoryId = r[0], Role = RepositoryRole.Admin },
            new RepositoryGroupGrant { TenantId = identity.Tenant, GroupId = readers, RepositoryId = r[2], Role = RepositoryRole.Maintainer },
            new RepositoryGroupGrant { TenantId = identity.Tenant, GroupId = readers, RepositoryId = r[4], Role = RepositoryRole.Reader });
        var serving = Build(identity, r[0], new string('a', 40));
        var replaced = Build(identity, r[2], new string('b', 40));
        var current = Build(identity, r[2], new string('d', 40), 2);
        tenant.AddRange(serving, replaced, current);
        await tenant.SaveChangesAsync(Ct);
        // r1 has no serving build; r2 serves its current build and retains the previous one.
        tenant.AddRange(new RepositoryPublication { TenantId = identity.Tenant, RepositoryId = r[0], TargetBuildId = serving.BuildId, ServingBuildId = serving.BuildId,
                ServingCommittedAt = serving.CommittedAt },
            new RepositoryPublication { TenantId = identity.Tenant, RepositoryId = r[2], TargetBuildId = current.BuildId, ServingBuildId = current.BuildId,
                ServingCommittedAt = current.CommittedAt,
                RetainedBuildId = replaced.BuildId, RetainUntil = DateTimeOffset.UtcNow.AddHours(1) });
        (await tenant.TenantAccessStates.SingleAsync(Ct)).Revision++;
        await tenant.SaveAuthorityAsync();
        return new() { Repositories = r, Actors = [identity.Actor, identity.OtherActor, grouped, service, suspended, disabled], Denied = [suspended, disabled] };
    }

    private static IndexBuild Build(IdentityFixture identity, long repository, string commit, long generation = 1) => new()
    {
        TenantId = identity.Tenant, RepositoryId = repository, BuildId = Guid.NewGuid(), Generation = generation, ConfigurationRevision = 1,
        SettingsHash = new byte[32], WorkspaceInputsHash = new byte[32], PolicyHash = new byte[32], PolicyRevision = 1, ArtifactFormat = 1, PinnedCommit = commit, RequestIdempotencyKey = Guid.NewGuid(),
        RequestedBy = identity.Actor, RequestedAt = DateTimeOffset.UtcNow, State = IndexBuildState.Accepted, AcceptedManifestHash = new byte[32], CommittedAt = Committed
    };
    private static readonly DateTimeOffset Committed = new(2026, 10, 20, 12, 32, 5, TimeSpan.Zero);

    private sealed record SeededListing
    {
        public required long[] Repositories { get; init; }
        public required Guid[] Actors { get; init; }
        public required Guid[] Denied { get; init; }
    }
}
