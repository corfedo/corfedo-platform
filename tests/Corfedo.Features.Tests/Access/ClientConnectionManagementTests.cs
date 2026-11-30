using Corfedo.Contracts.Authorization;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.EntityFrameworkCore.Models;
using Corfedo.Testing.Audit;

namespace Corfedo.Features.Tests.Access;

[Trait("Category", "Integration")]
public sealed class ClientConnectionManagementTests
{
    [Fact]
    public async Task Members_see_and_revoke_only_their_own_connections_and_administrators_manage_the_tenant()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var member = ClientConnectionSeed.MemberAuthority(fixture);
        var adminConnection = await ClientConnectionSeed.ConnectionAsync(fixture, fixture.Actor);
        var memberConnection = await ClientConnectionSeed.ConnectionAsync(fixture, fixture.OtherActor);
        var otherTenant = await ClientConnectionSeed.ConnectionAsync(fixture, fixture.Actor, fixture.OtherTenant);
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var gateway = transport.Local;

        var own = await gateway.InvokeAsync(new ListClientConnectionsRequest(), member, TestContext.Current.CancellationToken);
        Assert.Equal(memberConnection.ConnectionId, Assert.Single(own.Connections).ClientConnectionId);
        Assert.Equal(ClientConnectionStatus.Active, own.Connections[0].Status);
        var denied = await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(new ListClientConnectionsRequest { Scope = ClientConnectionScope.Tenant }, member, TestContext.Current.CancellationToken));
        Assert.Equal(FailureCode.PermissionDenied, denied.Code);
        var all = await gateway.InvokeAsync(new ListClientConnectionsRequest { Scope = ClientConnectionScope.Tenant }, fixture.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(new[] { adminConnection.ConnectionId, memberConnection.ConnectionId }.Order(), all.Connections.Select(x => x.ClientConnectionId));
        Assert.DoesNotContain(all.Connections, x => x.ClientConnectionId == otherTenant.ConnectionId);
        var page = await gateway.InvokeAsync(new ListClientConnectionsRequest { Scope = ClientConnectionScope.Tenant, Limit = 1 }, fixture.Authority, TestContext.Current.CancellationToken);
        var rest = await gateway.InvokeAsync(new ListClientConnectionsRequest { Scope = ClientConnectionScope.Tenant, Limit = 1, Cursor = page.NextCursor }, fixture.Authority,
            TestContext.Current.CancellationToken);
        Assert.Equal(all.Connections.Select(x => x.ClientConnectionId), [page.Connections[0].ClientConnectionId, Assert.Single(rest.Connections).ClientConnectionId]);
        Assert.Null(rest.NextCursor);
        // A cursor continues only the selection it came from.
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(new ListClientConnectionsRequest
            { Scope = ClientConnectionScope.Own, Limit = 1, Cursor = page.NextCursor }, fixture.Authority, TestContext.Current.CancellationToken))).Code);

        // Another member's, another tenant's and unknown connections are indistinguishable.
        foreach (var hidden in new[] { adminConnection.ConnectionId, otherTenant.ConnectionId, Guid.NewGuid() })
        {
            var failure = await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(new RevokeClientConnectionRequest { ClientConnectionId = hidden }, member, TestContext.Current.CancellationToken));
            Assert.Equal(FailureCode.NotFound, failure.Code);
        }
        Assert.Equal("valid", (await ClientConnectionSeed.StatusAsync(fixture, adminConnection.AuthorizationId)).Authorization);

        var revoked = await gateway.InvokeAsync(new RevokeClientConnectionRequest { ClientConnectionId = memberConnection.ConnectionId }, member, TestContext.Current.CancellationToken);
        Assert.True(revoked.Revoked);
        Assert.Equal(2, revoked.Revision);
        var (authorization, tokens) = await ClientConnectionSeed.StatusAsync(fixture, memberConnection.AuthorizationId);
        Assert.Equal("revoked", authorization);
        Assert.All(tokens, status => Assert.Equal("revoked", status));
        Assert.Equal("valid", (await ClientConnectionSeed.StatusAsync(fixture, adminConnection.AuthorizationId)).Authorization);
        var again = await gateway.InvokeAsync(new RevokeClientConnectionRequest { ClientConnectionId = memberConnection.ConnectionId }, member, TestContext.Current.CancellationToken);
        Assert.False(again.Revoked);
        Assert.Equal(2, again.Revision);
        Assert.Equal(ClientConnectionStatus.Revoked, (await gateway.InvokeAsync(new ListClientConnectionsRequest(), member, TestContext.Current.CancellationToken)).Connections.Single().Status);

        await using var check = fixture.SystemDb();
        await using var tenantCheck = fixture.TenantDb();
        var audit = await tenantCheck.AuditEvents.SingleAsync(x => x.Action == AuditActions.ConnectionRevoked.Name, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal((fixture.Tenant, fixture.OtherActor, memberConnection.ConnectionId.ToString("D")), (audit.TenantId, audit.ActorId, audit.SubjectKey));
        var change = await check.ChangeFeed.SingleAsync(x => x.Kind == ChangeKind.ClientConnection, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal((fixture.Tenant, memberConnection.ConnectionId.ToString("D"), 2), (change.TenantId, change.Key, change.Revision));

        // An administrator revokes another member's connection.
        var byAdmin = await gateway.InvokeAsync(new RevokeClientConnectionRequest { ClientConnectionId = adminConnection.ConnectionId }, fixture.Authority, TestContext.Current.CancellationToken);
        Assert.True(byAdmin.Revoked);
    }

    [Fact]
    public async Task A_demoted_administrator_keeps_only_their_own_connections()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var other = await ClientConnectionSeed.ConnectionAsync(fixture, fixture.OtherActor);
        var own = await ClientConnectionSeed.ConnectionAsync(fixture, fixture.Actor);
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        await using (var db = fixture.TenantDb())
        {
            (await db.Memberships.SingleAsync(x => x.ActorId == fixture.Actor, cancellationToken: TestContext.Current.CancellationToken)).Role = MembershipRole.Member;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var failure = await Assert.ThrowsAsync<OperationFailure>(async () => await transport.Local.InvokeAsync(new RevokeClientConnectionRequest { ClientConnectionId = other.ConnectionId }, fixture.Authority, TestContext.Current.CancellationToken));
        Assert.Equal(FailureCode.NotFound, failure.Code);
        Assert.True((await transport.Local.InvokeAsync(new RevokeClientConnectionRequest { ClientConnectionId = own.ConnectionId }, fixture.Authority, TestContext.Current.CancellationToken)).Revoked);
    }

    [Theory]
    [InlineData(InvocationChannel.Api)] [InlineData(InvocationChannel.Mcp)]
    public async Task Non_browser_authorities_cannot_manage_client_authorization(InvocationChannel channel)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var connection = await ClientConnectionSeed.ConnectionAsync(fixture, fixture.Actor);
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        await using var db = fixture.SystemDb();
        var token = await db.Set<OpenIddictEntityFrameworkCoreToken<Guid>>().SingleAsync(x => x.Authorization!.Id == connection.AuthorizationId && x.Type == "access_token", cancellationToken: TestContext.Current.CancellationToken);
        var authority = fixture.Authority with
        { Provenance = fixture.Authority.Provenance with { Channel = channel, Origin = channel } };
        var calls = new Func<Task>[]
        {
            async () => await transport.Local.InvokeAsync(new ListClientConnectionsRequest(), authority),
            async () => await transport.Local.InvokeAsync(new RevokeClientConnectionRequest { ClientConnectionId = connection.ConnectionId }, authority),
            async () => await transport.Local.InvokeAsync(new GetClientPolicyRequest(), authority),
            async () => await transport.Local.InvokeAsync(Policy(0), authority)
        };
        foreach (var call in calls) Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(call)).Code);
        Assert.Equal("valid", (await ClientConnectionSeed.StatusAsync(fixture, connection.AuthorizationId)).Authorization);
    }

    [Fact]
    public async Task A_failed_authorization_write_leaves_no_partial_revocation()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var connection = await ClientConnectionSeed.ConnectionAsync(fixture, fixture.Actor);
        var fail = new FailingWrites(entity => entity is OpenIddictEntityFrameworkCoreAuthorization<Guid>, concurrency: true);
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register, interceptor: fail);
        fail.Enabled = true;
        // The manager reports the failed write as false; it is never reported as a successful revocation.
        var failure = await Assert.ThrowsAsync<OperationFailure>(async () => await transport.Local.InvokeAsync(new RevokeClientConnectionRequest { ClientConnectionId = connection.ConnectionId }, fixture.Authority, TestContext.Current.CancellationToken));
        Assert.Equal(FailureCode.Unavailable, failure.Code);
        await AssertUnchangedAsync(fixture, connection);
    }

    [Fact]
    public async Task A_failure_after_the_authorization_was_revoked_rolls_the_whole_operation_back()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var connection = await ClientConnectionSeed.ConnectionAsync(fixture, fixture.Actor);
        var fail = new FailingWrites(entity => entity is OpenIddictEntityFrameworkCoreToken<Guid>, concurrency: false);
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register, interceptor: fail);
        fail.Enabled = true;
        await Assert.ThrowsAnyAsync<Exception>(async () => await transport.Local.InvokeAsync(new RevokeClientConnectionRequest { ClientConnectionId = connection.ConnectionId }, fixture.Authority, TestContext.Current.CancellationToken));
        Assert.True(fail.Fired);
        await AssertUnchangedAsync(fixture, connection);
    }

    [Fact]
    public async Task Client_policy_changes_are_revision_checked_audited_and_announced()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var member = ClientConnectionSeed.MemberAuthority(fixture);
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var gateway = transport.Local;

        var initial = (await gateway.InvokeAsync(new GetClientPolicyRequest(), fixture.Authority, TestContext.Current.CancellationToken)).Policy;
        var open = await gateway.InvokeAsync(new GetClientAccessRequest(), member, TestContext.Current.CancellationToken);
        Assert.Equal((true, true, McpClientSelection.All, false), (open.ApiEnabled, open.McpEnabled, open.McpClients, open.CustomClientsSelected));
        Assert.Empty(open.SelectedCatalogueClients);
        Assert.Equal((ChannelAccess.AllMembers, ChannelAccess.AllMembers, McpClientSelection.All, 0L), (initial.ApiAccess, initial.McpAccess, initial.McpClients, initial.Revision));
        Assert.Equal(ClientCatalogue.Entries.Select(x => x.Name), initial.Catalogue.Select(x => x.Name));
        Assert.Equal("Claude Code", ClientCatalogue.FindByClientId("https://claude.ai/oauth/claude-code-client-metadata")?.DisplayName);
        long Announcements() { using var db = fixture.SystemDb(); return db.ChangeFeed.LongCount(x => x.Kind == ChangeKind.TenantAccess && x.TenantId == fixture.Tenant); }
        var announced = Announcements();
        var created = (await gateway.InvokeAsync(Policy(0), fixture.Authority, TestContext.Current.CancellationToken)).Policy;
        Assert.Equal((McpClientSelection.Selected, 1L), (created.McpClients, created.Revision));
        Assert.Equal(["claude-code", "https://agent.example/client.json"], created.SelectedMcpClients);
        // Members learn the selected catalogue clients and that custom client IDs are selected, not which ones.
        var selected = await gateway.InvokeAsync(new GetClientAccessRequest(), member, TestContext.Current.CancellationToken);
        Assert.Equal((McpClientSelection.Selected, true), (selected.McpClients, selected.CustomClientsSelected));
        Assert.Equal(["claude-code"], selected.SelectedCatalogueClients);
        Assert.Equal(FailureCode.RevisionChanged, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(Policy(0), fixture.Authority, TestContext.Current.CancellationToken))).Code);
        var disabled = (await gateway.InvokeAsync(Policy(1) with { ApiAccess = ChannelAccess.Off, McpClients = McpClientSelection.All, SelectedMcpClients = [] }, fixture.Authority,
            TestContext.Current.CancellationToken)).Policy;
        Assert.Equal((ChannelAccess.Off, McpClientSelection.All, 2L), (disabled.ApiAccess, disabled.McpClients, disabled.Revision));

        foreach (var call in new Func<Task>[] { async () => await gateway.InvokeAsync(Policy(2), member) })
            Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(call)).Code);
        foreach (var invalid in new[] { Policy(2) with { SelectedMcpClients = ["unknown"] }, Policy(2) with { SelectedMcpClients = ["http://agent.example/client.json"] },
            Policy(2) with { SelectedMcpClients = ["claude-code", "claude-code"] }, Policy(2) with { McpClients = McpClientSelection.All }, Policy(-1) })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(invalid, fixture.Authority, TestContext.Current.CancellationToken))).Code);

        await using var tenantCheck = fixture.TenantDb();
        Assert.Equal([
                """{"apiGroupsAdded":0,"apiGroupsRemoved":0,"catalogueClientsAdded":["claude-code"],"catalogueClientsRemoved":[],"customClientsAdded":1,"customClientsRemoved":0,"mcpClients":{"from":"all","to":"selected"},"mcpGroupsAdded":0,"mcpGroupsRemoved":0}""",
                """{"api":{"from":"all_members","to":"off"},"apiGroupsAdded":0,"apiGroupsRemoved":0,"catalogueClientsAdded":[],"catalogueClientsRemoved":["claude-code"],"customClientsAdded":0,"customClientsRemoved":1,"mcpClients":{"from":"selected","to":"all"},"mcpGroupsAdded":0,"mcpGroupsRemoved":0}"""],
            (await tenantCheck.AuditEvents.Where(x => x.Action == AuditActions.ClientPolicyChanged.Name && x.ActorId == fixture.Actor).OrderBy(x => x.CreatedAt)
                .Select(x => x.Detail).ToArrayAsync(TestContext.Current.CancellationToken)).Select(AuditJson.Canonical));
        Assert.Equal(announced + 2, Announcements());
    }

    [Fact]
    public async Task Channels_open_to_selected_groups_name_their_groups_and_open_only_to_members()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await AccessTestData.AdministratorAsync();
        var member = ClientConnectionSeed.MemberAuthority(fixture);
        Guid platform = Guid.NewGuid(), security = Guid.NewGuid(), deleted = Guid.NewGuid();
        await using (var db = fixture.SystemDb())
        {
            db.Groups.AddRange(new Group { GroupId = platform, TenantId = fixture.Tenant, Name = "Platform" },
                new Group { GroupId = security, TenantId = fixture.Tenant, Name = "Security" },
                new Group { GroupId = deleted, TenantId = fixture.Tenant, Name = "Gone", IsDeleted = true });
            db.GroupMembers.Add(new GroupMember { TenantId = fixture.Tenant, GroupId = platform, ActorId = fixture.OtherActor });
            await db.SaveChangesAsync(ct);
        }
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var gateway = transport.Local;
        var request = Policy(0) with { ApiAccess = ChannelAccess.Groups, ApiGroups = [security], McpAccess = ChannelAccess.Groups, McpGroups = [platform, security] };

        var saved = (await gateway.InvokeAsync(request, fixture.Authority, ct)).Policy;
        Assert.Equal((ChannelAccess.Groups, ChannelAccess.Groups), (saved.ApiAccess, saved.McpAccess));
        Assert.Equal(["Security"], saved.ApiGroups.Select(x => x.Name));
        Assert.Equal(["Platform", "Security"], saved.McpGroups.Select(x => x.Name));
        // The member is in Platform only: MCP is open to them and the API is not.
        var access = await gateway.InvokeAsync(new GetClientAccessRequest(), member, ct);
        Assert.Equal((false, true), (access.ApiEnabled, access.McpEnabled));
        // The administrator is in neither group, which Settings warns about before saving.
        var callerGroups = (await gateway.InvokeAsync(new GetClientPolicyRequest(), fixture.Authority, ct)).CallerGroups;
        Assert.DoesNotContain(platform, callerGroups);
        Assert.DoesNotContain(security, callerGroups);

        var changed = (await gateway.InvokeAsync(request with { ApiAccess = ChannelAccess.AllMembers, ApiGroups = [], McpGroups = [security], ExpectedRevision = 1 },
            fixture.Authority, ct)).Policy;
        Assert.Equal((ChannelAccess.AllMembers, 0), (changed.ApiAccess, changed.ApiGroups.Count));
        Assert.Equal(["Security"], changed.McpGroups.Select(x => x.Name));
        var next = await gateway.InvokeAsync(new GetClientAccessRequest(), member, ct);
        Assert.Equal((true, false), (next.ApiEnabled, next.McpEnabled));

        foreach (var invalid in new[] { request with { ApiGroups = [] }, request with { ApiAccess = ChannelAccess.Off }, request with { McpGroups = [platform, platform] },
            request with { ApiAccess = (ChannelAccess)7 } })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(invalid, fixture.Authority, ct))).Code);
        foreach (var missing in new[] { Guid.NewGuid(), deleted })
            Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(request with { ApiGroups = [missing], ExpectedRevision = 2 },
                fixture.Authority, ct))).Code);

        await using var tenantCheck = fixture.TenantDb();
        Assert.Equal(
            """{"api":{"from":"groups","to":"all_members"},"apiGroupsAdded":0,"apiGroupsRemoved":1,"catalogueClientsAdded":[],"catalogueClientsRemoved":[],"customClientsAdded":0,"customClientsRemoved":0,"mcpGroupsAdded":0,"mcpGroupsRemoved":1}""",
            AuditJson.Canonical((await tenantCheck.AuditEvents.Where(x => x.Action == AuditActions.ClientPolicyChanged.Name).OrderBy(x => x.CreatedAt)
                .Select(x => x.Detail).ToArrayAsync(ct))[^1]));
    }

    [Fact]
    public async Task Connection_filters_summaries_and_service_account_listing_preserve_scope_and_current_expiry()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var world = await OAuthWorld.CreateAsync(fixture);
        using var signing = new ApiKeySigningKey();
        long repositoryId;
        await using (var db = fixture.SystemDb())
        {
            var repository = new Repository { TenantId = fixture.Tenant, CurrentName = "Selected", ExternalRepositoryId = "selected",
                ForgeOrigin = "https://forge.test", CloneUrl = "https://forge.test/selected" };
            db.Repositories.Add(repository); await db.SaveChangesAsync(ct); repositoryId = repository.RepositoryId;
        }
        await ClientConnectionSeed.RegisterAsync(fixture);
        var interactive = await ClientConnectionSeed.ConnectionAsync(fixture, fixture.Actor);
        await using (var db = fixture.SystemDb())
            await db.ClientConnections.Where(x => x.ClientConnectionId == interactive.ConnectionId)
                .ExecuteUpdateAsync(x => x.SetProperty(c => c.CapabilityCeiling, [ClientScopes.RepositoriesCodeRead, "offline_access"]), ct);
        var otherPersonal = await ApiKeyWorld.CreateAsync(world, "Other member", fixture.Tenant, signing, fixture.OtherActor, expiresAt: DateTimeOffset.UtcNow.AddDays(30));
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var gateway = transport.Local;
        var personal = (await gateway.InvokeAsync(new CreatePersonalApiKeyRequest { Label = "Personal", PublicKey = signing.Public, Capabilities = [ClientScopes.RepositoriesCodeRead],
            RepositorySelection = ResourceKindSelection.All, ExpiresAt = DateTimeOffset.UtcNow.AddDays(30) }, fixture.Authority, ct)).Key;
        var account = (await gateway.InvokeAsync(new CreateServiceAccountRequest { Name = "Selection", TenantRoles = [], RepositoryReaderIds = [repositoryId] }, fixture.Authority, ct)).ServiceAccount;
        var service = (await gateway.InvokeAsync(new CreateServiceAccountApiKeyRequest { ActorId = account.ActorId, Label = "Service", PublicKey = signing.Public,
            Capabilities = [ClientScopes.RepositoriesCodeRead], RepositorySelection = new() { Mode = ResourceSelectionMode.Only, Ids = [repositoryId] } }, fixture.Authority, ct)).Key;
        var own = await gateway.InvokeAsync(new ListClientConnectionsRequest { Kind = ClientConnectionType.ApiKey }, fixture.Authority, ct);
        var summary = Assert.Single(own.Connections);
        Assert.Equal(personal.ClientConnectionId, summary.ClientConnectionId); Assert.Equal(ClientConnectionType.ApiKey, summary.Kind);
        Assert.Equal(ClientConnectionActorKind.User, summary.ActorKind); Assert.Equal("Personal", summary.Label); Assert.Equal([personal.KeyId], summary.KeyIds);
        Assert.Equal(fixture.Actor, summary.CreatedByActorId); Assert.Equal(ResourceSelectionMode.All, summary.RepositorySelection.Mode); Assert.Equal(0, summary.RepositorySelection.Count);
        Assert.Equal(personal.ExpiresAt, summary.ExpiresAt); Assert.Null(summary.LastUsedAt); Assert.Null(summary.ClientName);
        Assert.Empty((await gateway.InvokeAsync(new ListClientConnectionsRequest { ActorId = fixture.OtherActor }, fixture.Authority, ct)).Connections);
        var interactiveSummary = Assert.Single((await gateway.InvokeAsync(new ListClientConnectionsRequest { Kind = ClientConnectionType.Interactive }, fixture.Authority, ct)).Connections);
        Assert.Equal(interactive.ConnectionId, interactiveSummary.ClientConnectionId); Assert.Empty(interactiveSummary.KeyIds); Assert.Null(interactiveSummary.Label);
        Assert.Equal("Native client", interactiveSummary.ClientName); Assert.Equal([ClientScopes.RepositoriesCodeRead], interactiveSummary.Capabilities);
        var serviceReader = fixture.Authority with { Permissions = new() { Tenant = TenantPermissions.ServiceAccountsRead } };
        var serviceFilter = new ListClientConnectionsRequest { Scope = ClientConnectionScope.Tenant, Kind = ClientConnectionType.ApiKey, ActorId = account.ActorId };
        var serviceSummary = Assert.Single((await gateway.InvokeAsync(serviceFilter, serviceReader, ct)).Connections);
        Assert.Equal(service.ClientConnectionId, serviceSummary.ClientConnectionId); Assert.Equal(ClientConnectionActorKind.ServiceAccount, serviceSummary.ActorKind);
        Assert.Equal(ResourceSelectionMode.Only, serviceSummary.RepositorySelection.Mode); Assert.Equal(1, serviceSummary.RepositorySelection.Count);
        Assert.Null(serviceSummary.ExpiresAt); Assert.Equal([service.KeyId], serviceSummary.KeyIds);
        foreach (var invalid in new[] { serviceFilter with { ActorId = null }, serviceFilter with { Kind = null },
            serviceFilter with { Kind = ClientConnectionType.Interactive }, serviceFilter with { ActorId = fixture.OtherActor }, serviceFilter with { ActorId = Guid.NewGuid() } })
            Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(invalid, serviceReader, ct))).Code);
        Assert.Equal(otherPersonal.ClientConnectionId, Assert.Single((await gateway.InvokeAsync(new ListClientConnectionsRequest { Scope = ClientConnectionScope.Tenant,
            Kind = ClientConnectionType.ApiKey, ActorId = fixture.OtherActor }, fixture.Authority, ct)).Connections).ClientConnectionId);
        await using (var db = fixture.TenantDb())
        {
            db.ClientPolicies.Add(new() { TenantId = fixture.Tenant, PersonalApiKeyMaxLifetimeSeconds = 2 * 86400, ServiceApiKeyMaxLifetimeSeconds = 86400 });
            await db.SaveChangesAsync(ct);
        }
        Assert.Equal(summary.CreatedAt.AddDays(2), Assert.Single((await gateway.InvokeAsync(new ListClientConnectionsRequest { Kind = ClientConnectionType.ApiKey }, fixture.Authority, ct)).Connections).ExpiresAt);
        Assert.Equal(serviceSummary.CreatedAt.AddDays(1), Assert.Single((await gateway.InvokeAsync(serviceFilter, serviceReader, ct)).Connections).ExpiresAt);
        await ApiKeyWorld.RevokeAsync(world, service.ClientConnectionId);
        var revoked = Assert.Single((await gateway.InvokeAsync(serviceFilter, serviceReader, ct)).Connections);
        Assert.Equal(ClientConnectionStatus.Revoked, revoked.Status); Assert.Equal([service.KeyId], revoked.KeyIds);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(new ListClientConnectionsRequest()
            { Kind = (ClientConnectionType)99 }, fixture.Authority, ct))).Code);
    }

    private static SetClientPolicyRequest Policy(long expected) => new()
    {
        ApiAccess = ChannelAccess.AllMembers, ApiGroups = [], McpAccess = ChannelAccess.AllMembers, McpGroups = [], McpClients = McpClientSelection.Selected, SelectedMcpClients = ["claude-code", "https://agent.example/client.json"],
        ExpectedRevision = expected
    };

    private static async Task AssertUnchangedAsync(Corfedo.Testing.Identity.IdentityFixture fixture, ClientConnectionSeed.Seeded connection)
    {
        var (authorization, tokens) = await ClientConnectionSeed.StatusAsync(fixture, connection.AuthorizationId);
        Assert.Equal("valid", authorization);
        Assert.All(tokens, status => Assert.Equal("valid", status));
        await using var db = fixture.SystemDb();
        await using var tenantDb = fixture.TenantDb();
        Assert.Equal(1, (await tenantDb.ClientConnections.SingleAsync(x => x.ClientConnectionId == connection.ConnectionId)).Revision);
        Assert.Empty(await tenantDb.AuditEvents.Where(x => x.Action == AuditActions.ConnectionRevoked.Name).ToListAsync());
        Assert.Empty(await db.ChangeFeed.Where(x => x.Kind == ChangeKind.ClientConnection).ToListAsync());
    }

    /// <summary>Fails the save that writes a selected entity type, as a lost concurrency race or as a storage failure.</summary>
    private sealed class FailingWrites(Func<object, bool> selects, bool concurrency, bool includeAdded = false) : SaveChangesInterceptor
    {
        public bool Enabled { get; set; }
        public bool Fired { get; private set; }
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Enabled && eventData.Context!.ChangeTracker.Entries().Any(x => (x.State == EntityState.Modified || includeAdded && x.State == EntityState.Added) && selects(x.Entity)))
            {
                Fired = true;
                throw concurrency ? new DbUpdateConcurrencyException("lost race") : new DbUpdateException("storage failure");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
