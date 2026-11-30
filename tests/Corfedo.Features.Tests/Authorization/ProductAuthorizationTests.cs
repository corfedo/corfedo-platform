using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Execution;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Access.Members;
using Corfedo.Runtime.Authorization;
using Corfedo.Testing.Catalog;
using Corfedo.Testing.Execution;
using Corfedo.Testing.Identity;
using Corfedo.Runtime.Execution;
using Microsoft.EntityFrameworkCore;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Access;

namespace Corfedo.Features.Tests.Authorization;

[Trait("Category", "Integration")]
public sealed class ProductAuthorizationTests
{
    [Fact]
    public async Task Direct_workload_needs_only_product_rows_and_no_credential_queries()
    {
        await using var identity = await IdentityFixture.CreateAsync();
        var repository = await CatalogTestData.AddRepositoryAsync(identity);
        await using (var db = identity.SystemDb())
        {
            await db.AuthenticationSessions.ExecuteDeleteAsync(cancellationToken: TestContext.Current.CancellationToken);
            await db.TenantSignInConnections.IgnoreQueryFilters().ExecuteDeleteAsync(cancellationToken: TestContext.Current.CancellationToken);
            await db.SignInConnectionRevisions.IgnoreQueryFilters().ExecuteDeleteAsync(cancellationToken: TestContext.Current.CancellationToken);
            await db.SignInConnections.IgnoreQueryFilters().ExecuteDeleteAsync(cancellationToken: TestContext.Current.CancellationToken);
            db.RepositoryActorGrants.Add(new() { TenantId = identity.Tenant, ActorId = identity.Actor, RepositoryId = repository, Role = RepositoryRole.Reader });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var commands = new Corfedo.Testing.Postgres.DatabaseCommandCapture();
        var connection = await identity.Database.CreateRuntimeConnectionAsync();
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register, channel: InvocationChannel.Api, connectionOverride: connection,
            interceptor: commands);
        var caller = identity.Authority with { Provenance = new() { Channel = InvocationChannel.Api, Origin = InvocationChannel.Api, CorrelationId = Guid.NewGuid() } };
        var page = await transport.LocalCatalog.InvokeAsync(new ListRepositoriesRequest(), caller, TestContext.Current.CancellationToken);
        Assert.Equal(repository, Assert.Single(page.Repositories).RepositoryId);
        Assert.NotEmpty(commands.Commands);
        Assert.All(commands.Commands, sql =>
        {
            foreach (var forbidden in new[] { "identity.sessions", "oidc_connections", "oauth.", "browser_tickets" })
                Assert.DoesNotContain(forbidden, sql, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task Base_repository_reader_is_not_granted_to_service_accounts()
    {
        await using var identity = await IdentityFixture.CreateAsync(ActorKind.ServiceAccount);
        await CatalogTestData.AddRepositoryAsync(identity);
        await using (var db = identity.TenantDb())
        {
            (await db.Tenants.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).BaseRepositoryRole = BaseRepositoryRole.Reader;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register);
        Assert.Empty((await transport.LocalCatalog.InvokeAsync(new ListRepositoriesRequest(), identity.Authority, TestContext.Current.CancellationToken)).Repositories);
    }

    [Fact]
    public async Task Administrator_delegation_cannot_write_index_configuration_without_IndexingWrite()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var request = await fixture.CreateBuildRequestAsync();
        var caller = fixture.Identity.Authority with { Permissions = new() { Repository = RepositoryPermissions.CodeRead } };
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => fixture.Gateway(false)
            .InvokeAsync(request, caller, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => fixture.Gateway(false)
            .InvokeAsync(new UpdateIndexConfigurationRequest { RepositoryId = request.RepositoryId, ExpectedRevision = 1,
                RefSelector = "HEAD", Settings = new() }, caller, TestContext.Current.CancellationToken).AsTask())).Code);
        await using var db = fixture.Identity.TenantDb();
        Assert.Empty(await db.IndexBuilds.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, (await db.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).DesiredGeneration);
    }

    [Fact]
    public async Task Access_manager_cannot_promote_an_administrator()
    {
        await using var identity = await IdentityFixture.CreateAsync();
        await using (var db = identity.TenantDb())
        {
            db.ActorGrants.Add(new() { TenantId = identity.Tenant, ActorId = identity.Actor, Role = TenantRole.AccessManager });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register);
        var gateway = transport.Local;
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new ChangeMembershipRequest()
        { ActorId = identity.Actor, Role = Corfedo.Contracts.Access.AccessMemberRole.Administrator,
            State = Corfedo.Contracts.Access.AccessMemberState.Active, ExpectedAccessRevision = 1 }, identity.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        await using var check = identity.TenantDb();
        Assert.Equal(MembershipRole.Member, (await check.Memberships.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Role);
        Assert.Empty(await check.AuditEvents.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Selection_intersects_entitlements_in_SQL_before_pagination()
    {
        await using var identity = await IdentityFixture.CreateAsync();
        var a = await CatalogTestData.AddRepositoryAsync(identity);
        var b = await CatalogTestData.AddRepositoryAsync(identity, external: "43");
        var c = await CatalogTestData.AddRepositoryAsync(identity, external: "44");
        await using (var db = identity.TenantDb())
        {
            foreach (var id in new[] { a, b })
                db.RepositoryActorGrants.Add(new() { TenantId = identity.Tenant, ActorId = identity.Actor, RepositoryId = id, Role = RepositoryRole.Reader });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register);
        var gateway = transport.LocalCatalog;
        var caller = identity.Authority with { Permissions = new() { Repository = RepositoryPermissions.MetadataRead },
            Selection = new() { Repositories = new() { Mode = ResourceSelectionMode.Only, Ids = [b, c] } } };
        var page = await gateway.InvokeAsync(new ListRepositoriesRequest { Limit = 1 }, caller, TestContext.Current.CancellationToken);
        Assert.Equal(b, Assert.Single(page.Repositories).RepositoryId);
        Assert.Null(page.NextCursor);
        Assert.Equal(RepositoryPermissions.MetadataRead, page.Repositories[0].Permissions);
        var empty = caller with { Selection = caller.Selection with { Repositories = new() { Mode = ResourceSelectionMode.Only, Ids = [] } } };
        Assert.Empty((await gateway.InvokeAsync(new ListRepositoriesRequest(), empty, TestContext.Current.CancellationToken)).Repositories);
    }

    // Grants alone can cover the tenant: a direct grant on one active repository, a group grant on the other, none on an inactive one.
    [Fact]
    public async Task Covers_all_repositories_through_grants_only_with_an_unrestricted_ceiling()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var identity = await IdentityFixture.CreateAsync();
        var direct = await CatalogTestData.AddRepositoryAsync(identity);
        var grouped = await CatalogTestData.AddRepositoryAsync(identity, external: "43");
        var deleting = await CatalogTestData.AddRepositoryAsync(identity, external: "44");
        await using (var db = identity.TenantDb())
        {
            db.RepositoryActorGrants.Add(new() { TenantId = identity.Tenant, ActorId = identity.Actor, RepositoryId = direct, Role = RepositoryRole.Reader });
            db.RepositoryGroupGrants.Add(new() { TenantId = identity.Tenant, GroupId = identity.Group, RepositoryId = grouped, Role = RepositoryRole.SecurityReader });
            (await db.Repositories.SingleAsync(x => x.RepositoryId == deleting, ct)).Lifecycle = RepositoryLifecycle.Deleting;
            await db.SaveChangesAsync(ct);
        }
        await using var read = identity.TenantDb();
        async Task<bool> CoversAsync(RepositoryPermissions required, InvocationAuthority? caller = null)
        {
            var operation = new OperationAccess();
            return await new CurrentAuthorization(read, ActorOperation.Context(caller ?? identity.Authority), operation).CoversAllRepositoriesAsync(required, ct);
        }
        Assert.True(await CoversAsync(RepositoryPermissions.MetadataRead | RepositoryPermissions.SecurityRead));
        // Reader on the first repository lacks SecurityWrite; SecurityReader on the second lacks CodeRead.
        Assert.False(await CoversAsync(RepositoryPermissions.SecurityWrite));
        Assert.False(await CoversAsync(RepositoryPermissions.CodeRead));
        Assert.False(await CoversAsync(RepositoryPermissions.MetadataRead, identity.Authority with
            { Selection = new() { Repositories = new() { Mode = ResourceSelectionMode.Only, Ids = [direct, grouped] } } }));
        Assert.False(await CoversAsync(RepositoryPermissions.SecurityRead, identity.Authority with { Permissions = new() { Repository = RepositoryPermissions.MetadataRead } }));
    }

    [Fact]
    public async Task Product_permission_projection_executes_in_PostgreSQL()
    {
        await using var identity = await IdentityFixture.CreateAsync();
        await using var db = identity.TenantDb();
        var result = await ProductAccessQueries.Members(db, identity.Tenant, identity.Actor).SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(TenantPermissions.SearchHistoryRead | TenantPermissions.SearchHistoryWrite | TenantPermissions.AiInvoke
            | TenantPermissions.SavedContextsRead | TenantPermissions.SavedContextsWrite | TenantPermissions.ConversationsRead | TenantPermissions.ConversationsWrite, result.TenantPermissions);
    }

    // The compiled tenant check and the composable member projection agree on entitlements, ceilings and admission.
    [Theory]
    [InlineData("member")] [InlineData("administrator")] [InlineData("access-manager")] [InlineData("group-repository-administrator")]
    [InlineData("repository-reader")] [InlineData("security-manager")] [InlineData("ai-administrator")] [InlineData("group-ai-administrator")]
    [InlineData("group-integration-administrator")] [InlineData("group-audit-reader")]
    [InlineData("suspended-membership")] [InlineData("disabled-actor")] [InlineData("suspended-tenant")] [InlineData("single-tenant")]
    [InlineData("managed-active")] [InlineData("managed-inactive")] [InlineData("managed-deleted")] [InlineData("managed-inactive-suspended")]
    [InlineData("required-provisioned")]
    [InlineData("required-not-provisioned")] [InlineData("required-other-population")] [InlineData("syncing-not-provisioned")]
    public async Task Compiled_tenant_check_matches_the_member_projection(string state)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var identity = await IdentityFixture.CreateAsync();
        var tenant = state == "single-tenant" ? identity.OtherTenant : identity.Tenant;
        await using (var db = identity.SystemDb())
        {
            switch (state)
            {
                case "administrator": (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenant, ct)).Role = MembershipRole.Administrator; break;
                case "access-manager": db.ActorGrants.Add(new() { TenantId = tenant, ActorId = identity.Actor, Role = TenantRole.AccessManager }); break;
                case "group-repository-administrator":
                    db.GroupGrants.Add(new() { TenantId = tenant, GroupId = identity.Group, Role = TenantRole.RepositoryAdministrator }); break;
                case "repository-reader": db.ActorGrants.Add(new() { TenantId = tenant, ActorId = identity.Actor, Role = TenantRole.RepositoryReader }); break;
                case "security-manager": db.ActorGrants.Add(new() { TenantId = tenant, ActorId = identity.Actor, Role = TenantRole.SecurityManager }); break;
                case "ai-administrator": db.ActorGrants.Add(new() { TenantId = tenant, ActorId = identity.Actor, Role = TenantRole.AiAdministrator }); break;
                case "group-ai-administrator": db.GroupGrants.Add(new() { TenantId = tenant, GroupId = identity.Group, Role = TenantRole.AiAdministrator }); break;
                case "group-audit-reader": db.GroupGrants.Add(new() { TenantId = tenant, GroupId = identity.Group, Role = TenantRole.AuditReader }); break;
                case "group-integration-administrator":
                    db.GroupGrants.Add(new() { TenantId = tenant, GroupId = identity.Group, Role = TenantRole.IntegrationAdministrator }); break;
                case "suspended-membership": (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenant, ct)).State = MembershipState.Suspended; break;
                case "disabled-actor": (await db.Actors.IgnoreQueryFilters().SingleAsync(x => x.ActorId == identity.Actor, ct)).State = ActorState.Disabled; break;
                case "suspended-tenant": (await db.Tenants.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenant, ct)).State = TenantState.Suspended; break;
                case "single-tenant": (await db.Installations.SingleAsync(ct)).SingleTenant = true; break;
                case "managed-active" or "managed-inactive" or "managed-deleted" or "managed-inactive-suspended":
                    var managing = AddDirectory(db, identity, ScimDirectoryState.Syncing);
                    db.ScimDirectoryUsers.Add(DirectoryUser(identity, managing, active: state is not ("managed-inactive" or "managed-inactive-suspended"),
                        deleted: state == "managed-deleted"));
                    var managed = await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenant, ct);
                    managed.SourceDirectoryId = managing;
                    if (state == "managed-inactive-suspended") managed.State = MembershipState.Suspended;
                    break;
                case "required-provisioned" or "required-not-provisioned" or "required-other-population" or "syncing-not-provisioned":
                    var covering = AddDirectory(db, identity, state == "syncing-not-provisioned" ? ScimDirectoryState.Syncing : ScimDirectoryState.Required);
                    db.ExternalIdentities.Add(new() { ActorId = identity.Actor, Issuer = state == "required-other-population" ? "https://contractors.example.test"
                        : IdentityFixture.Issuer, Subject = "covered" });
                    if (state == "required-provisioned") db.ScimDirectoryUsers.Add(DirectoryUser(identity, covering, active: true, deleted: false));
                    break;
            }
            await db.SaveChangesAsync(ct);
        }
        await using var read = identity.TenantDb(tenant);
        var member = await ProductAccessQueries.Members(read, tenant, identity.Actor).SingleOrDefaultAsync(ct);
        var denied = state is "suspended-membership" or "disabled-actor" or "suspended-tenant" or "single-tenant";
        var directoryDenied = state is "managed-inactive" or "managed-deleted" or "managed-inactive-suspended" or "required-not-provisioned";
        Assert.Equal(denied || directoryDenied, member is null);
        var standing = state switch
        {
            "managed-inactive" or "managed-deleted" or "managed-inactive-suspended" => DirectoryStanding.Deactivated,
            "required-not-provisioned" => DirectoryStanding.NotProvisioned,
            _ => DirectoryStanding.Permitted
        };
        Assert.Equal(standing, await ProductAccessQueries.DirectoryStandingAsync(read, tenant, identity.Actor, ct));
        // The workspaces the directories permit are a cross-workspace read, which a context bound to a workspace refuses. A context bound
        // to none, as sign-in uses, answers both forms for the named workspace.
        Assert.Throws<InvalidOperationException>(() => ProductAccessQueries.DirectoryPermittedTenants(read, identity.Actor));
        await using (var unbound = new CorfedoDbContext(ProductDatabaseOptions.Create(identity.Database.ConnectionString), new() { Kind = DatabaseAccessKind.Identity }))
        {
            Assert.Equal(standing, await ProductAccessQueries.DirectoryStandingAsync(unbound, tenant, identity.Actor, ct));
            Assert.Equal(!directoryDenied, await ProductAccessQueries.DirectoryPermittedTenants(unbound, identity.Actor).ContainsAsync(tenant, ct));
        }
        // The member status is Active exactly with effective access, apart from the workspace's own state, and names each condition.
        MemberStatus[] status = state switch
        {
            "suspended-membership" => [MemberStatus.Suspended], "disabled-actor" => [MemberStatus.AccountDisabled],
            "managed-inactive" or "managed-deleted" => [MemberStatus.DirectoryDeactivated], "required-not-provisioned" => [MemberStatus.NotProvisioned],
            "managed-inactive-suspended" => [MemberStatus.Suspended, MemberStatus.DirectoryDeactivated],
            _ => [MemberStatus.Active]
        };
        var memberships = read.Memberships.Where(x => x.ActorId == identity.Actor);
        Assert.Equal(status, Assert.Single(await MemberStatuses.OfAsync(read, memberships, ct)).Value);
        Assert.Equal(member is not null, status is [MemberStatus.Active] && state is not ("suspended-tenant" or "single-tenant"));
        foreach (var each in Enum.GetValues<MemberStatus>())
            Assert.Equal(status.Contains(each), await MemberStatuses.Where(read, memberships, each).AnyAsync(ct));
        var listed = new List<ProductAccess>();
        await foreach (var row in ProductAccessQueries.MembersOf(read, tenant, [identity.Actor]).WithCancellation(ct)) listed.Add(row);
        Assert.Equal(member is null ? [] : [member], listed);
        var all = (TenantPermissions)ulong.MaxValue;
        foreach (var (delegated, required) in new[] { (all, TenantPermissions.None), (all, member?.TenantPermissions ?? TenantPermissions.None),
            (TenantPermissions.SearchHistoryRead, TenantPermissions.None), (TenantPermissions.SearchHistoryRead, TenantPermissions.SearchHistoryRead),
            (all, all) })
        {
            var expected = member is null || ((long)member.TenantPermissions & (long)delegated & (long)required) != (long)required ? null : new TenantAccessSnapshot
            {
                TenantId = member.TenantId, ActorId = member.ActorId, TenantName = member.TenantName, TenantAccessRevision = member.AccessRevision,
                ActorSecurityRevision = member.SecurityRevision, Permissions = member.TenantPermissions & delegated
            };
            Assert.Equal(expected, await ProductAccessQueries.TenantMember(read, tenant, identity.Actor, delegated, required, ct));
        }
    }

    private static Guid AddDirectory(CorfedoDbContext db, IdentityFixture identity, ScimDirectoryState state)
    {
        var directory = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        db.ScimDirectories.Add(new()
        {
            TenantId = identity.Tenant, DirectoryId = directory, ConnectionId = identity.Connection, Preset = SignInTemplate.Okta, State = state,
            Issuer = IdentityFixture.Issuer, SubjectMapping = SignInSubjectMapping.Subject, CreatedAt = now, CreatedByActorId = identity.Actor,
            ProvenAt = now, ProvenByActorId = identity.Actor, ProvenIdentityRevision = 1, ProvenUserId = Guid.NewGuid()
        });
        return directory;
    }

    private static ScimDirectoryUser DirectoryUser(IdentityFixture identity, Guid directory, bool active, bool deleted) => new()
    {
        TenantId = identity.Tenant, DirectoryId = directory, UserId = Guid.NewGuid(), UserName = "member@example.test", UserNameKey = "member@example.test", ExternalId = "covered",
        Subject = "covered", ActorId = identity.Actor, Active = active, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
        DeletedAt = deleted ? DateTimeOffset.UtcNow : null
    };

    [Theory]
    [InlineData("actor")]
    [InlineData("group")]
    [InlineData("tenant")]
    [InlineData("administrator")]
    [InlineData("base")]
    public async Task Repository_roles_are_scoped_and_expanded_before_listing(string source)
    {
        await using var identity = await IdentityFixture.CreateAsync();
        var repository = await CatalogTestData.AddRepositoryAsync(identity);
        var foreign = await CatalogTestData.AddRepositoryAsync(identity, identity.OtherTenant);
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register);
        var gateway = transport.LocalCatalog;
        Assert.Empty((await gateway.InvokeAsync(new ListRepositoriesRequest(), identity.Authority, TestContext.Current.CancellationToken)).Repositories);
        await using (var db = identity.TenantDb())
        {
            switch (source)
            {
                case "actor": db.RepositoryActorGrants.Add(new() { TenantId = identity.Tenant, RepositoryId = repository, ActorId = identity.Actor, Role = RepositoryRole.Admin }); break;
                case "group": db.RepositoryGroupGrants.Add(new() { TenantId = identity.Tenant, RepositoryId = repository, GroupId = identity.Group, Role = RepositoryRole.Admin }); break;
                case "tenant": db.ActorGrants.Add(new() { TenantId = identity.Tenant, ActorId = identity.Actor, Role = TenantRole.RepositoryAdministrator }); break;
                case "administrator": (await db.Memberships.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Role = MembershipRole.Administrator; break;
                case "base": (await db.Tenants.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).BaseRepositoryRole = BaseRepositoryRole.Reader; break;
            }
            // The listing reads the Gateway's tenant authorization, which access writers announce on the change feed.
            (await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision++;
            await db.SaveAuthorityAsync();
        }
        await transport.WaitForFeedAsync(identity);
        var row = Assert.Single((await gateway.InvokeAsync(new ListRepositoriesRequest(), identity.Authority, TestContext.Current.CancellationToken)).Repositories);
        Assert.Equal(repository, row.RepositoryId);
        Assert.Equal(source == "base" ? RoleExpansion.Of(RepositoryRole.Reader) : RoleExpansion.Of(RepositoryRole.Admin), row.Permissions);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(new GetIndexConfigurationRequest { RepositoryId = foreign }, identity.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
    }

    [Theory]
    [InlineData("grant")]
    [InlineData("group-member")]
    [InlineData("group-deleted")]
    [InlineData("membership")]
    [InlineData("actor")]
    [InlineData("tenant")]
    [InlineData("deleting")]
    [InlineData("deleted")]
    public async Task Product_revocation_removes_repository_access_on_the_next_operation(string reason)
    {
        await using var identity = await IdentityFixture.CreateAsync();
        var repository = await CatalogTestData.AddRepositoryAsync(identity);
        await using (var db = identity.TenantDb())
        {
            db.RepositoryGroupGrants.Add(new() { TenantId = identity.Tenant, RepositoryId = repository, GroupId = identity.Group, Role = RepositoryRole.Reader });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register);
        var gateway = transport.LocalCatalog;
        Assert.Equal(RoleExpansion.Of(RepositoryRole.Reader), Assert.Single((await gateway.InvokeAsync(new ListRepositoriesRequest(), identity.Authority, TestContext.Current.CancellationToken)).Repositories).Permissions);
        await using (var db = identity.TenantDb())
        {
            switch (reason)
            {
                case "grant": db.Remove(await db.RepositoryGroupGrants.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)); break;
                case "group-member": db.Remove(await db.GroupMembers.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)); break;
                case "group-deleted": (await db.Groups.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).IsDeleted = true; break;
                case "membership": (await db.Memberships.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State = MembershipState.Suspended; break;
                case "tenant": (await db.Tenants.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State = TenantState.Suspended; break;
                case "deleting": (await db.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Lifecycle = RepositoryLifecycle.Deleting; break;
                case "deleted": (await db.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Lifecycle = RepositoryLifecycle.Deleted; break;
            }
            // The listing reads the Gateway's tenant authorization, which access and actor writers announce on the change feed.
            if (reason != "actor") (await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision++;
            await db.SaveAuthorityAsync();
        }
        if (reason == "actor")
        {
            await using var db = identity.SystemDb();
            var actor = await db.Actors.SingleAsync(x => x.ActorId == identity.Actor, cancellationToken: TestContext.Current.CancellationToken);
            actor.State = ActorState.Disabled; actor.SecurityRevision++;
            await db.SaveAuthorityAsync();
        }
        await transport.WaitForFeedAsync(identity);
        // An inactive membership, actor or tenant denies the caller; other revocations remove the repository.
        if (reason is "membership" or "actor" or "tenant")
            Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() =>
                gateway.InvokeAsync(new ListRepositoriesRequest(), identity.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        else Assert.Empty((await gateway.InvokeAsync(new ListRepositoriesRequest(), identity.Authority, TestContext.Current.CancellationToken)).Repositories);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(new GetIndexConfigurationRequest { RepositoryId = repository }, identity.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
    }

    [Fact]
    public async Task Tenant_admission_requires_membership_and_obeys_single_tenant_installation()
    {
        await using var identity = await IdentityFixture.CreateAsync();
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register);
        var gateway = transport.Local;
        var snapshot = (await gateway.InvokeAsync(new GetTenantAccessRequest(), identity.Authority, TestContext.Current.CancellationToken)).Access;
        Assert.Equal(TenantPermissions.SearchHistoryRead | TenantPermissions.SearchHistoryWrite | TenantPermissions.AiInvoke
            | TenantPermissions.SavedContextsRead | TenantPermissions.SavedContextsWrite | TenantPermissions.ConversationsRead | TenantPermissions.ConversationsWrite, snapshot.Permissions);
        Assert.Equal(1, snapshot.ActorSecurityRevision);
        Assert.Equal(1, snapshot.TenantAccessRevision);
        await gateway.InvokeAsync(new GetTenantAccessRequest(), identity.Authority with { TenantId = identity.OtherTenant }, TestContext.Current.CancellationToken);
        await using (var db = identity.SystemDb())
        {
            (await db.Installations.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).SingleTenant = true;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(new GetTenantAccessRequest(), identity.Authority with { TenantId = identity.OtherTenant }, TestContext.Current.CancellationToken).AsTask())).Code);
    }
}
