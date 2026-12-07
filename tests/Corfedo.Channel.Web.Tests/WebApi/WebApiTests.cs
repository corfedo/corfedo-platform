using Corfedo.Contracts.Execution;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Changes;
using Corfedo.Testing.Processes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Web.Tests.WebApi;

[Trait("Category", "Integration")]
// Tests take a workspace of their own on hosts the class shares. Those that read every operation the Gateway dispatched, change the change
// feed's settings or stop its listener, spend the sign-in rate limit or name the installation's workspace create dedicated hosts.
public sealed class WebApiTests(BrowserHosts hosts) : IClassFixture<BrowserHosts>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter() } };

    [Fact]
    public async Task Actual_browser_routes_require_current_authority_and_antiforgery_across_replicas()
    {
        await using var f = await hosts.WorkspaceAsync(true);
        using var anonymous = await f.Get("/web-api/session");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Null(anonymous.Headers.Location);
        Assert.Equal("no-store", anonymous.Headers.CacheControl!.ToString());
        Assert.Equal("unauthenticated", (await anonymous.Content.ReadFromJsonAsync<BrowserFailure>(cancellationToken: TestContext.Current.CancellationToken))!.Error);
        await f.LoginAsync();
        var session = await f.SessionAsync();
        Assert.Equal(f.Tenant, session.TenantId);
        Assert.Equal(new BrowserWorkspace { TenantId = f.Tenant, Name = "Team", Origin = $"https://{f.Slug}.corfedo.test/" }, Assert.Single(session.Workspaces));
        Assert.Equal("https://app.corfedo.test/", session.FinderOrigin);
        using var firstOverview = await f.Get(f.WorkspacePath);
        Assert.Equal(HttpStatusCode.OK, firstOverview.StatusCode);
        var overview = await firstOverview.Content.ReadFromJsonAsync<BrowserTenantOverview>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains("MembersWrite", overview!.Permissions);
        Assert.Equal("1", overview.AccessRevision);
        using var forgedLogout = await f.Post("/web-api/logout", new { });
        Assert.Equal(HttpStatusCode.BadRequest, forgedLogout.StatusCode);
        var change = new BrowserMemberChange { Role = BrowserMemberRole.Administrator, State = BrowserMemberState.Active, ExpectedAccessRevision = "1" };
        using var forgedChange = await f.Post(f.TenantPath + $"/members/{session.ActorId}", change);
        Assert.Equal(HttpStatusCode.BadRequest, forgedChange.StatusCode);
        using var changedResponse = await f.Post(f.TenantPath + $"/members/{session.ActorId}", change, session.AntiforgeryToken, second: true);
        Assert.Equal(HttpStatusCode.OK, changedResponse.StatusCode);
        Assert.Equal("no-store", changedResponse.Headers.CacheControl!.ToString());
        Assert.Equal("1", (await changedResponse.Content.ReadFromJsonAsync<BrowserAccessChanged>(Json, TestContext.Current.CancellationToken))!.AccessRevision);
        using var conflict = await f.Post(f.TenantPath + $"/members/{session.ActorId}", change with { ExpectedAccessRevision = "2" }, session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        using var logout = await f.Post("/web-api/logout", new { }, session.AntiforgeryToken, second: true);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        // The first replica holds the ticket and session; the revocation reaches it through the change feed within its staleness bound.
        await Eventual.UntilAsync(async () => { using var after = await f.Get(f.WorkspacePath); return after.StatusCode == HttpStatusCode.Unauthorized; },
            "logout on the other replica", TimeSpan.FromSeconds(10));
        await using var db = f.Web.SystemDb();
        Assert.NotNull((await db.AuthenticationSessions.SingleAsync(x => x.ActorId == session.ActorId, TestContext.Current.CancellationToken)).RevokedAt);
        // The sign-out audit entry carries the correlation the response returned.
        Assert.Equal(Correlation(logout), (await db.AuditEvents.IgnoreQueryFilters().SingleAsync(x => x.Action == "session.revoked" && x.ActorId == session.ActorId, TestContext.Current.CancellationToken)).CorrelationId);
    }

    [Fact]
    public async Task Admission_failures_answer_with_the_browser_failure_of_the_endpoint_credential()
    {
        await using var f = await hosts.WorkspaceAsync(false);
        using var secured = await f.Get(f.WorkspacePath);
        Assert.Equal(HttpStatusCode.Unauthorized, secured.StatusCode);
        Assert.Empty(secured.Headers.WwwAuthenticate);
        Assert.Equal(new BrowserFailure { Error = "unauthenticated", Message = "A current browser session is required." },
            await secured.Content.ReadFromJsonAsync<BrowserFailure>(TestContext.Current.CancellationToken));
        // The session endpoints authorize the cookie alone and answer without one in the same format.
        using var session = await f.Get("/web-api/session");
        Assert.Equal(HttpStatusCode.Unauthorized, session.StatusCode);
        Assert.Equal(new BrowserFailure { Error = "unauthenticated", Message = "A current authorized browser session is required." },
            await session.Content.ReadFromJsonAsync<BrowserFailure>(TestContext.Current.CancellationToken));
        using var setup = await f.Get($"/web-api/setup/connections/{Guid.NewGuid()}/test");
        Assert.Equal(HttpStatusCode.Unauthorized, setup.StatusCode);
        Assert.Empty(setup.Headers.WwwAuthenticate);
        Assert.Equal(new BrowserFailure { Error = "unauthenticated", Message = "The setup session has ended. Start again." },
            await setup.Content.ReadFromJsonAsync<BrowserFailure>(TestContext.Current.CancellationToken));
    }

    private static Guid Correlation(HttpResponseMessage response) => Guid.ParseExact(response.Headers.GetValues("X-Correlation-ID").Single(), "D");

    [Fact]
    public async Task Sign_in_admits_new_members_and_member_changes_and_removal_follow_gateway_permissions_and_revision()
    {
        await using var f = await hosts.WorkspaceAsync(true);
        await f.LoginAsync();
        var session = await f.SessionAsync();
        // The session names the person from the identity provider's claims.
        Assert.Equal(("OIDC User", "user@example.test"), (session.DisplayName, session.Email));
        using (var logout = await f.Post("/web-api/logout", new { }, session.AntiforgeryToken)) Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        // The connection has no admission conditions, so a new person becomes an active Member with no management permissions.
        var recipientSubject = "recipient-" + f.Tenant.ToString("N");
        await f.LoginAsync(recipientSubject);
        var recipient = await f.SessionAsync();
        Assert.Equal(f.Tenant, Assert.Single(recipient.Workspaces).TenantId);
        Assert.Equal(BrowserMemberStanding.Active, recipient.Standing);
        using (var denied = await f.Get(f.TenantPath + "/members")) Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using (var recipientLogout = await f.Post("/web-api/logout", new { }, recipient.AntiforgeryToken)) Assert.Equal(HttpStatusCode.NoContent, recipientLogout.StatusCode);
        await f.LoginAsync();
        var admin = await f.SessionAsync();
        using var membersResponse = await f.Get(f.TenantPath + "/members");
        var members = (await membersResponse.Content.ReadFromJsonAsync<BrowserMemberPage>(Json, cancellationToken: TestContext.Current.CancellationToken))!;
        Assert.Equal(2, members.Members.Count);
        using var changed = await f.Post(f.TenantPath + $"/members/{recipient.ActorId}", new BrowserMemberChange
            { Role = BrowserMemberRole.Member, State = BrowserMemberState.Suspended, ExpectedAccessRevision = members.AccessRevision }, admin.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        var suspendedRevision = (await changed.Content.ReadFromJsonAsync<BrowserAccessChanged>(Json, TestContext.Current.CancellationToken))!.AccessRevision;
        using var badRevision = await f.Post(f.TenantPath + $"/members/{recipient.ActorId}", new BrowserMemberChange
            { Role = BrowserMemberRole.Member, State = BrowserMemberState.Active, ExpectedAccessRevision = "1e9" }, admin.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.BadRequest, badRevision.StatusCode);
        // The only administrator can neither suspend nor remove themselves.
        using (var lockout = await f.Post(f.TenantPath + $"/members/{admin.ActorId}/remove", new BrowserMemberRemove { ExpectedAccessRevision = suspendedRevision },
            admin.AntiforgeryToken)) Assert.Equal(HttpStatusCode.Conflict, lockout.StatusCode);
        // Signing in again leaves a suspended member suspended.
        using (var adminLogout = await f.Post("/web-api/logout", new { }, admin.AntiforgeryToken)) Assert.Equal(HttpStatusCode.NoContent, adminLogout.StatusCode);
        await f.LoginAsync(recipientSubject);
        var suspended = await f.SessionAsync();
        Assert.Empty(suspended.Workspaces);
        Assert.Equal(BrowserMemberStanding.Suspended, suspended.Standing);
        await f.LoginAsync();
        admin = await f.SessionAsync();
        using (var removed = await f.Post(f.TenantPath + $"/members/{recipient.ActorId}/remove", new BrowserMemberRemove { ExpectedAccessRevision = suspendedRevision },
            admin.AntiforgeryToken)) Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
        using (var after = await f.Get(f.TenantPath + "/members"))
            Assert.Equal(admin.ActorId, Assert.Single((await after.Content.ReadFromJsonAsync<BrowserMemberPage>(Json, TestContext.Current.CancellationToken))!.Members).ActorId);
        await using var db = f.Web.SystemDb();
        Assert.All(await db.AuthenticationSessions.Where(x => x.ActorId == recipient.ActorId).ToListAsync(TestContext.Current.CancellationToken),
            x => Assert.NotNull(x.RevokedAt));
    }

    [Fact]
    public async Task Explicit_login_rejects_unsafe_return_paths_and_connections_the_workspace_does_not_admit()
    {
        await using var f = await hosts.WorkspaceAsync(false);
        foreach (var path in new[] { "https://evil.test/", "//evil.test", "/\\evil.test", "/\nLocation:evil", "relative" })
        {
            using var response = await f.Get($"/web-api/login/{f.ConnectionId}?returnUrl=" + Uri.EscapeDataString(path));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Null(response.Headers.Location);
        }
        using (var unlinked = await f.Get($"/web-api/login/{Guid.NewGuid()}?returnUrl=/settings%3Ftab%3D1"))
        {
            Assert.Equal(HttpStatusCode.Redirect, unlinked.StatusCode);
            Assert.Equal("/settings?tab=1&signin=unavailable", unlinked.Headers.Location!.OriginalString);
        }
        await f.LoginAsync();
        using var unsupported = await f.Get("/web-api/proxy?url=https://example.test");
        Assert.Equal(HttpStatusCode.NotFound, unsupported.StatusCode);
    }

    [Fact]
    public async Task Antiforgery_token_is_bound_to_login_session_even_for_the_same_actor()
    {
        await using var f = await hosts.WorkspaceAsync(false);
        await f.LoginAsync();
        var first = await f.SessionAsync();
        await f.LoginAsync();
        var second = await f.SessionAsync();
        Assert.Equal(first.ActorId, second.ActorId);
        Assert.NotEqual(first.SessionId, second.SessionId);
        using var stale = await f.Post("/web-api/logout", new { }, first.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
        using var current = await f.Post("/web-api/logout", new { }, second.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.NoContent, current.StatusCode);
    }

    [Fact]
    public async Task Browser_manifest_equals_the_operations_dispatched_by_real_routes()
    {
        await using var f = await BrowserFixture.CreateAsync(true);
        await f.LoginAsync();
        var session = await f.SessionAsync();
        foreach (var suffix in new[] { "/workspace", "/members", "/directory", "/client-connections", "/client-access", "/client-policy", "/network-policy", "/api-keys/policy", "/api-key-policy", "/service-accounts" })
        {
            using var response = await f.Get(f.TenantPath + suffix);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        using var removed = await f.Post(f.TenantPath + $"/members/{Guid.NewGuid()}/remove", new BrowserMemberRemove { ExpectedAccessRevision = "1" },
            session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.NotFound, removed.StatusCode);
        using var rejoin = await f.Post(f.TenantPath + $"/members/{Guid.NewGuid()}/allow-rejoin", new BrowserMemberRemove { ExpectedAccessRevision = "1" },
            session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.NotFound, rejoin.StatusCode);
        using var changed = await f.Post(f.TenantPath + $"/members/{session.ActorId}", new BrowserMemberChange
            { Role = BrowserMemberRole.Member, State = BrowserMemberState.Active, ExpectedAccessRevision = "1" }, session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        using var connection = await f.Post(f.TenantPath + $"/client-connections/{Guid.NewGuid()}/revoke", new { }, session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.NotFound, connection.StatusCode);
        using var clientPolicy = await f.Post(f.TenantPath + "/client-policy", new BrowserClientPolicySet
            { ApiAccess = BrowserChannelAccess.AllMembers, ApiGroups = [], McpAccess = BrowserChannelAccess.AllMembers, McpGroups = [], McpClients = BrowserMcpClientSelection.Selected, SelectedMcpClients = ["claude-code", "https://agent.example/client.json"],
                ExpectedRevision = "0" }, session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.OK, clientPolicy.StatusCode);
        var policy = (await clientPolicy.Content.ReadFromJsonAsync<BrowserClientPolicy>(Json, TestContext.Current.CancellationToken))!;
        Assert.Equal((BrowserMcpClientSelection.Selected, "1"), (policy.McpClients, policy.Revision));
        Assert.Contains(policy.Catalogue, x => x.Name == "claude-code");
        using var stalePolicy = await f.Post(f.TenantPath + "/client-policy", new BrowserClientPolicySet
            { ApiAccess = BrowserChannelAccess.AllMembers, ApiGroups = [], McpAccess = BrowserChannelAccess.AllMembers, McpGroups = [], McpClients = BrowserMcpClientSelection.All, SelectedMcpClients = [], ExpectedRevision = "0" }, session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.Conflict, stalePolicy.StatusCode);
        using var unknownClient = await f.Post(f.TenantPath + "/client-policy", new BrowserClientPolicySet
            { ApiAccess = BrowserChannelAccess.AllMembers, ApiGroups = [], McpAccess = BrowserChannelAccess.AllMembers, McpGroups = [], McpClients = BrowserMcpClientSelection.Selected, SelectedMcpClients = ["not-in-catalogue"], ExpectedRevision = "1" }, session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.BadRequest, unknownClient.StatusCode);
        using var serviceCreated = await f.Post(f.TenantPath + "/service-accounts", new BrowserServiceAccountCreate
            { Name = "Manifest", TenantRoles = [], RepositoryReaderIds = [] }, session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.Created, serviceCreated.StatusCode);
        var service = (await serviceCreated.Content.ReadFromJsonAsync<BrowserServiceAccount>(Json, TestContext.Current.CancellationToken))!;
        using (var found = await f.Get(f.TenantPath + "/directory?q=MANIFEST&kind=ServiceAccount&kind=Group&limit=5"))
        {
            using var json = JsonDocument.Parse(await found.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            var entry = Assert.Single(json.RootElement.GetProperty("entries").EnumerateArray());
            Assert.Equal(("ServiceAccount", service.ActorId.ToString(), "Manifest"),
                (entry.GetProperty("kind").GetString(), entry.GetProperty("id").GetString(), entry.GetProperty("name").GetString()));
        }
        using (var serviceRead = await f.Get(f.TenantPath + $"/service-accounts/{service.ActorId}"))
            Assert.Equal(service.Revision, (await serviceRead.Content.ReadFromJsonAsync<BrowserServiceAccount>(Json, TestContext.Current.CancellationToken))!.Revision);
        using var serviceChanged = await f.Post(f.TenantPath + $"/service-accounts/{service.ActorId}", new BrowserServiceAccountChange
            { Name = service.Name, State = BrowserServiceAccountState.Disabled, TenantRoles = [], RepositoryReaderIds = [], ExpectedRevision = service.Revision }, session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.OK, serviceChanged.StatusCode);
        using var signing = new ApiKeySigningKey();
        using var choices = await f.Get(f.TenantPath + "/api-keys/repository-choices?capabilities=corfedo:repositories:code:read");
        Assert.Equal(HttpStatusCode.OK, choices.StatusCode);
        using var checkedRepositories = await f.Post(f.TenantPath + "/api-keys/repository-check", new BrowserApiKeyRepositoryCheck
            { Capabilities = ["corfedo:repositories:code:read"], RepositoryIds = ["1"] }, session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.OK, checkedRepositories.StatusCode);
        using var personalCreated = await f.Post(f.TenantPath + "/api-keys", new BrowserPersonalApiKeyCreate
            { Label = "Manifest", Capabilities = ["corfedo:repositories:code:read"], RepositorySelection = new() { Mode = BrowserRepositorySelectionMode.All, RepositoryIds = [] },
                PublicKey = signing.Public, ExpiresAt = DateTimeOffset.UtcNow.AddDays(1) }, session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.Created, personalCreated.StatusCode);
        var key = (await personalCreated.Content.ReadFromJsonAsync<BrowserApiKeyCreated>(Json, TestContext.Current.CancellationToken))!;
        using var rotated = await f.Post(f.TenantPath + $"/api-keys/{key.ClientConnectionId}/public-keys", new BrowserApiKeyPublicKeysReplace
            { RetainKeyIds = [signing.Private.KeyId!], AddPublicKeys = [], ExpectedRevision = key.Revision }, session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);
        using var keyNetworks = await f.Post(f.TenantPath + $"/api-keys/{key.ClientConnectionId}/networks", new BrowserApiKeyNetworksSet
            { Networks = ["10.0.0.0/8"], ExpectedRevision = (await rotated.Content.ReadFromJsonAsync<BrowserApiKeyKeysChanged>(Json, TestContext.Current.CancellationToken))!.Revision },
            session.AntiforgeryToken);
        Assert.Equal(["10.0.0.0/8"], (await keyNetworks.Content.ReadFromJsonAsync<BrowserApiKeyNetworksChanged>(Json, TestContext.Current.CancellationToken))!.Networks);
        using var networkPolicy = await f.Post(f.TenantPath + "/network-policy", new BrowserNetworkPolicySet { Networks = ["127.0.0.1", "::1"], ExpectedRevision = "0" },
            session.AntiforgeryToken);
        Assert.Equal(["127.0.0.1/32", "::1/128"], (await networkPolicy.Content.ReadFromJsonAsync<BrowserNetworkPolicy>(Json, TestContext.Current.CancellationToken))!.Networks);
        using var networkPolicyOff = await f.Post(f.TenantPath + "/network-policy", new BrowserNetworkPolicySet { Networks = null, ExpectedRevision = "1" },
            session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.OK, networkPolicyOff.StatusCode);
        using var serviceKeyCreated = await f.Post(f.TenantPath + $"/service-accounts/{service.ActorId}/api-keys", new BrowserServiceAccountApiKeyCreate
            { Label = "Disabled", Capabilities = ["corfedo:repositories:code:read"], RepositorySelection = new() { Mode = BrowserRepositorySelectionMode.All, RepositoryIds = [] }, PublicKey = signing.Public }, session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.BadRequest, serviceKeyCreated.StatusCode);
        using var tenantPolicy = await f.Post(f.TenantPath + "/api-key-policy", new BrowserTenantApiKeyPolicySet
            { PersonalApiKeys = BrowserTenantApiKeySetting.Inherit, ExpectedRevision = policy.Revision }, session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.OK, tenantPolicy.StatusCode);
        using var memberPolicy = await f.Post(f.TenantPath + $"/members/{session.ActorId}/api-key-policy", new BrowserMemberApiKeyPolicySet
            { PersonalApiKeys = BrowserPersonalApiKeyOverride.Inherit, ExpectedAccessRevision = "3" }, session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.OK, memberPolicy.StatusCode);
        using var slug = await f.Post(f.TenantPath + "/workspace/slug", new BrowserTenantSlug { Slug = "team" }, session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.OK, slug.StatusCode);
        using var diagnostics = await f.Post(f.TenantPath + "/settings/search-diagnostics",
            new BrowserSearchDiagnosticsChange { Setting = BrowserSearchDiagnosticsSetting.Everyone }, session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.OK, diagnostics.StatusCode);
        using var addresses = await f.Post(f.TenantPath + "/settings/network-addresses", new BrowserNetworkAddressesChange { Show = true }, session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.OK, addresses.StatusCode);
        using (var masking = await f.Post(f.TenantPath + "/settings/credential-masking", new BrowserCredentialMaskingChange { Enabled = false },
            session.AntiforgeryToken))
            Assert.False((await Read<BrowserCredentialMaskingChange>(masking)).Enabled);
        // The listing flags entries made by the installation's system actor, which the setup routes below also need.
        await using (var db = f.Web.SystemDb())
        {
            db.Actors.Add(new() { ActorId = Guid.NewGuid(), Kind = ActorKind.System });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        using (var audit = await f.Get(f.TenantPath + "/audit?category=Access&category=SignIn&limit=100"))
        {
            Assert.Equal(HttpStatusCode.OK, audit.StatusCode);
            Assert.Contains((await audit.Content.ReadFromJsonAsync<BrowserAuditPage>(Json, TestContext.Current.CancellationToken))!.Events,
                x => x.Action == "tenant.settings.network_addresses.changed");
        }
        using (var recent = await f.Get(f.TenantPath + "/audit/recent-changes?limit=5"))
        {
            Assert.Equal(HttpStatusCode.OK, recent.StatusCode);
            Assert.Contains((await recent.Content.ReadFromJsonAsync<BrowserRecentAuditChanges>(Json, TestContext.Current.CancellationToken))!.Events,
                x => x.Action == "tenant.settings.network_addresses.changed");
        }
        using var groupCreated = await f.Post(f.TenantPath + "/groups", new BrowserGroupCreate { Name = "Manifest" }, session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.Created, groupCreated.StatusCode);
        var group = (await groupCreated.Content.ReadFromJsonAsync<BrowserGroupChanged>(Json, TestContext.Current.CancellationToken))!;
        var groupPath = f.TenantPath + $"/groups/{group.GroupId}";
        using (var groups = await f.Get(f.TenantPath + "/groups?q=manifest&limit=5"))
            Assert.Equal(group.GroupId, Assert.Single((await groups.Content.ReadFromJsonAsync<BrowserGroupPage>(Json, TestContext.Current.CancellationToken))!.Groups).GroupId);
        using var renamed = await f.Post(groupPath, new BrowserGroupChange { Name = "Manifest group", Description = "Release reviewers", ExpectedRevision = group.Revision }, session.AntiforgeryToken);
        group = (await renamed.Content.ReadFromJsonAsync<BrowserGroupChanged>(Json, TestContext.Current.CancellationToken))!;
        using var membersChanged = await f.Post(groupPath + "/members", new BrowserGroupMembersChange { Add = [session.ActorId], ExpectedRevision = group.Revision },
            session.AntiforgeryToken);
        group = (await membersChanged.Content.ReadFromJsonAsync<BrowserGroupChanged>(Json, TestContext.Current.CancellationToken))!;
        using (var members = await f.Get(groupPath + "/members"))
            Assert.Equal(session.ActorId, Assert.Single((await members.Content.ReadFromJsonAsync<BrowserGroupMemberPage>(Json, TestContext.Current.CancellationToken))!.Members).ActorId);
        using var rolesSet = await f.Post(groupPath + "/roles", new BrowserGroupRolesSet { Roles = [BrowserGroupTenantRole.RepositoryReader], ExpectedRevision = group.Revision },
            session.AntiforgeryToken);
        group = (await rolesSet.Content.ReadFromJsonAsync<BrowserGroupChanged>(Json, TestContext.Current.CancellationToken))!;
        // Making a manual group manual changes nothing and keeps its members.
        using (var source = await f.Post(groupPath + "/source", new BrowserGroupSourceChange { ExpectedRevision = group.Revision }, session.AntiforgeryToken))
        {
            var unchanged = (await source.Content.ReadFromJsonAsync<BrowserGroupSourceChanged>(Json, TestContext.Current.CancellationToken))!;
            Assert.Equal((group.Revision, 0), (unchanged.Revision, unchanged.RemovedMemberCount));
        }
        using (var detail = await f.Get(groupPath))
        {
            var read = (await detail.Content.ReadFromJsonAsync<BrowserGroup>(Json, TestContext.Current.CancellationToken))!;
            Assert.Equal(("Manifest group", "Release reviewers", 1), (read.Group.Name, read.Group.Description, read.Group.MemberCount));
            Assert.Equal([BrowserGroupTenantRole.RepositoryReader], read.TenantRoles);
            Assert.Equal([BrowserGroupTenantRole.RepositoryReader], read.Group.TenantRoles);
            using var unknownRepositories = await f.Post(groupPath + "/repositories", new BrowserGroupRepositoriesChange { ExpectedAccessRevision = read.AccessRevision,
                Add = [new() { RepositoryId = "999999", Role = BrowserGroupRepositoryRole.Reader }] }, session.AntiforgeryToken);
            Assert.Equal(HttpStatusCode.NotFound, unknownRepositories.StatusCode);
        }
        using (var filtered = await f.Get(f.TenantPath + $"/members?q=&role=Administrator&kind=User&groupId={group.GroupId}&limit=5"))
            Assert.Equal(session.ActorId, Assert.Single((await filtered.Content.ReadFromJsonAsync<BrowserMemberPage>(Json, TestContext.Current.CancellationToken))!.Members).ActorId);
        using (var member = await f.Get(f.TenantPath + $"/members/{session.ActorId}"))
        {
            var detail = (await member.Content.ReadFromJsonAsync<BrowserMemberDetail>(Json, TestContext.Current.CancellationToken))!;
            var held = Assert.Single(detail.TenantRoles);
            Assert.Equal((BrowserGroupTenantRole.RepositoryReader, group.GroupId), (held.Role, held.Group!.GroupId));
        }
        using (var repositoryAccess = await f.Get(f.TenantPath + $"/members/{session.ActorId}/repository-access?q=x&limit=5"))
        {
            var page = (await repositoryAccess.Content.ReadFromJsonAsync<BrowserMemberRepositoryAccessPage>(Json, TestContext.Current.CancellationToken))!;
            Assert.Contains(page.Everywhere, x => x is { Kind: BrowserAccessSourceKind.GroupTenantRole, TenantRole: BrowserGroupTenantRole.RepositoryReader });
            Assert.Empty(page.Repositories);
        }
        using var groupDeleted = await f.Post(groupPath + "/delete", new BrowserGroupDelete { ExpectedRevision = group.Revision }, session.AntiforgeryToken);
        var deleted = (await groupDeleted.Content.ReadFromJsonAsync<BrowserGroupDeleted>(Json, TestContext.Current.CancellationToken))!;
        Assert.Equal((1, 1), (deleted.RemovedMemberCount, deleted.RemovedTenantRoleCount));
        // Repository access routes dispatch their operations; repository authorization refuses an unknown repository without
        // revealing whether it exists.
        var unknownRepository = f.TenantPath + "/repositories/999999/access";
        using (var repositoryAccess = await f.Get(unknownRepository)) Assert.Equal(HttpStatusCode.Forbidden, repositoryAccess.StatusCode);
        using (var explained = await f.Get(unknownRepository + $"/{session.ActorId}")) Assert.Equal(HttpStatusCode.Forbidden, explained.StatusCode);
        using (var candidates = await f.Get(unknownRepository + "/candidates?q=manifest&kind=User&kind=Group&limit=5"))
            Assert.Equal(HttpStatusCode.Forbidden, candidates.StatusCode);
        using (var repositoryChanged = await f.Post(unknownRepository, new BrowserRepositoryAccessChange { ExpectedAccessRevision = "1",
            Add = [new() { Kind = BrowserAccessSubjectKind.User, Id = session.ActorId, Role = BrowserGroupRepositoryRole.Reader }] }, session.AntiforgeryToken))
            Assert.Equal(HttpStatusCode.Forbidden, repositoryChanged.StatusCode);
        using (var baseRole = await f.Post(f.TenantPath + "/settings/base-repository-role", new BrowserBaseRepositoryRoleSet
            { Role = BrowserBaseRepositoryRole.Reader, ExpectedAccessRevision = "1" }, session.AntiforgeryToken))
            Assert.Equal(HttpStatusCode.Conflict, baseRole.StatusCode);
        // Sign-in connection routes. Only the fixture's connection has a secret the Web servers can read, so its candidate is the one tested.
        var signIn = f.TenantPath + "/settings/sign-in";
        var own = f.TenantPath + $"/settings/sign-in/{f.Web.ConnectionId}";
        async Task<T> Read<T>(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<T>(Json, TestContext.Current.CancellationToken))!;
        }
        using (var listed = await f.Get(signIn))
            Assert.Contains((await Read<BrowserSignInConnections>(listed)).Connections, x => x.ConnectionId == f.Web.ConnectionId && x.Allowed);
        BrowserSignInConnection signInDetail;
        using (var read = await f.Get(own)) signInDetail = await Read<BrowserSignInConnection>(read);
        Assert.EndsWith($"/oauth/callback/{f.Web.ConnectionId:N}", signInDetail.CallbackUrl);
        var configuration = signInDetail.Working!.Configuration;
        using (var created = await f.Post(signIn, new BrowserSignInConnectionCreate { Name = "Manifest", Configuration = configuration, ClientSecret = "manifest-secret" },
            session.AntiforgeryToken))
        {
            var draft = await Read<BrowserSignInConnectionChanged>(created);
            using var secretRotated = await f.Post(signIn + $"/{draft.ConnectionId}/secret",
                new BrowserSignInSecretRotation { ExpectedRevision = draft.Revision, ClientSecret = "rotated-secret" }, session.AntiforgeryToken);
            Assert.Equal(HttpStatusCode.OK, secretRotated.StatusCode);
            using var draftRemoved = await f.Post(signIn + $"/{draft.ConnectionId}/remove",
                new BrowserSignInConnectionTransition { ExpectedRevision = (await Read<BrowserSignInConnectionChanged>(secretRotated)).Revision }, session.AntiforgeryToken);
            Assert.Equal(HttpStatusCode.NoContent, draftRemoved.StatusCode);
        }
        // A changed display-name claim without a new secret keeps the readable secret for the candidate.
        using (var candidate = await f.Post(own, new BrowserSignInConnectionChange { ExpectedRevision = signInDetail.Connection.Revision, Name = signInDetail.Connection.Name,
            Configuration = configuration with { DisplayNameClaim = configuration.DisplayNameClaim == "email" ? "name" : "email" } }, session.AntiforgeryToken))
            Assert.Equal(BrowserSignInState.Enabled, (await Read<BrowserSignInConnectionChanged>(candidate)).State);
        // The test sign-in runs once the replica's connection snapshot holds the candidate, and returns without a new session.
        await Eventual.UntilAsync(async () =>
        {
            using var tested = await f.Web.CompleteAsync(await f.Web.BeginAsync(f.Address(f.Web.First, own + "/test?returnUrl=/").AbsoluteUri));
            return tested.StatusCode == HttpStatusCode.Redirect && tested.Headers.Location?.ToString() == "/";
        }, "the test sign-in of the candidate");
        using (var read = await f.Get(own)) signInDetail = await Read<BrowserSignInConnection>(read);
        Assert.True(signInDetail.LastTest is { ResolvedToTester: true, Admitted: true, KeepsAdministrator: true });
        using (var activated = await f.Post(own + "/activate", new BrowserSignInConnectionTransition { ExpectedRevision = signInDetail.Connection.Revision }, session.AntiforgeryToken))
            signInDetail = signInDetail with { Connection = signInDetail.Connection with { Revision = (await Read<BrowserSignInConnectionChanged>(activated)).Revision } };
        // Disabling the only connection the administrator signs in through is refused.
        using (var disabled = await f.Post(own + "/disable", new BrowserSignInConnectionTransition { ExpectedRevision = signInDetail.Connection.Revision }, session.AntiforgeryToken))
            Assert.Equal(HttpStatusCode.Conflict, disabled.StatusCode);
        BrowserSignInConnections connections;
        using (var listed = await f.Get(signIn)) connections = await Read<BrowserSignInConnections>(listed);
        using (var allowed = await f.Post(signIn + "/allowed", new BrowserAllowedSignInConnections
            { Allowed = [f.Web.ConnectionId], Preferred = f.Web.ConnectionId, ExpectedAccessRevision = connections.AccessRevision }, session.AntiforgeryToken))
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        // Provisioning routes: a draft directory of the fixture's connection, a credential shown once and revoked, and a proof sign-in through
        // the working revision that reaches no provisioned user, so the directory stays a draft.
        var provisioning = own + "/provisioning";
        BrowserScimDirectoryChanged directory;
        using (var created = await f.Post(provisioning, new { }, session.AntiforgeryToken)) directory = await Read<BrowserScimDirectoryChanged>(created);
        Assert.Equal(BrowserScimState.Draft, directory.State);
        var directoryPath = provisioning + $"/{directory.DirectoryId}";
        BrowserScimCredentialCreated credential;
        using (var created = await f.Post(directoryPath + "/credentials", new BrowserScimCredentialCreate(), session.AntiforgeryToken))
            credential = await Read<BrowserScimCredentialCreated>(created);
        Assert.Equal(43, credential.Token.Length);
        using (var revoked = await f.Post(directoryPath + $"/credentials/{credential.CredentialId}/revoke", new { }, session.AntiforgeryToken))
            Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        using (var proved = await f.Web.CompleteAsync(await f.Web.BeginAsync(f.Address(f.Web.First, directoryPath + "/proof?returnUrl=/").AbsoluteUri)))
            Assert.Equal((HttpStatusCode.Redirect, "/"), (proved.StatusCode, proved.Headers.Location?.ToString()));
        BrowserScimDirectory provisioned;
        using (var read = await f.Get(provisioning)) provisioned = (await Read<BrowserScimProvisioning>(read)).Directory!;
        Assert.False(provisioned.LastProof!.Matched);
        Assert.Equal(f.Address(f.Web.First, $"/scim/v2/{directory.DirectoryId:D}/").AbsoluteUri, provisioned.Url);
        using (var syncing = await f.Post(directoryPath + "/state", new BrowserScimStateChange { ExpectedRevision = provisioned.Revision, State = BrowserScimState.Syncing },
            session.AntiforgeryToken))
            Assert.Equal(HttpStatusCode.Conflict, syncing.StatusCode);
        // The administrator signed in through the connection without a directory user, so Required would keep them out; a draft cannot require it.
        BrowserScimCoverage coverage;
        using (var read = await f.Get(directoryPath + "/coverage")) coverage = await Read<BrowserScimCoverage>(read);
        Assert.Contains(coverage.Members, x => x.Administrator);
        using (var required = await f.Post(directoryPath + "/state", new BrowserScimStateChange
            { ExpectedRevision = provisioned.Revision, State = BrowserScimState.Required, ExpectedAccessRevision = coverage.AccessRevision }, session.AntiforgeryToken))
            Assert.Equal(HttpStatusCode.Conflict, required.StatusCode);
        // Offering a group that does not exist, and withdrawing an offer that was never made, are refused.
        using (var offered = await f.Post(directoryPath + "/handovers", new BrowserScimHandoverCreate { GroupId = Guid.NewGuid() }, session.AntiforgeryToken))
            Assert.Equal(HttpStatusCode.NotFound, offered.StatusCode);
        using (var withdrawn = await f.Post(directoryPath + $"/handovers/{Guid.NewGuid()}/withdraw", new { }, session.AntiforgeryToken))
            Assert.Equal(HttpStatusCode.NotFound, withdrawn.StatusCode);
        // Detaching lists nothing for a draft without users or groups, and refuses a confirmation read at another access revision.
        BrowserScimDetachment detachment;
        using (var read = await f.Get(directoryPath + "/detachment")) detachment = await Read<BrowserScimDetachment>(read);
        Assert.Equal((0, 0), (detachment.ManagedMembers, detachment.Groups.Count));
        using (var detached = await f.Post(directoryPath + "/detach", new BrowserScimDetach { ExpectedRevision = provisioned.Revision, ExpectedAccessRevision = "1" },
            session.AntiforgeryToken))
            Assert.Equal(HttpStatusCode.Conflict, detached.StatusCode);
        // Setup routes dispatch the setup operations under recovery sessions of the workspace; refusals still dispatch. One session verifies the
        // administrator through the fixture's provider and appoints them, another ends without an appointment.
        async Task<string> RecoverAsync()
        {
            var token = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            var capability = new RecoveryCapability { CapabilityId = Guid.NewGuid(), TenantId = f.Tenant, TokenHash = System.Security.Cryptography.SHA256.HashData(token),
                CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30) };
            await using (var db = f.Web.SystemDb())
            {
                db.RecoveryCapabilities.Add(capability);
                await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            }
            BrowserSetupStatus status;
            using (var read = await f.Get("/web-api/setup")) status = await Read<BrowserSetupStatus>(read);
            using var started = await f.Post("/web-api/setup/recovery", new BrowserSetupRecovery
                { Capability = $"{capability.CapabilityId:N}.{Convert.ToBase64String(token).TrimEnd('=').Replace('+', '-').Replace('/', '_')}" }, status.AntiforgeryToken);
            Assert.Equal(HttpStatusCode.NoContent, started.StatusCode);
            return status.AntiforgeryToken;
        }
        var setupCsrf = await RecoverAsync();
        BrowserSetupSession recovery;
        using (var read = await f.Get("/web-api/setup")) recovery = (await Read<BrowserSetupStatus>(read)).Session!;
        var setupOwn = $"/web-api/setup/connections/{f.Web.ConnectionId}";
        var stale = new BrowserSignInConnectionTransition { ExpectedRevision = "1" };
        foreach (var (path, body, status) in new (string, object, HttpStatusCode)[]
        {
            ("/web-api/setup/workspace", new BrowserSetupWorkspaceCreate { Name = "Other", Slug = "other" }, HttpStatusCode.Unauthorized),
            ("/web-api/setup/connections", new BrowserSignInConnectionCreate { Name = "Recovered", Configuration = configuration, ClientSecret = "recovered-secret" }, HttpStatusCode.OK),
            (setupOwn, new BrowserSignInConnectionChange { ExpectedRevision = "1", Name = "Stale", Configuration = configuration }, HttpStatusCode.Conflict),
            (setupOwn + "/secret", new BrowserSignInSecretRotation { ExpectedRevision = "1", ClientSecret = "stale-secret" }, HttpStatusCode.Conflict),
            (setupOwn + "/activate", stale, HttpStatusCode.Conflict),
            (setupOwn + "/disable", stale, HttpStatusCode.Conflict),
            ("/web-api/setup/allowed", new BrowserAllowedSignInConnections { Allowed = [f.Web.ConnectionId], ExpectedAccessRevision = "1" }, HttpStatusCode.Conflict),
            ("/web-api/setup/complete", new BrowserSetupConfirmation { ConnectionId = f.Web.ConnectionId }, HttpStatusCode.Unauthorized),
            // The draft directory does not require provisioning, and the detachment names a stale revision.
            ($"/web-api/setup/directories/{directory.DirectoryId}/sync", new BrowserSetupDirectoryChange { ExpectedRevision = provisioned.Revision }, HttpStatusCode.Conflict),
            ($"/web-api/setup/directories/{directory.DirectoryId}/detach", new BrowserSetupDirectoryChange { ExpectedRevision = "999" }, HttpStatusCode.Conflict),
        })
        {
            using var response = await f.Post(path, body, setupCsrf);
            Assert.Equal((path, status), (path, response.StatusCode));
        }
        // The connection has no candidate to test; its working revision verifies the administrator.
        using (var tested = await f.Get(setupOwn + "/test")) Assert.Equal(HttpStatusCode.Conflict, tested.StatusCode);
        using (var verified = await f.Web.CompleteAsync(await f.Web.BeginAsync(f.Address(f.Web.First, setupOwn + "/verify").AbsoluteUri)))
            Assert.Equal((HttpStatusCode.Redirect, "/setup"), (verified.StatusCode, verified.Headers.Location?.ToString()));
        using (var appointed = await f.Post("/web-api/setup/appoint", new BrowserSetupConfirmation { ConnectionId = f.Web.ConnectionId }, setupCsrf))
            Assert.Equal(BrowserAppointment.Reactivated, (await Read<BrowserSetupAppointed>(appointed)).Appointment);
        Assert.Equal(BrowserSetupPurpose.Recovery, recovery.Purpose);
        Assert.Equal([(directory.DirectoryId, f.Web.ConnectionId, BrowserScimState.Draft)], recovery.Directories.Select(x => (x.DirectoryId, x.ConnectionId, x.State)));
        using (var ended = await f.Post("/web-api/setup/end", new { }, await RecoverAsync())) Assert.Equal(HttpStatusCode.NoContent, ended.StatusCode);
        // The Web API serves the access and identity operations exposed to Web, and the issuer completing its sign-ins those exposed to the
        // issuer. Most catalogue operations have no Web API endpoint, so the catalogue namespace is outside this comparison; its repository
        // selection routes have their own tests.
        var exposed = Corfedo.Generated.Operations.Create().Operations.Where(x => (x.Exposure.Contains(Corfedo.Contracts.Execution.PlatformRole.Web)
            || x.Exposure.Contains(Corfedo.Contracts.Execution.PlatformRole.Issuer))
            && x.Request.Namespace is "Corfedo.Contracts.Access" or "Corfedo.Contracts.Identity").ToArray();
        Assert.Equal(exposed.Select(x => x.Request.Name).Order(), f.Operations.Requests.Keys.Select(x => x.Name).Order());
        Assert.All(exposed, x => Assert.Equal(Corfedo.Runtime.Execution.OperationKind.Actor, x.Kind));
    }

    // Both replicas hold the session; an actor security change reaches each through its change feed within the staleness bound.
    [Fact]
    public async Task Actor_security_change_ends_the_session_on_every_replica()
    {
        await using var f = await hosts.WorkspaceAsync(false);
        await f.LoginAsync();
        var signedIn = (await f.SessionAsync()).ActorId;
        foreach (var replica in new[] { f.Web.First, f.Web.Second })
        {
            using var admitted = await f.Browser.GetAsync(f.Address(replica, f.WorkspacePath), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, admitted.StatusCode);
        }
        await using (var db = f.Web.SystemDb())
        {
            var actor = await db.Actors.SingleAsync(x => x.ActorId == signedIn, TestContext.Current.CancellationToken);
            actor.SecurityRevision++;
            ChangeFeed.Record(db, ChangeKind.ActorSecurity, null, actor.ActorId, actor.SecurityRevision);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        foreach (var replica in new[] { f.Web.First, f.Web.Second })
            await Eventual.UntilAsync(async () =>
            {
                using var response = await f.Browser.GetAsync(f.Address(replica, f.WorkspacePath), TestContext.Current.CancellationToken);
                return response.StatusCode == HttpStatusCode.Unauthorized;
            }, "actor security change", TimeSpan.FromSeconds(10));
    }

    // Browser admission reads the session from snapshots; a replica whose change feed is stale rejects protected requests.
    [Fact]
    public async Task Stale_change_feed_rejects_protected_requests_with_unavailable()
    {
        await using var f = await BrowserFixture.CreateAsync(remote: false, new() { PollInterval = TimeSpan.FromMilliseconds(50), Staleness = TimeSpan.FromSeconds(1) });
        await f.LoginAsync();
        using (var admitted = await f.Get(f.WorkspacePath)) Assert.Equal(HttpStatusCode.OK, admitted.StatusCode);
        await f.Web.First.Application.Services.GetRequiredService<ChangeFeedListener>().StopAsync(TestContext.Current.CancellationToken);
        foreach (var path in new[] { "/web-api/session", f.WorkspacePath })
            await Eventual.UntilAsync(async () =>
            {
                using var response = await f.Get(path);
                return response.StatusCode == HttpStatusCode.ServiceUnavailable && response.Headers.RetryAfter is not null
                    && (await response.Content.ReadFromJsonAsync<BrowserFailure>(TestContext.Current.CancellationToken))?.Error == "unavailable";
            }, "stale feed on " + path);
    }

    [Fact]
    public async Task A_session_the_workspace_no_longer_admits_returns_to_sign_in_before_gateway_admission()
    {
        await using var f = await BrowserFixture.CreateAsync(true);
        await f.LoginAsync();
        using (var admitted = await f.Get(f.WorkspacePath)) Assert.Equal(HttpStatusCode.OK, admitted.StatusCode);
        var current = await f.SessionAsync();
        var required = Guid.NewGuid();
        await using (var db = f.Web.SystemDb())
        {
            db.TenantSignInConnections.Remove(await db.TenantSignInConnections.IgnoreQueryFilters().SingleAsync(x => x.ConnectionId == f.Web.ConnectionId,
                TestContext.Current.CancellationToken));
            f.Web.AddConnection(db, required, "https://required.example.test", "web", "required-secret", allowed: true, name: "Required");
            // An allowed-set writer announces the tenant's access, which tenant sign-in policy snapshots follow.
            ChangeFeed.Record(db, ChangeKind.TenantAccess, f.Tenant, null, 1);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await Eventual.UntilAsync(async () => { using var held = await f.Get(f.WorkspacePath); return held.StatusCode == HttpStatusCode.Unauthorized; }, "policy change");
        // Polls before the policy change arrived were still admitted; count Gateway calls only from requests after it.
        f.Operations.Requests.Clear();
        using (var held = await f.Get(f.WorkspacePath)) Assert.Equal(HttpStatusCode.Unauthorized, held.StatusCode);
        using (var session = await f.Get("/web-api/session")) Assert.Equal(HttpStatusCode.Unauthorized, session.StatusCode);
        // The excluded connection is no longer offered and no longer starts a sign-in; only the allowed one is.
        using (var signIn = await f.Get("/web-api/sign-in"))
            Assert.Equal(required, Assert.Single((await signIn.Content.ReadFromJsonAsync<BrowserSignIn>(Json, TestContext.Current.CancellationToken))!.Methods).ConnectionId);
        using (var excluded = await f.Get($"/web-api/login/{f.Web.ConnectionId}?returnUrl=/"))
            Assert.Equal("/?signin=unavailable", excluded.Headers.Location!.OriginalString);
        Assert.Empty(f.Operations.Requests);
        // The current cookie session still signs out.
        using (var logout = await f.Post("/web-api/logout", new { }, current.AntiforgeryToken))
        {
            Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
            Assert.Contains(logout.Headers.GetValues("Set-Cookie"), x => x.StartsWith("__Host-corfedo=;", StringComparison.Ordinal));
        }
        await using var check = f.Web.SystemDb();
        Assert.NotNull((await check.AuthenticationSessions.SingleAsync(x => x.SessionId == current.SessionId, TestContext.Current.CancellationToken)).RevokedAt);
    }

    [Fact]
    public async Task Sign_in_lookup_discloses_only_the_workspace_name_and_methods_and_is_rate_limited()
    {
        await using var f = await BrowserFixture.CreateAsync(remote: false);
        using (var response = await f.Get("/web-api/sign-in"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            Assert.Equal(["methods", "name"], body.RootElement.EnumerateObject().Select(x => x.Name).Order().ToArray());
            var page = body.RootElement.Deserialize<BrowserSignIn>(Json)!;
            Assert.Equal("Team", page.Name);
            Assert.Equal(new BrowserSignInMethod { ConnectionId = f.Web.ConnectionId, Label = "Protocol test", Kind = BrowserSignInKind.Oidc }, Assert.Single(page.Methods));
        }
        // Unknown names and the finder serve no workspace sign-in.
        foreach (var host in new[] { "unknown", "app" })
            using (var other = await f.Web.Browser.GetAsync(f.Address(f.Web.First, "/web-api/sign-in", host), TestContext.Current.CancellationToken))
                Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 31; i++)
            using (var response = await f.Get("/web-api/sign-in")) statuses.Add(response.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[^1]);
    }

    [Fact]
    public async Task Finder_resolves_a_slug_to_the_workspace_address_only_on_the_finder_host()
    {
        await using var f = await BrowserFixture.CreateAsync(remote: false);
        Task<HttpResponseMessage> Find(string host, string slug) =>
            f.Web.Browser.GetAsync(f.Address(f.Web.First, "/web-api/finder?slug=" + slug, host), TestContext.Current.CancellationToken);
        using (var found = await Find("app", "Team"))
        {
            Assert.Equal(HttpStatusCode.OK, found.StatusCode);
            Assert.Equal("https://team.corfedo.test/", (await found.Content.ReadFromJsonAsync<BrowserWorkspaceAddress>(Json, TestContext.Current.CancellationToken))!.Origin);
        }
        using (var unknown = await Find("app", "nobody")) Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using (var workspace = await Find(BrowserFixture.InstallationSlug, "team")) Assert.Equal(HttpStatusCode.NotFound, workspace.StatusCode);
        // The finder serves no other Web API route.
        using (var session = await f.Web.Browser.GetAsync(f.Address(f.Web.First, "/web-api/session", "app"), TestContext.Current.CancellationToken))
            Assert.Equal(HttpStatusCode.NotFound, session.StatusCode);
    }

    [Fact]
    public async Task Slug_change_returns_the_new_origin_and_the_previous_host_redirects_pages()
    {
        await using var f = await BrowserFixture.CreateAsync(true);
        var hidden = Guid.NewGuid();
        var other = Guid.NewGuid();
        await using (var db = f.Web.SystemDb())
        {
            var actor = await db.Actors.SingleAsync(TestContext.Current.CancellationToken);
            db.Tenants.AddRange(new Tenant { TenantId = hidden, Name = "Hidden", Slug = "hidden" }, new Tenant { TenantId = other, Name = "Another", Slug = "another" });
            db.TenantSlugs.AddRange(new TenantSlug { Slug = "hidden", TenantId = hidden, CreatedAt = DateTimeOffset.UtcNow },
                new TenantSlug { Slug = "another", TenantId = other, CreatedAt = DateTimeOffset.UtcNow });
            db.Memberships.Add(new() { TenantId = other, ActorId = actor.ActorId });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await f.LoginAsync();
        var session = await f.SessionAsync();
        // Memberships are listed with their origins whatever their sign-in methods; workspaces without membership are not.
        Assert.Equal([new BrowserWorkspace { TenantId = other, Name = "Another", Origin = "https://another.corfedo.test/" },
            new BrowserWorkspace { TenantId = f.Tenant, Name = "Team", Origin = "https://team.corfedo.test/" }], session.Workspaces);

        using (var forged = await f.Post(f.TenantPath + "/workspace/slug", new BrowserTenantSlug { Slug = "crew" })) Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        using (var reserved = await f.Post(f.TenantPath + "/workspace/slug", new BrowserTenantSlug { Slug = "admin" }, session.AntiforgeryToken))
            Assert.Equal(HttpStatusCode.BadRequest, reserved.StatusCode);
        using (var taken = await f.Post(f.TenantPath + "/workspace/slug", new BrowserTenantSlug { Slug = "hidden" }, session.AntiforgeryToken))
            Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        using (var changed = await f.Post(f.TenantPath + "/workspace/slug", new BrowserTenantSlug { Slug = "crew" }, session.AntiforgeryToken, second: true))
            Assert.Equal(new BrowserTenantSlugChanged { Slug = "crew", Origin = "https://crew.corfedo.test/" },
                await changed.Content.ReadFromJsonAsync<BrowserTenantSlugChanged>(TestContext.Current.CancellationToken));
        // The previous host redirects pages permanently and serves no Web API; the session cookie does not reach the new host.
        await Eventual.UntilAsync(async () =>
        {
            using var page = await f.Get("/repos?tab=1");
            return page.StatusCode == HttpStatusCode.PermanentRedirect && page.Headers.Location == new Uri("https://crew.corfedo.test/repos?tab=1");
        }, "alias redirect");
        using (var alias = await f.Get(f.WorkspacePath)) Assert.Equal(HttpStatusCode.NotFound, alias.StatusCode);
        using (var renamed = await f.Web.Browser.GetAsync(f.Address(f.Web.First, "/web-api/session", "crew"), TestContext.Current.CancellationToken))
            Assert.Equal(HttpStatusCode.Unauthorized, renamed.StatusCode);
        using (var signIn = await f.Web.Browser.GetAsync(f.Address(f.Web.First, "/web-api/sign-in", "crew"), TestContext.Current.CancellationToken))
            Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
    }

    [Fact]
    public async Task Personal_key_policy_route_requires_a_session_and_returns_only_the_members_effective_values()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await hosts.WorkspaceAsync(true);
        using (var anonymous = await f.Get(f.TenantPath + "/api-keys/policy"))
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await f.LoginAsync();
        var session = await f.SessionAsync();
        await using (var db = f.Web.SystemDb())
        {
            var member = await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == f.Tenant && x.ActorId == session.ActorId, ct);
            member.Role = MembershipRole.Member;
            member.PersonalApiKeys = MemberApiKeyPolicy.Denied;
            db.ClientPolicies.Add(new() { TenantId = f.Tenant, PersonalApiKeys = Corfedo.Data.Entities.OAuth.ApiKeyPolicySetting.Enabled,
                PersonalApiKeyMaxLifetimeSeconds = 30 * 86400 });
            await db.SaveChangesAsync(ct);
        }
        using var response = await f.Get(f.TenantPath + "/api-keys/policy?actorId=" + Guid.NewGuid());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        var policy = (await response.Content.ReadFromJsonAsync<BrowserPersonalApiKeyPolicy>(Json, ct))!;
        Assert.False(policy.Enabled);
        Assert.Equal(TimeSpan.FromDays(30), policy.DefaultLifetime);
        Assert.Equal(TimeSpan.FromDays(30), policy.MaximumLifetime);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        Assert.Equal(["defaultLifetime", "enabled", "maximumLifetime"], body.RootElement.EnumerateObject().Select(x => x.Name).Order().ToArray());
        // The route is read-only: a write reaches the web client's fallback, which answers a server path it does not serve with 404.
        using var post = await f.Post(f.TenantPath + "/api-keys/policy", new { enabled = true }, session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
    }

    [Fact]
    public async Task Service_account_routes_enforce_permissions_csrf_strict_bodies_and_mapping()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await hosts.WorkspaceAsync(true);
        using (var anonymous = await f.Get(f.TenantPath + "/service-accounts")) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await f.LoginAsync(); var session = await f.SessionAsync();
        string repositoryId;
        await using (var db = f.Web.SystemDb())
        {
            var repository = new Corfedo.Data.Entities.Catalog.Repository { TenantId = f.Tenant, CurrentName = "Repository", ForgeOrigin = "https://forge.test",
                ExternalRepositoryId = "repository", CloneUrl = "https://forge.test/repository" };
            db.Repositories.Add(repository); await db.SaveChangesAsync(ct);
            repositoryId = repository.RepositoryId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        var input = new BrowserServiceAccountCreate { Name = "Indexer", Description = "Repository automation",
            TenantRoles = [BrowserServiceAccountRole.RepositoryReader], RepositoryReaderIds = [repositoryId] };
        using (var forged = await f.Post(f.TenantPath + "/service-accounts", input)) Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        using (var unknown = await f.Post(f.TenantPath + "/service-accounts", new { name = "Unknown", tenantRoles = Array.Empty<string>(), repositoryReaderIds = Array.Empty<string>(), privateKey = "forbidden" }, session.AntiforgeryToken))
            Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        using (var accessManager = await f.Post(f.TenantPath + "/service-accounts", new { name = "Invalid role", tenantRoles = new[] { "AccessManager" }, repositoryReaderIds = Array.Empty<string>() }, session.AntiforgeryToken))
            Assert.Equal(HttpStatusCode.BadRequest, accessManager.StatusCode);
        using var created = await f.Post(f.TenantPath + "/service-accounts", input, session.AntiforgeryToken, second: true);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode); Assert.Equal("no-store", created.Headers.CacheControl!.ToString());
        var account = (await created.Content.ReadFromJsonAsync<BrowserServiceAccount>(Json, ct))!;
        Assert.Equal(input.Name, account.Name); Assert.Equal(input.Description, account.Description); Assert.Equal(input.TenantRoles, account.TenantRoles);
        Assert.Equal(input.RepositoryReaderIds, account.RepositoryReaderIds);
        Assert.Equal(session.ActorId, account.CreatedByActorId); Assert.Equal("1", account.Revision); Assert.Equal(0, account.KeyCount);
        Assert.Equal(f.TenantPath + $"/service-accounts/{account.ActorId}", created.Headers.Location!.ToString());
        var change = new BrowserServiceAccountChange { Name = "Changed", State = BrowserServiceAccountState.Disabled,
            TenantRoles = [], RepositoryReaderIds = [], ExpectedRevision = account.Revision };
        var path = f.TenantPath + $"/service-accounts/{account.ActorId}";
        using (var forged = await f.Post(path, change)) Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        using (var unknown = await f.Post(path, new { name = change.Name, state = "Disabled", tenantRoles = Array.Empty<string>(), repositoryReaderIds = Array.Empty<string>(), expectedRevision = "1", enabled = false }, session.AntiforgeryToken))
            Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        using var changed = await f.Post(path, change, session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        var disabled = (await changed.Content.ReadFromJsonAsync<BrowserServiceAccount>(Json, ct))!;
        Assert.Equal("Changed", disabled.Name); Assert.Null(disabled.Description); Assert.Equal("2", disabled.Revision); Assert.Equal(BrowserServiceAccountState.Disabled, disabled.State);
        using (var stale = await f.Post(path, change, session.AntiforgeryToken)) Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using (var page = await f.Get(f.TenantPath + "/service-accounts?limit=1"))
        {
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            var only = (await page.Content.ReadFromJsonAsync<BrowserServiceAccountPage>(Json, ct))!;
            Assert.Equal(disabled.ActorId, Assert.Single(only.ServiceAccounts).ActorId); Assert.Null(only.NextCursor);
        }
        using (var cursor = await f.Get(f.TenantPath + "/service-accounts?cursor=" + account.ActorId)) Assert.Equal(HttpStatusCode.BadRequest, cursor.StatusCode);
        using (var limit = await f.Get(f.TenantPath + "/service-accounts?limit=101")) Assert.Equal(HttpStatusCode.BadRequest, limit.StatusCode);
        await using (var db = f.Web.SystemDb())
        {
            (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == f.Tenant && x.ActorId == session.ActorId, ct)).Role = MembershipRole.Member;
            await db.SaveChangesAsync(ct);
        }
        using (var deniedList = await f.Get(f.TenantPath + "/service-accounts")) Assert.Equal(HttpStatusCode.Forbidden, deniedList.StatusCode);
        using (var deniedCreate = await f.Post(f.TenantPath + "/service-accounts", input, session.AntiforgeryToken)) Assert.Equal(HttpStatusCode.Forbidden, deniedCreate.StatusCode);
        using (var deniedChange = await f.Post(path, change with { ExpectedRevision = "2" }, session.AntiforgeryToken)) Assert.Equal(HttpStatusCode.Forbidden, deniedChange.StatusCode);
    }

}
