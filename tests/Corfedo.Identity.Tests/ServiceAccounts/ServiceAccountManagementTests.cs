using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.System;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Globalization;
using System.Net;
using Corfedo.Data.Context;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using Corfedo.Testing.Application.Execution;
using Corfedo.Testing.Audit;

namespace Corfedo.Identity.Tests.ServiceAccounts;

[Trait("Category", "Integration")]
public sealed class ServiceAccountManagementTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Service_account_write_permission_revokes_service_account_keys_but_not_personal_keys()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var world = await OAuthWorld.CreateAsync(fixture);
        using var signing = new ApiKeySigningKey();
        var service = await ApiKeyWorld.CreateAsync(world, "Service account", fixture.Tenant, signing);
        var personal = await ApiKeyWorld.CreateAsync(world, "Personal", fixture.Tenant, signing, fixture.OtherActor, expiresAt: DateTimeOffset.UtcNow.AddDays(30));
        var caller = fixture.Authority with { Permissions = fixture.Authority.Permissions with { Tenant = TenantPermissions.ServiceAccountsWrite } };
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var gateway = transport.Local;
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(
            new RevokeClientConnectionRequest { ClientConnectionId = personal.ClientConnectionId }, caller, Ct))).Code);
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(
            new RevokeClientConnectionRequest { ClientConnectionId = service.ClientConnectionId }, ClientConnectionSeed.MemberAuthority(fixture), Ct))).Code);
        Assert.True((await gateway.InvokeAsync(new RevokeClientConnectionRequest { ClientConnectionId = service.ClientConnectionId }, caller, Ct)).Revoked);
        await AssertRevokedAsync(world, service);
        Assert.False((await gateway.InvokeAsync(new RevokeClientConnectionRequest { ClientConnectionId = service.ClientConnectionId }, caller, Ct)).Revoked);
        Assert.True((await gateway.InvokeAsync(new RevokeClientConnectionRequest { ClientConnectionId = personal.ClientConnectionId }, ClientConnectionSeed.MemberAuthority(fixture), Ct)).Revoked);
        await AssertRevokedAsync(world, personal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Administrators_and_access_managers_create_and_list_accounts_but_members_cannot(bool accessManager)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        if (accessManager)
        {
            await using var db = fixture.TenantDb();
            (await db.Memberships.SingleAsync(x => x.ActorId == fixture.Actor, Ct)).Role = MembershipRole.Member;
            db.ActorGrants.Add(new() { TenantId = fixture.Tenant, ActorId = fixture.Actor, Role = TenantRole.AccessManager });
            await db.SaveChangesAsync(Ct);
        }
        await using var world = await OAuthWorld.CreateAsync(fixture);
        var foreign = await ApiKeyWorld.AddServiceAccountAsync(world, fixture.OtherTenant, "Foreign");
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var gateway = transport.Local;
        var member = ClientConnectionSeed.MemberAuthority(fixture);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(Create("Member"), member, Ct))).Code);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(new ListServiceAccountsRequest(), member, Ct))).Code);
        var created = (await gateway.InvokeAsync(Create("Indexer"), fixture.Authority, Ct)).ServiceAccount;
        Assert.Equal("Indexer", created.Name); Assert.Equal("Build integration", created.Description);
        Assert.Equal(fixture.Actor, created.CreatedByActorId); Assert.Equal(1, created.Revision);
        Assert.Equal(ServiceAccountState.Active, created.State); Assert.Empty(created.TenantRoles); Assert.Empty(created.RepositoryReaderIds); Assert.Equal(0, created.KeyCount);
        var second = (await gateway.InvokeAsync(Create("Automation"), fixture.Authority, Ct)).ServiceAccount;
        var firstPage = await gateway.InvokeAsync(new ListServiceAccountsRequest { Limit = 1 }, fixture.Authority, Ct);
        var first = Assert.Single(firstPage.ServiceAccounts);
        Assert.NotNull(firstPage.NextCursor);
        var lastPage = await gateway.InvokeAsync(new ListServiceAccountsRequest { Limit = 1, Cursor = firstPage.NextCursor }, fixture.Authority, Ct);
        Assert.Null(lastPage.NextCursor);
        Assert.Equal(new[] { created.ActorId, second.ActorId }.Order(), new[] { first.ActorId, Assert.Single(lastPage.ServiceAccounts).ActorId }.Order());
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(Change(created) with { ActorId = foreign }, fixture.Authority, Ct))).Code);
        Assert.Equal(FailureCode.AlreadyExists, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(Create("INDEXER"), fixture.Authority, Ct))).Code);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(Create("Invalid") with
            { TenantRoles = [(ServiceAccountTenantRole)0] }, fixture.Authority, Ct))).Code);
        await using var check = fixture.TenantDb();
        var actor = await check.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).SingleAsync(x => x.ActorId == created.ActorId, Ct);
        Assert.Equal(ActorKind.ServiceAccount, actor.Kind); Assert.Equal(ActorState.Active, actor.State);
        Assert.Equal(MembershipRole.Member, (await check.Memberships.SingleAsync(x => x.ActorId == created.ActorId, Ct)).Role);
        Assert.Equal(3, (await check.TenantAccessStates.SingleAsync(Ct)).Revision);
        Assert.Equal(2, await check.AuditEvents.CountAsync(x => x.Action == "oauth.service_account.created", Ct));
        Assert.Equal(2, await check.ChangeFeed.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).CountAsync(x => x.TenantId == fixture.Tenant && x.Kind == ChangeKind.MemberAccess, Ct));
    }

    [Fact]
    public async Task Grant_additions_and_removals_require_management_conferred_permissions_and_selection()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var repositories = await AddRepositoriesAsync(fixture);
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var gateway = transport.Local;
        var serviceOnly = fixture.Authority with { Permissions = new() { Tenant = TenantPermissions.ServiceAccountsWrite } };
        var account = (await gateway.InvokeAsync(Create("No grants"), serviceOnly, Ct)).ServiceAccount;
        async Task<(DirectoryEntryKind, Guid, string?)[]> Directory(string query) =>
            (await gateway.InvokeAsync(new SearchDirectoryRequest { Query = query }, fixture.Authority, Ct)).Entries.Select(x => (x.Kind, x.Id, x.Name)).ToArray();
        Assert.Equal([(DirectoryEntryKind.ServiceAccount, account.ActorId, "No grants")], await Directory("no grants"));
        var missingMembers = fixture.Authority with { Permissions = new() { Tenant = TenantPermissions.ServiceAccountsWrite, Repository = RepositoryPermissions.ActiveAll } };
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(Create("Tenant role") with
            { TenantRoles = [ServiceAccountTenantRole.RepositoryReader] }, missingMembers, Ct))).Code);
        var missingSources = fixture.Authority with { Permissions = new() { Tenant = TenantPermissions.ServiceAccountsWrite | TenantPermissions.MembersWrite,
            Repository = RepositoryPermissions.ActiveAll } };
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(Create("Incomplete administrator") with
            { TenantRoles = [ServiceAccountTenantRole.RepositoryAdministrator] }, missingSources, Ct))).Code);
        var missingRepositoryManagement = fixture.Authority with { Permissions = new() { Tenant = TenantPermissions.ActiveAll,
            Repository = RepositoryPermissions.MetadataRead | RepositoryPermissions.CodeRead | RepositoryPermissions.IndexingRead } };
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(Create("Repository grant") with
            { RepositoryReaderIds = [repositories.First] }, missingRepositoryManagement, Ct))).Code);
        var missingConferred = fixture.Authority with { Permissions = new() { Tenant = TenantPermissions.ActiveAll,
            Repository = RepositoryPermissions.AdministrationWrite | RepositoryPermissions.MetadataRead | RepositoryPermissions.CodeRead } };
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(Create("Incomplete reader") with
            { RepositoryReaderIds = [repositories.First] }, missingConferred, Ct))).Code);
        var selected = fixture.Authority with { Selection = fixture.Authority.Selection with
            { Repositories = new() { Mode = ResourceSelectionMode.Only, Ids = [repositories.First] } } };
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(Create("Global role") with
            { TenantRoles = [ServiceAccountTenantRole.RepositoryReader] }, selected, Ct))).Code);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(Create("Outside selection") with
            { RepositoryReaderIds = [repositories.Second] }, selected, Ct))).Code);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(Create("Foreign repository") with
            { RepositoryReaderIds = [repositories.Foreign] }, fixture.Authority, Ct))).Code);
        var granted = (await gateway.InvokeAsync(Change(account) with
            { TenantRoles = [ServiceAccountTenantRole.RepositoryReader, ServiceAccountTenantRole.RepositoryAdministrator], RepositoryReaderIds = [repositories.First] }, fixture.Authority, Ct)).ServiceAccount;
        Assert.Equal([ServiceAccountTenantRole.RepositoryAdministrator, ServiceAccountTenantRole.RepositoryReader], granted.TenantRoles);
        Assert.Equal([repositories.First], granted.RepositoryReaderIds);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(Change(granted) with
            { TenantRoles = [] }, missingMembers, Ct))).Code);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(Change(granted) with
            { RepositoryReaderIds = [] }, missingRepositoryManagement, Ct))).Code);
        var renamed = (await gateway.InvokeAsync(Change(granted) with { Name = "Renamed" }, serviceOnly, Ct)).ServiceAccount;
        Assert.Equal("Renamed", renamed.Name);
        Assert.Equal([(DirectoryEntryKind.ServiceAccount, account.ActorId, "Renamed")], await Directory("renamed"));
        Assert.Empty(await Directory("no grants"));
        var disabled = (await gateway.InvokeAsync(Change(renamed) with { State = ServiceAccountState.Disabled }, serviceOnly, Ct)).ServiceAccount;
        Assert.Equal(ServiceAccountState.Disabled, disabled.State);
        Assert.Equal(FailureCode.RevisionChanged, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(Change(granted), fixture.Authority, Ct))).Code);
        var removed = (await gateway.InvokeAsync(Change(disabled) with { TenantRoles = [], RepositoryReaderIds = [] }, fixture.Authority, Ct)).ServiceAccount;
        Assert.Empty(removed.TenantRoles); Assert.Empty(removed.RepositoryReaderIds);
        await using var check = fixture.TenantDb();
        var changes = await check.AuditEvents.Where(x => x.Action == "oauth.service_account.changed").OrderBy(x => x.CreatedAt).ThenBy(x => x.AuditEventId)
            .Select(x => x.Detail).ToArrayAsync(Ct);
        Assert.Equal([
            """{"descriptionChanged":false,"tenantRolesAdded":["repository_administrator","repository_reader"],"tenantRolesRemoved":[]}""",
            """{"descriptionChanged":false,"name":{"from":"No grants","to":"Renamed"},"tenantRolesAdded":[],"tenantRolesRemoved":[]}""",
            """{"descriptionChanged":false,"state":{"from":"active","to":"suspended"},"tenantRolesAdded":[],"tenantRolesRemoved":[]}""",
            """{"descriptionChanged":false,"tenantRolesAdded":[],"tenantRolesRemoved":["repository_administrator","repository_reader"]}"""], changes.Select(AuditJson.Canonical));
        var grants = await check.AuditEvents.Where(x => x.Action.StartsWith("grant.repository.")).OrderBy(x => x.CreatedAt)
            .Join(check.AuditEventReferences.Where(x => x.Role == AuditReferenceRole.Holder), x => x.AuditEventId, x => x.AuditEventId,
                (e, r) => new { e.Action, e.SubjectKey, e.SubjectLabel, e.Detail, r.Role, r.Key })
            .ToArrayAsync(Ct);
        Assert.Equal([("grant.repository.added", repositories.First.ToString(CultureInfo.InvariantCulture), "Repository 1", """{"role":"reader"}""", AuditReferenceRole.Holder, account.ActorId.ToString("D")),
                ("grant.repository.removed", repositories.First.ToString(CultureInfo.InvariantCulture), "Repository 1", """{"role":"reader"}""", AuditReferenceRole.Holder, account.ActorId.ToString("D"))],
            grants.Select(x => (x.Action, x.SubjectKey, x.SubjectLabel, AuditJson.Canonical(x.Detail), x.Role, x.Key)));
    }

    [Fact]
    public async Task Access_manager_cannot_confer_repository_access_without_its_own_repository_role()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var repositories = await AddRepositoriesAsync(fixture);
        await using (var db = fixture.TenantDb())
        {
            (await db.Memberships.SingleAsync(x => x.ActorId == fixture.Actor, Ct)).Role = MembershipRole.Member;
            db.ActorGrants.Add(new() { TenantId = fixture.Tenant, ActorId = fixture.Actor, Role = TenantRole.AccessManager });
            await db.SaveChangesAsync(Ct);
        }
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var gateway = transport.Local;
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(Create("Reader role") with
            { TenantRoles = [ServiceAccountTenantRole.RepositoryReader] }, fixture.Authority, Ct))).Code);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(Create("Reader grant") with
            { RepositoryReaderIds = [repositories.First] }, fixture.Authority, Ct))).Code);
        await using (var db = fixture.TenantDb())
        {
            db.ActorGrants.Add(new() { TenantId = fixture.Tenant, ActorId = fixture.Actor, Role = TenantRole.RepositoryAdministrator });
            await db.SaveChangesAsync(Ct);
        }
        var granted = (await gateway.InvokeAsync(Create("Authorized reader") with
            { TenantRoles = [ServiceAccountTenantRole.RepositoryReader], RepositoryReaderIds = [repositories.First] }, fixture.Authority, Ct)).ServiceAccount;
        Assert.Equal([repositories.First], granted.RepositoryReaderIds);
        await using var check = fixture.TenantDb();
        var created = await check.AuditEvents.SingleAsync(x => x.Action == "oauth.service_account.created", Ct);
        Assert.Equal("""{"tenantRoles":["repository_reader"]}""", AuditJson.Canonical(created.Detail));
        var grant = await check.AuditEvents.SingleAsync(x => x.Action == "grant.repository.added", Ct);
        Assert.Equal((created.ChangeSetId, repositories.First.ToString(CultureInfo.InvariantCulture)), (grant.ChangeSetId, grant.SubjectKey));
        var holder = await check.AuditEventReferences.SingleAsync(x => x.AuditEventId == grant.AuditEventId && x.Role != AuditReferenceRole.Subject, Ct);
        Assert.Equal((AuditReferenceRole.Holder, granted.ActorId.ToString("D")), (holder.Role, holder.Key));
    }

    [Fact]
    public async Task Service_account_key_choices_name_only_repositories_the_caller_can_see_and_count_the_others()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var repositories = await AddRepositoriesAsync(fixture);
        using var signing = new ApiKeySigningKey();
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var gateway = transport.Local;
        var service = (await gateway.InvokeAsync(Create("Two readers") with { RepositoryReaderIds = [repositories.First, repositories.Second] },
            fixture.Authority, Ct)).ServiceAccount;
        var choices = new ListApiKeyRepositoryChoicesRequest { ActorId = service.ActorId, Capabilities = [ClientScopes.RepositoriesCodeRead] };
        var administrator = await gateway.InvokeAsync(choices, fixture.Authority, Ct);
        Assert.Equal([repositories.First, repositories.Second], administrator.Repositories.Select(x => x.RepositoryId));
        Assert.Equal(0, administrator.HiddenRepositoryCount);
        var check = new CheckApiKeyRepositoriesRequest { ActorId = service.ActorId, Capabilities = choices.Capabilities, RepositoryIds = [repositories.Second, repositories.First] };
        Assert.Empty((await gateway.InvokeAsync(check, fixture.Authority, Ct)).UnavailableRepositoryIds);
        await using (var db = fixture.TenantDb())
        {
            (await db.Memberships.SingleAsync(x => x.ActorId == fixture.Actor, Ct)).Role = MembershipRole.Member;
            db.ActorGrants.Add(new() { TenantId = fixture.Tenant, ActorId = fixture.Actor, Role = TenantRole.AccessManager });
            db.RepositoryActorGrants.Add(new() { TenantId = fixture.Tenant, ActorId = fixture.Actor, RepositoryId = repositories.First, Role = RepositoryRole.Reader });
            await db.SaveChangesAsync(Ct);
        }
        var manager = await gateway.InvokeAsync(choices, fixture.Authority, Ct);
        Assert.Equal(repositories.First, Assert.Single(manager.Repositories).RepositoryId);
        Assert.Equal(1, manager.HiddenRepositoryCount);
        Assert.Equal([repositories.Second], (await gateway.InvokeAsync(check, fixture.Authority, Ct)).UnavailableRepositoryIds);
        var key = new CreateServiceAccountApiKeyRequest { ActorId = service.ActorId, Label = "Limited", Capabilities = [ClientScopes.RepositoriesCodeRead],
            RepositorySelection = new() { Mode = ResourceSelectionMode.Only, Ids = [repositories.Second] }, PublicKey = signing.Public,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(1) };
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(key, fixture.Authority, Ct))).Code);
        await gateway.InvokeAsync(key with { RepositorySelection = new() { Mode = ResourceSelectionMode.Only, Ids = [repositories.First] } }, fixture.Authority, Ct);
        await gateway.InvokeAsync(key with { Label = "Everything", RepositorySelection = ResourceKindSelection.All }, fixture.Authority, Ct);
    }

    // Disabling and reactivating each start a new access episode of the membership, so work admitted before either stops.
    [Fact]
    public async Task Disabling_suspends_membership_revokes_all_keys_and_reactivation_restores_none()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var world = await OAuthWorld.CreateAsync(fixture);
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var gateway = transport.Local;
        var account = (await gateway.InvokeAsync(Create("Automation"), fixture.Authority, Ct)).ServiceAccount;
        using var signing = new ApiKeySigningKey(); using var proof = new DpopKey();
        var keys = new[] { await ApiKeyWorld.CreateAsync(world, "First", fixture.Tenant, signing, account.ActorId),
            await ApiKeyWorld.CreateAsync(world, "Second", fixture.Tenant, signing, account.ActorId) };
        var issuer = await world.StartIssuerAsync(); using var tokenClient = issuer.Client();
        var token = await OAuthClient.AssertionAsync(tokenClient, keys[0].ClientId, signing.Assertion(keys[0].ClientId), proofKey: proof);
        Assert.True(token.Succeeded, token.Error);
        var api = await world.StartApiAsync(); using var reader = proof.Client(api, token.AccessToken!);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/v1/connection", Ct)).StatusCode);
        var listed = Assert.Single((await gateway.InvokeAsync(new ListServiceAccountsRequest(), fixture.Authority, Ct)).ServiceAccounts);
        Assert.Equal(2, listed.KeyCount);
        async Task<long> EpisodeAsync() { await using var db = fixture.TenantDb(); return (await db.Memberships.SingleAsync(x => x.ActorId == account.ActorId, Ct)).CredentialRevision; }
        var episode = await EpisodeAsync();
        var disabled = (await gateway.InvokeAsync(Change(account) with { State = ServiceAccountState.Disabled }, fixture.Authority, Ct)).ServiceAccount;
        Assert.Equal(ServiceAccountState.Disabled, disabled.State);
        Assert.Equal(episode + 1, await EpisodeAsync());
        foreach (var key in keys) { await AssertRevokedAsync(world, key); Assert.NotNull((await OAuthClient.AssertionAsync(tokenClient, key.ClientId, signing.Assertion(key.ClientId), proofKey: proof)).Error); }
        await api.WaitForFeedAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await reader.GetAsync("/api/v1/connection", Ct)).StatusCode);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => ApiKeyWorld.CreateAsync(world, "Disabled", fixture.Tenant, signing, account.ActorId))).Code);
        var restored = (await gateway.InvokeAsync(Change(disabled) with { State = ServiceAccountState.Active }, fixture.Authority, Ct)).ServiceAccount;
        Assert.Equal(ServiceAccountState.Active, restored.State);
        Assert.Equal(episode + 2, await EpisodeAsync());
        // A change that keeps the state keeps the episode.
        await gateway.InvokeAsync(Change(restored) with { Name = "Automation renamed" }, fixture.Authority, Ct);
        Assert.Equal(episode + 2, await EpisodeAsync());
        foreach (var key in keys) { await AssertRevokedAsync(world, key); Assert.NotNull((await OAuthClient.AssertionAsync(tokenClient, key.ClientId, signing.Assertion(key.ClientId), proofKey: proof)).Error); }
        Assert.Equal(HttpStatusCode.Unauthorized, (await reader.GetAsync("/api/v1/connection", Ct)).StatusCode);
        await using var check = fixture.TenantDb();
        Assert.Equal(ActorState.Active, (await check.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).SingleAsync(x => x.ActorId == account.ActorId, Ct)).State);
        Assert.Equal(MembershipState.Active, (await check.Memberships.SingleAsync(x => x.ActorId == account.ActorId, Ct)).State);
        Assert.Equal(3, await check.AuditEvents.CountAsync(x => x.Action == "oauth.service_account.changed", Ct));
    }

    [Fact]
    public async Task Failure_after_the_profile_save_rolls_back_membership_keys_audit_and_feed()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var world = await OAuthWorld.CreateAsync(fixture);
        var actor = await ApiKeyWorld.AddServiceAccountAsync(world, fixture.Tenant, "Atomic");
        using var signing = new ApiKeySigningKey();
        var key = await ApiKeyWorld.CreateAsync(world, "Atomic", fixture.Tenant, signing, actor);
        var failure = new FailProfileCommit();
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register, interceptor: failure);
        await InvocationFailures.InternalAsync<ProfileCommitFailure>(async () => await transport.Local.InvokeAsync(new ChangeServiceAccountRequest()
            { ActorId = actor, Name = "Changed", State = ServiceAccountState.Disabled, TenantRoles = [], RepositoryReaderIds = [], ExpectedRevision = 1 }, fixture.Authority, Ct));
        Assert.True(failure.Fired);
        await using var db = fixture.TenantDb();
        var profile = await db.ServiceAccounts.SingleAsync(x => x.ActorId == actor, Ct);
        Assert.Equal("Atomic", profile.Name); Assert.Equal(1, profile.Revision);
        Assert.Equal(MembershipState.Active, (await db.Memberships.SingleAsync(x => x.ActorId == actor, Ct)).State);
        Assert.Equal(1, (await db.TenantAccessStates.SingleAsync(Ct)).Revision);
        var connection = await db.ClientConnections.SingleAsync(x => x.ClientConnectionId == key.ClientConnectionId, Ct);
        Assert.True(await db.ValidAuthorizationIds().ContainsAsync(connection.AuthorizationId, Ct)); Assert.Equal(1, connection.Revision);
        Assert.Empty(await db.AuditEvents.Where(x => x.Action == "oauth.service_account.changed" || x.Action == "oauth.connection.revoked").ToArrayAsync(Ct));
        Assert.Empty(await db.ChangeFeed.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).Where(x => x.Kind == ChangeKind.TenantAccess || x.Kind == ChangeKind.ClientConnection && x.Revision > 1).ToArrayAsync(Ct));
    }

    [Fact]
    public async Task Personal_key_creation_and_rotation_are_caller_only_and_service_keys_require_management()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var world = await OAuthWorld.CreateAsync(fixture);
        using var first = new ApiKeySigningKey(); using var second = new ApiKeySigningKey();
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var gateway = transport.Local;
        var member = ClientConnectionSeed.MemberAuthority(fixture);
        var personal = (await gateway.InvokeAsync(new CreatePersonalApiKeyRequest { Label = "Member key", Capabilities = [ClientScopes.RepositoriesCodeRead],
            RepositorySelection = ResourceKindSelection.All, PublicKey = first.Public, ExpiresAt = DateTimeOffset.UtcNow.AddDays(30) }, member, Ct)).Key;
        Assert.Equal(fixture.OtherActor, personal.ActorId); Assert.Equal(fixture.Tenant, personal.TenantId);
        Assert.Equal(OAuthWorld.IssuerUri, personal.ApiBaseUri); Assert.Equal(first.Private.KeyId, personal.KeyId); Assert.Equal(1, personal.Revision);
        var replace = new ReplaceApiKeyPublicKeysRequest { ClientConnectionId = personal.ClientConnectionId, RetainKeyIds = [first.Private.KeyId!], AddPublicKeys = [second.Public], ExpectedRevision = personal.Revision };
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(replace, fixture.Authority, Ct))).Code);
        var rotated = await gateway.InvokeAsync(replace, member, Ct);
        Assert.Equal(new[] { first.Private.KeyId, second.Private.KeyId }, rotated.KeyIds); Assert.Equal(2, rotated.Revision);
        Assert.Equal(FailureCode.RevisionChanged, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(replace, member, Ct))).Code);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(replace with
            { RetainKeyIds = [], AddPublicKeys = [first.Public, first.Public], ExpectedRevision = rotated.Revision }, member, Ct))).Code);
        var service = (await gateway.InvokeAsync(Create("API service"), fixture.Authority, Ct)).ServiceAccount;
        var input = new CreateServiceAccountApiKeyRequest { ActorId = service.ActorId, Label = "Service key", Capabilities = [ClientScopes.RepositoriesCodeRead],
            RepositorySelection = ResourceKindSelection.All, PublicKey = first.Public };
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(input, member, Ct))).Code);
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(input with { ActorId = fixture.OtherActor }, fixture.Authority, Ct))).Code);
        var foreign = await ApiKeyWorld.AddServiceAccountAsync(world, fixture.OtherTenant, "Foreign");
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(input with { ActorId = foreign }, fixture.Authority, Ct))).Code);
        var serviceKey = (await gateway.InvokeAsync(input, fixture.Authority, Ct)).Key;
        Assert.Null(serviceKey.ExpiresAt); Assert.Equal(service.ActorId, serviceKey.ActorId);
        var serviceCaller = fixture.Authority with { ActorId = service.ActorId, ContinuityId = serviceKey.ClientConnectionId };
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(new CreatePersonalApiKeyRequest()
            { Label = "Wrong actor", Capabilities = input.Capabilities, RepositorySelection = input.RepositorySelection, PublicKey = first.Public,
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(1) }, serviceCaller, Ct))).Code);
        var serviceReplace = replace with { ClientConnectionId = serviceKey.ClientConnectionId, ExpectedRevision = serviceKey.Revision };
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(serviceReplace, member, Ct))).Code);
        var serviceOnly = fixture.Authority with { Permissions = new() { Tenant = TenantPermissions.ServiceAccountsWrite } };
        Assert.Equal(2, (await gateway.InvokeAsync(serviceReplace, serviceOnly, Ct)).Revision);
        await gateway.InvokeAsync(new RevokeClientConnectionRequest { ClientConnectionId = personal.ClientConnectionId }, member, Ct);
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(replace with
            { ExpectedRevision = 3 }, member, Ct))).Code);
        await using var db = fixture.TenantDb();
        Assert.Equal(fixture.OtherActor, (await db.ClientConnections.SingleAsync(x => x.ClientConnectionId == personal.ClientConnectionId, Ct)).CreatedByActorId);
        Assert.Equal(fixture.Actor, (await db.ClientConnections.SingleAsync(x => x.ClientConnectionId == serviceKey.ClientConnectionId, Ct)).CreatedByActorId);
    }

    [Fact]
    public async Task Repository_choices_use_the_target_actors_current_access_and_only_selections_enforce_it()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var repositories = await AddRepositoriesAsync(fixture);
        using var signing = new ApiKeySigningKey();
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var gateway = transport.Local;
        var member = ClientConnectionSeed.MemberAuthority(fixture);
        var own = new ListApiKeyRepositoryChoicesRequest { Capabilities = [ClientScopes.RepositoriesCodeRead] };
        Assert.Empty((await gateway.InvokeAsync(own, member, Ct)).Repositories);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(own with
            { ActorId = fixture.Actor }, member, Ct))).Code);
        var service = (await gateway.InvokeAsync(Create("Selected") with { RepositoryReaderIds = [repositories.First] }, fixture.Authority, Ct)).ServiceAccount;
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(own with
            { ActorId = service.ActorId }, member, Ct))).Code);
        var serviceChoices = await gateway.InvokeAsync(own with { ActorId = service.ActorId }, fixture.Authority, Ct);
        Assert.Equal(repositories.First, Assert.Single(serviceChoices.Repositories).RepositoryId);
        Assert.Null(serviceChoices.NextCursor);
        Assert.Equal(0, serviceChoices.HiddenRepositoryCount);
        await using (var db = fixture.TenantDb())
        {
            db.RepositoryActorGrants.Add(new() { TenantId = fixture.Tenant, ActorId = fixture.OtherActor, RepositoryId = repositories.First, Role = RepositoryRole.Reader });
            await db.SaveChangesAsync(Ct);
        }
        Assert.Equal(repositories.First, Assert.Single((await gateway.InvokeAsync(own, member, Ct)).Repositories).RepositoryId);
        var ownCheck = new CheckApiKeyRepositoriesRequest { Capabilities = own.Capabilities, RepositoryIds = [repositories.Foreign, repositories.First, repositories.Second] };
        Assert.Equal([repositories.Foreign, repositories.Second], (await gateway.InvokeAsync(ownCheck, member, Ct)).UnavailableRepositoryIds);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(ownCheck with
            { ActorId = service.ActorId }, member, Ct))).Code);
        foreach (var invalid in new[] { ownCheck with { RepositoryIds = [] }, ownCheck with { RepositoryIds = [repositories.First, repositories.First] }, ownCheck with { RepositoryIds = [0] } })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(invalid, member, Ct))).Code);
        var personal = new CreatePersonalApiKeyRequest { Label = "Selected", Capabilities = own.Capabilities, PublicKey = signing.Public,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(1), RepositorySelection = new() { Mode = ResourceSelectionMode.Only, Ids = [repositories.First] } };
        await gateway.InvokeAsync(personal, member, Ct);
        foreach (var unavailable in new[] { repositories.Second, repositories.Foreign })
            Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(personal with
                { RepositorySelection = new() { Mode = ResourceSelectionMode.Only, Ids = [unavailable] } }, member, Ct))).Code);
    }

    private static CreateServiceAccountRequest Create(string name) => new() { Name = name, Description = "Build integration", TenantRoles = [], RepositoryReaderIds = [] };
    private static ChangeServiceAccountRequest Change(ServiceAccountSummary account) => new() { ActorId = account.ActorId, Name = account.Name, Description = account.Description,
        State = account.State, TenantRoles = account.TenantRoles, RepositoryReaderIds = account.RepositoryReaderIds, ExpectedRevision = account.Revision };
    private static async Task<(long First, long Second, long Foreign)> AddRepositoriesAsync(IdentityFixture fixture)
    {
        await using var db = fixture.SystemDb();
        var repositories = Enumerable.Range(1, 3).Select(id => new Repository { TenantId = id == 3 ? fixture.OtherTenant : fixture.Tenant,
            CurrentName = "Repository " + id, ForgeOrigin = "https://forge.test", ExternalRepositoryId = id.ToString(), CloneUrl = "https://forge.test/" + id }).ToArray();
        db.Repositories.AddRange(repositories);
        await db.SaveChangesAsync(Ct);
        return (repositories[0].RepositoryId, repositories[1].RepositoryId, repositories[2].RepositoryId);
    }
    private sealed class ProfileCommitFailure : Exception;
    private sealed class FailProfileCommit : SaveChangesInterceptor
    {
        public bool Fired { get; private set; }
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<AuditEvent>().Any(x => x.Entity.Action == "oauth.service_account.changed"))
            { Fired = true; throw new ProfileCommitFailure(); }
            return ValueTask.FromResult(result);
        }
    }

    private static Task AssertRevokedAsync(OAuthWorld world, Corfedo.Contracts.Identity.ApiKeyCreated key) => world.OperatorServicesAsync(async services =>
    {
        var db = services.GetRequiredService<CorfedoDbContext>();
        var connection = await db.ClientConnectionsInScope().SingleAsync(x => x.ClientConnectionId == key.ClientConnectionId, Ct);
        Assert.False(await db.ValidAuthorizationIds().ContainsAsync(connection.AuthorizationId, Ct));
        var manager = services.GetRequiredService<IOpenIddictApplicationManager>();
        var app = (await manager.FindByClientIdAsync(key.ClientId, Ct))!;
        Assert.Equal(OpenIddictConstants.ClientTypes.Confidential, await manager.GetClientTypeAsync(app, Ct));
        var permissions = await manager.GetPermissionsAsync(app, Ct);
        Assert.DoesNotContain(permissions, x => x.StartsWith("ept:", StringComparison.Ordinal) || x.StartsWith("gt:", StringComparison.Ordinal));
        Assert.Single((await manager.GetJsonWebKeySetAsync(app, Ct))!.Keys);
        return 0;
    });
}
