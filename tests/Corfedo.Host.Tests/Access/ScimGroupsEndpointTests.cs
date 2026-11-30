using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Persistence;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Host.Tests.Access;

/// <summary>
/// The Groups resource in the scim profile composed in process on the runtime grant set, with request sequences shaped as the Entra ID and Okta
/// provisioning documentation describes them: Entra ID creates groups by POST after a lookup and sends member changes as PATCH with value
/// arrays; Okta pushes a group it found by name with PATCH, removing members by <c>members[value eq "…"]</c>.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ScimGroupsEndpointTests : IAsyncLifetime
{
    private const string Workspace = "acme.corfedo.test", PatchSchema = "urn:ietf:params:scim:api:messages:2.0:PatchOp";
    private static readonly Guid EntraTenant = Guid.Parse("1c3a8f00-5d1e-4c55-9a52-6a3e0f7b2d10");
    private PostgresDatabase _database = null!;
    private string _keys = null!;
    private Guid _tenant, _entra, _okta, _draft, _entraConnection;
    private string _entraToken = null!, _oktaToken = null!, _draftToken = null!;
    private ProfileFiles? _files;
    private WebApplication? _app;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _database = await PostgresDatabase.CreateAsync();
        _keys = Path.Combine(Path.GetTempPath(), "corfedo-scim-groups-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_keys);
        File.WriteAllBytes(Path.Combine(_keys, "host-v1.key"), RandomNumberGenerator.GetBytes(32));
        File.WriteAllText(Path.Combine(_keys, "active-key"), "host-v1\n");
        using var encryption = SecretKeyDirectory.Load(_keys);
        await using var db = Database();
        var secrets = new SecretStorage(db, encryption);
        _tenant = Guid.NewGuid();
        db.AddRange(new Tenant { TenantId = _tenant, Name = "Acme", Slug = "acme" }, new TenantAccessState { TenantId = _tenant },
            new TenantSlug { Slug = "acme", TenantId = _tenant, CreatedAt = DateTimeOffset.UtcNow },
            new Actor { ActorId = Guid.NewGuid(), Kind = ActorKind.System });
        (Guid Directory, Guid Connection, string Token) AddDirectory(string issuer, SignInTemplate preset, SignInSubjectMapping mapping, bool syncing = true)
        {
            var connection = SignInConnectionSeed.Add(db, secrets, _tenant, Guid.NewGuid(), issuer, "client").ConnectionId;
            var directory = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            db.ScimDirectories.Add(new()
            {
                TenantId = _tenant, DirectoryId = directory, ConnectionId = connection, Preset = preset,
                State = syncing ? ScimDirectoryState.Syncing : ScimDirectoryState.Draft, Issuer = issuer, SubjectMapping = mapping, CreatedAt = now,
                CreatedByActorId = Guid.NewGuid(), ProvenAt = syncing ? now : null, ProvenByActorId = syncing ? Guid.NewGuid() : null,
                ProvenIdentityRevision = syncing ? 1 : null, ProvenUserId = syncing ? Guid.NewGuid() : null
            });
            var secret = RandomNumberGenerator.GetBytes(32);
            db.ScimDirectoryCredentials.Add(new()
            {
                TenantId = _tenant, DirectoryId = directory, CredentialId = Guid.NewGuid(), Hash = SHA256.HashData(secret), CreatedAt = now,
                CreatedByActorId = Guid.NewGuid()
            });
            return (directory, connection, Convert.ToBase64String(secret).TrimEnd('=').Replace('+', '-').Replace('/', '_'));
        }
        (_entra, _entraConnection, _entraToken) = AddDirectory($"https://login.microsoftonline.com/{EntraTenant:D}/v2.0", SignInTemplate.EntraId,
            SignInSubjectMapping.EntraObjectId);
        (_okta, _, _oktaToken) = AddDirectory("https://acme.okta.test", SignInTemplate.Okta, SignInSubjectMapping.Subject);
        (_draft, _, _draftToken) = AddDirectory("https://draft.okta.test", SignInTemplate.Okta, SignInSubjectMapping.Subject, syncing: false);
        await db.SaveChangesAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
        _files?.Dispose();
        await _database.DisposeAsync();
        if (Directory.Exists(_keys)) Directory.Delete(_keys, true);
    }

    [Fact]
    public async Task An_Entra_shaped_sequence_takes_over_an_offered_claims_group_by_object_id_and_manages_its_members()
    {
        var objectId = Guid.NewGuid();
        var other = Guid.NewGuid();
        var engineering = await AddGroupAsync("Engineering", GroupSourceKind.SignInClaims, _entraConnection, claim: objectId.ToString("D"), member: other);
        await OfferAsync(engineering, _entra, ScimHandoverMatch.ObjectId, objectId.ToString("D"));
        await AddGroupAsync("Sales", GroupSourceKind.Manual);
        using var http = await StartAsync();
        var (ada, bo) = (await UserAsync(http, _entra, _entraToken, "ada"), await UserAsync(http, _entra, _entraToken, "bo"));
        var groups = $"/scim/v2/{_entra:D}/Groups";

        // Entra ID looks the group up by name; an object-ID offer answers only its externalId, so Entra ID creates the group with it.
        Assert.Equal(0, (int)(await SendAsync(http, HttpMethod.Get, groups + Filter("displayName eq \"Engineering\""), _entraToken)).Body!["totalResults"]!);
        var create = $$"""
            {
              "schemas": ["urn:ietf:params:scim:schemas:core:2.0:Group"], "externalId": "{{objectId:D}}", "displayName": "Engineering", "members": []
            }
            """;
        var created = await SendAsync(http, HttpMethod.Post, groups, _entraToken, create);
        Assert.True(created.Status == 201, created.Text);
        Assert.Equal(engineering.ToString("D"), (string)created.Body!["id"]!);
        var taken = await GroupAsync(engineering);
        Assert.Equal((GroupSourceKind.Directory, (Guid?)_entra, (string?)objectId.ToString("D"), (Guid?)null),
            (taken.Group.SourceKind, taken.Group.SourceDirectoryId, taken.Group.ExternalId, taken.Group.SourceConnectionId));
        Assert.Equal((0, 0, false), (taken.ClaimValues, taken.Members.Count, taken.Offered));

        // Members are added and removed by value arrays; a repeated request changes nothing.
        string Members(string op, params string[] ids) => $$"""
            { "schemas": ["{{PatchSchema}}"], "Operations": [{ "op": "{{op}}", "path": "members", "value": [{{string.Join(", ", ids.Select(x => $"{{ \"value\": \"{x}\" }}"))}}] }] }
            """;
        Assert.Equal(204, (await SendAsync(http, HttpMethod.Patch, $"{groups}/{engineering:D}", _entraToken, Members("Add", ada.Id, bo.Id))).Status);
        Assert.Equal(new[] { ada.Actor, bo.Actor }.Order(), (await GroupAsync(engineering)).Members.Order());
        var (revision, audited) = ((await GroupAsync(engineering)).Group.Revision, await AuditCountAsync());
        Assert.Equal(204, (await SendAsync(http, HttpMethod.Patch, $"{groups}/{engineering:D}", _entraToken, Members("Add", ada.Id))).Status);
        Assert.Equal((revision, audited), ((await GroupAsync(engineering)).Group.Revision, await AuditCountAsync()));
        Assert.Equal(204, (await SendAsync(http, HttpMethod.Patch, $"{groups}/{engineering:D}", _entraToken, Members("Remove", ada.Id))).Status);
        Assert.Equal([bo.Actor], (await GroupAsync(engineering)).Members);
        // Removing a user the group does not have changes nothing; adding one the directory does not know is refused.
        Assert.Equal(204, (await SendAsync(http, HttpMethod.Patch, $"{groups}/{engineering:D}", _entraToken, Members("Remove", Guid.NewGuid().ToString()))).Status);
        var unknown = await SendAsync(http, HttpMethod.Patch, $"{groups}/{engineering:D}", _entraToken, Members("Add", Guid.NewGuid().ToString()));
        Assert.Equal((400, "invalidValue"), (unknown.Status, (string?)unknown.Body!["scimType"]));
        // The externalId alone identifies the group to the directory: changing it writes no audit entry.
        string ExternalId(string value) => $$"""{ "schemas": ["{{PatchSchema}}"], "Operations": [{ "op": "replace", "path": "externalId", "value": "{{value}}" }] }""";
        audited = await AuditCountAsync();
        Assert.Equal(204, (await SendAsync(http, HttpMethod.Patch, $"{groups}/{engineering:D}", _entraToken, ExternalId("renumbered"))).Status);
        Assert.Equal(("renumbered", audited), ((await GroupAsync(engineering)).Group.ExternalId, await AuditCountAsync()));
        Assert.Equal(204, (await SendAsync(http, HttpMethod.Patch, $"{groups}/{engineering:D}", _entraToken, ExternalId(objectId.ToString("D")))).Status);

        var rename = $$"""{ "schemas": ["{{PatchSchema}}"], "Operations": [{ "op": "Replace", "path": "displayName", "value": "Platform Engineering" }] }""";
        Assert.Equal(204, (await SendAsync(http, HttpMethod.Patch, $"{groups}/{engineering:D}", _entraToken, rename)).Status);
        var found = await SendAsync(http, HttpMethod.Get, groups + Filter($"externalId eq \"{objectId:D}\""), _entraToken);
        Assert.Equal(("Platform Engineering", bo.Id), ((string)found.Body!["Resources"]![0]!["displayName"]!, (string)found.Body["Resources"]![0]!["members"]![0]!["value"]!));
        // A group of the same name without an offer conflicts.
        var sales = await SendAsync(http, HttpMethod.Post, groups, _entraToken, """{ "schemas": ["urn:ietf:params:scim:schemas:core:2.0:Group"], "displayName": "Sales" }""");
        Assert.Equal((409, "uniqueness"), (sales.Status, (string?)sales.Body!["scimType"]));

        Assert.Equal(204, (await SendAsync(http, HttpMethod.Delete, $"{groups}/{engineering:D}", _entraToken)).Status);
        Assert.True((await GroupAsync(engineering)).Group.IsDeleted);
        Assert.Equal(404, (await SendAsync(http, HttpMethod.Get, $"{groups}/{engineering:D}", _entraToken)).Status);

        await using var db = Database();
        var events = await db.AuditEvents.IgnoreQueryFilters().Where(x => x.TenantId == _tenant && x.Source == AuditSourceKind.Directory
            && x.Action.StartsWith("group.")).Select(x => x.Action).ToListAsync(Ct);
        Assert.Equal(["group.changed", "group.changed", "group.changed", "group.changed", "group.deleted"], events.Order());
    }

    [Fact]
    public async Task An_Okta_shaped_sequence_takes_over_a_group_offered_by_name_and_a_second_group_of_that_name_conflicts()
    {
        var other = Guid.NewGuid();
        var designers = await AddGroupAsync("Designers", GroupSourceKind.Manual, member: other);
        await OfferAsync(designers, _okta, ScimHandoverMatch.Name, null);
        using var http = await StartAsync();
        var (ada, bo) = (await UserAsync(http, _okta, _oktaToken, "ada"), await UserAsync(http, _okta, _oktaToken, "bo"));
        var groups = $"/scim/v2/{_okta:D}/Groups";

        // Okta finds the group by name, case-insensitively, then pushes its name and members.
        var lookup = await SendAsync(http, HttpMethod.Get, groups + Filter("displayName eq \"designers\"") + "&excludedAttributes=members", _oktaToken);
        Assert.Equal((1, designers.ToString("D"), false), ((int)lookup.Body!["totalResults"]!, (string)lookup.Body["Resources"]![0]!["id"]!,
            lookup.Body["Resources"]![0]!.AsObject().ContainsKey("members")));
        var push = $$"""
            {
              "schemas": ["{{PatchSchema}}"],
              "Operations": [
                { "op": "replace", "value": { "id": "{{designers:D}}", "displayName": "Designers" } },
                { "op": "add", "path": "members", "value": [{ "value": "{{ada.Id}}", "display": "ada@acme.test" }, { "value": "{{bo.Id}}", "display": "bo@acme.test" }] }
              ]
            }
            """;
        Assert.Equal(204, (await SendAsync(http, HttpMethod.Patch, $"{groups}/{designers:D}", _oktaToken, push)).Status);
        var taken = await GroupAsync(designers);
        Assert.Equal((GroupSourceKind.Directory, (Guid?)_okta, false), (taken.Group.SourceKind, taken.Group.SourceDirectoryId, taken.Offered));
        // The directory's members replace the group's members.
        Assert.Equal(new[] { ada.Actor, bo.Actor }.Order(), taken.Members.Order());

        var remove = $$"""{ "schemas": ["{{PatchSchema}}"], "Operations": [{ "op": "remove", "path": "members[value eq \"{{ada.Id}}\"]" }] }""";
        Assert.Equal(204, (await SendAsync(http, HttpMethod.Patch, $"{groups}/{designers:D}", _oktaToken, remove)).Status);
        var read = await SendAsync(http, HttpMethod.Get, $"{groups}/{designers:D}", _oktaToken);
        Assert.Equal([bo.Id], read.Body!["members"]!.AsArray().Select(x => (string)x!["value"]!));

        var second = await SendAsync(http, HttpMethod.Post, groups, _oktaToken, """{ "schemas": ["urn:ietf:params:scim:schemas:core:2.0:Group"], "displayName": "DESIGNERS" }""");
        Assert.Equal((409, "uniqueness"), (second.Status, (string?)second.Body!["scimType"]));
        // PUT without members keeps them.
        var put = await SendAsync(http, HttpMethod.Put, $"{groups}/{designers:D}", _oktaToken,
            """{ "schemas": ["urn:ietf:params:scim:schemas:core:2.0:Group"], "displayName": "Product Designers" }""");
        Assert.Equal((200, "Product Designers", 1), (put.Status, (string)put.Body!["displayName"]!, put.Body["members"]!.AsArray().Count));
    }

    [Fact]
    public async Task Groups_are_refused_in_draft_staged_members_are_applied_and_names_conflict_case_insensitively_beyond_ascii()
    {
        await AddGroupAsync("ÉQUIPE", GroupSourceKind.Manual);
        var staged = await StageAsync(_okta, "00uS");
        using var http = await StartAsync();
        const string Body = """{ "schemas": ["urn:ietf:params:scim:schemas:core:2.0:Group"], "displayName": "Staff" }""";
        Assert.Equal(403, (await SendAsync(http, HttpMethod.Post, $"/scim/v2/{_draft:D}/Groups", _draftToken, Body)).Status);
        Assert.Equal(403, (await SendAsync(http, HttpMethod.Get, $"/scim/v2/{_draft:D}/Groups", _draftToken)).Status);
        // A draft refuses Groups by design; the refusals are no problems.
        await using (var draft = Database())
            Assert.False(await draft.ScimRequestProblems.IgnoreQueryFilters().AnyAsync(x => x.DirectoryId == _draft, Ct));

        var groups = $"/scim/v2/{_okta:D}/Groups";
        var conflict = await SendAsync(http, HttpMethod.Post, groups, _oktaToken, """{ "schemas": ["urn:ietf:params:scim:schemas:core:2.0:Group"], "displayName": "équipe" }""");
        Assert.Equal((409, "uniqueness"), (conflict.Status, (string?)conflict.Body!["scimType"]));
        await using (var named = Database())
        {
            var problem = await named.ScimRequestProblems.IgnoreQueryFilters().SingleAsync(x => x.DirectoryId == _okta, Ct);
            Assert.Equal((ScimProblemCause.GroupNameTaken, ScimResourceKind.Group, "équipe"), (problem.Cause, problem.ResourceKind, problem.SubjectName));
        }
        // A staged user named as a member is applied first.
        var staff = $$"""{ "schemas": ["urn:ietf:params:scim:schemas:core:2.0:Group"], "displayName": "Staff", "externalId": "00gStaff", "members": [{ "value": "{{staged:D}}" }] }""";
        var created = await SendAsync(http, HttpMethod.Post, groups, _oktaToken, staff);
        Assert.True(created.Status == 201, created.Text);
        // The create repeated after a lost response conflicts with the group it created and is no problem.
        Assert.Equal(409, (await SendAsync(http, HttpMethod.Post, groups, _oktaToken, staff)).Status);
        await using var db = Database();
        Assert.Equal([ScimProblemCause.GroupNameTaken],
            await db.ScimRequestProblems.IgnoreQueryFilters().Where(x => x.DirectoryId == _okta).Select(x => x.Cause).ToListAsync(Ct));
        var actor = await db.ScimDirectoryUsers.IgnoreQueryFilters().Where(x => x.UserId == staged).Select(x => x.ActorId).SingleAsync(Ct);
        Assert.NotNull(actor);
        Assert.Equal([actor.Value], (await GroupAsync(Guid.Parse((string)created.Body!["id"]!))).Members);
        Assert.True(await db.Memberships.IgnoreQueryFilters().AnyAsync(x => x.TenantId == _tenant && x.ActorId == actor && x.SourceDirectoryId == _okta, Ct));
    }

    [Fact]
    public async Task A_group_request_carries_member_lists_beyond_the_user_body_bound_up_to_one_mebibyte()
    {
        using var http = await StartAsync();
        var ada = await UserAsync(http, _okta, _oktaToken, "ada");
        var groups = $"/scim/v2/{_okta:D}/Groups";
        var created = await SendAsync(http, HttpMethod.Post, groups, _oktaToken, """{ "schemas": ["urn:ietf:params:scim:schemas:core:2.0:Group"], "displayName": "Staff" }""");
        var id = (string)created.Body!["id"]!;
        string Add(int members) => $$"""{ "schemas": ["{{PatchSchema}}"], "Operations": [{ "op": "add", "path": "members", "value": [{{string.Join(",",
            Enumerable.Repeat($$"""{ "value": "{{ada.Id}}", "display": "ada@acme.test" }""", members))}}] }] }""";

        var large = Add(2_000);
        Assert.InRange(Encoding.UTF8.GetByteCount(large), 64 * 1024 + 1, 1024 * 1024);
        Assert.Equal(204, (await SendAsync(http, HttpMethod.Patch, $"{groups}/{id}", _oktaToken, large)).Status);
        Assert.Equal([ada.Actor], (await GroupAsync(Guid.Parse(id))).Members);
        var tooLarge = await SendAsync(http, HttpMethod.Patch, $"{groups}/{id}", _oktaToken, Add(20_000));
        Assert.Equal((413, "The request body is larger than 1 MiB."), (tooLarge.Status, (string?)tooLarge.Body!["detail"]));
    }

    private static string Filter(string filter) => "?filter=" + Uri.EscapeDataString(filter);

    private async Task<HttpClient> StartAsync()
    {
        _files = new ProfileFiles();
        _app = await ProfileHost.StartAsync("scim", ProfileHost.Configuration(_files, OAuthWorld.Hosting, await _database.CreateConnectionAsync(GrantSet.Runtime), null));
        var http = new HttpClient(new Proxy(_app.ListenerAddress("http"), Workspace) { InnerHandler = new HttpClientHandler { AllowAutoRedirect = false } })
            { BaseAddress = _app.ListenerAddress("http"), Timeout = TimeSpan.FromSeconds(15) };
        var deadline = DateTime.UtcNow.AddSeconds(30);
        // A readiness probe reaches the process directly: the health endpoints do not answer a request the trusted proxy forwards.
        using var direct = new HttpClient { BaseAddress = http.BaseAddress };
        while (!(await direct.GetAsync("/health/ready", Ct)).IsSuccessStatusCode && DateTime.UtcNow < deadline) await Task.Delay(100, Ct);
        return http;
    }

    // A user provisioned through the endpoint, which applies it at once in a syncing directory.
    private async Task<(string Id, Guid Actor)> UserAsync(HttpClient http, Guid directory, string token, string name)
    {
        var externalId = directory == _entra ? Guid.NewGuid().ToString("D") : "00u" + name;
        var created = await SendAsync(http, HttpMethod.Post, $"/scim/v2/{directory:D}/Users", token, $$"""
            { "schemas": ["urn:ietf:params:scim:schemas:core:2.0:User"], "externalId": "{{externalId}}", "userName": "{{name}}@acme.test", "active": true }
            """);
        Assert.True(created.Status == 201, created.Text);
        var id = (string)created.Body!["id"]!;
        await using var db = Database();
        return (id, (await db.ScimDirectoryUsers.IgnoreQueryFilters().Where(x => x.UserId == Guid.Parse(id)).Select(x => x.ActorId).SingleAsync(Ct))!.Value);
    }

    // A user the directory staged and the application job has not applied yet.
    private async Task<Guid> StageAsync(Guid directory, string externalId)
    {
        await using var db = Database();
        var user = new ScimDirectoryUser
        {
            TenantId = _tenant, DirectoryId = directory, UserId = Guid.CreateVersion7(), Subject = externalId, ExternalId = externalId, UserName = externalId + "@acme.test",
            UserNameKey = externalId + "@acme.test", Active = true, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        db.ScimDirectoryUsers.Add(user);
        await db.SaveChangesAsync(Ct);
        return user.UserId;
    }

    private async Task<Guid> AddGroupAsync(string name, GroupSourceKind kind, Guid? connection = null, string? claim = null, Guid? member = null)
    {
        await using var db = Database();
        var group = new Group { GroupId = Guid.NewGuid(), TenantId = _tenant, Name = name, SourceKind = kind, SourceConnectionId = connection };
        db.Groups.Add(group);
        // The claim values' foreign key includes the group's source, so the group is saved first.
        await db.SaveChangesAsync(Ct);
        if (claim is not null) db.GroupClaimValues.Add(new() { TenantId = _tenant, GroupId = group.GroupId, ClaimValue = claim });
        if (member is { } actor)
        {
            db.Actors.Add(new Actor { ActorId = actor });
            db.Memberships.Add(new() { TenantId = _tenant, ActorId = actor });
            db.GroupMembers.Add(new() { TenantId = _tenant, GroupId = group.GroupId, ActorId = actor });
        }
        await db.SaveChangesAsync(Ct);
        return group.GroupId;
    }

    private async Task OfferAsync(Guid group, Guid directory, ScimHandoverMatch match, string? externalId)
    {
        await using var db = Database();
        db.ScimGroupHandovers.Add(new()
        {
            TenantId = _tenant, DirectoryId = directory, GroupId = group, Match = match, ExternalId = externalId, CreatedAt = DateTimeOffset.UtcNow, CreatedByActorId = Guid.NewGuid()
        });
        await db.SaveChangesAsync(Ct);
    }

    private sealed record GroupState(Group Group, IReadOnlyList<Guid> Members, int ClaimValues, bool Offered);

    private async Task<GroupState> GroupAsync(Guid id)
    {
        await using var db = Database();
        return new(await db.Groups.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.GroupId == id, Ct),
            await db.GroupMembers.IgnoreQueryFilters().Where(x => x.GroupId == id).Select(x => x.ActorId).ToListAsync(Ct),
            await db.GroupClaimValues.IgnoreQueryFilters().CountAsync(x => x.GroupId == id, Ct),
            await db.ScimGroupHandovers.IgnoreQueryFilters().AnyAsync(x => x.GroupId == id, Ct));
    }

    private async Task<int> AuditCountAsync()
    {
        await using var db = Database();
        return await db.AuditEvents.IgnoreQueryFilters().CountAsync(x => x.TenantId == _tenant, Ct);
    }

    private CorfedoDbContext Database() =>
        new(ProductDatabaseOptions.Create(_database.ConnectionString), new DatabaseAccessScope { Kind = DatabaseAccessKind.System });

    private sealed record Response(int Status, string? Location, string Text, JsonNode? Body);

    private static async Task<Response> SendAsync(HttpClient http, HttpMethod method, string path, string token, string? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/scim+json");
        using var response = await http.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return new((int)response.StatusCode, response.Headers.Location?.ToString(), text, text.Length == 0 ? null : JsonNode.Parse(text));
    }

    private sealed class Proxy(Uri address, string host) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri = new Uri(address, request.RequestUri!.PathAndQuery);
            request.Headers.Host = host;
            request.Headers.Add("X-Forwarded-Proto", "https");
            return base.SendAsync(request, cancellationToken);
        }
    }
}
