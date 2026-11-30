using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Corfedo.Contracts.Access;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Execution;
using Corfedo.Identity.SignIn;
using Corfedo.Runtime.Persistence;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Host.Tests.Access;

/// <summary>
/// The Users resource of a draft directory in the scim profile composed in process on the runtime grant set, with request sequences shaped
/// as the Entra ID and Okta provisioning documentation describes them.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ScimUsersEndpointTests : IAsyncLifetime
{
    private const string Workspace = "acme.corfedo.test", PatchSchema = "urn:ietf:params:scim:api:messages:2.0:PatchOp";
    private static readonly Guid EntraTenant = Guid.Parse("8f0f43b5-2a77-4d4b-9a49-21d7b9b0c7a1");
    private PostgresDatabase _database = null!;
    private string _keys = null!;
    private static readonly Guid SyncingEntraTenant = Guid.Parse("1c3a8f00-5d1e-4c55-9a52-6a3e0f7b2d10");
    private Guid _tenant, _entra, _okta, _entraSyncing, _oktaSyncing;
    private string _entraToken = null!, _oktaToken = null!, _entraSyncingToken = null!, _oktaSyncingToken = null!;
    private ProfileFiles? _files;
    private WebApplication? _app;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _database = await PostgresDatabase.CreateAsync();
        _keys = Path.Combine(Path.GetTempPath(), "corfedo-scim-users-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_keys);
        File.WriteAllBytes(Path.Combine(_keys, "host-v1.key"), RandomNumberGenerator.GetBytes(32));
        File.WriteAllText(Path.Combine(_keys, "active-key"), "host-v1\n");
        using var encryption = SecretKeyDirectory.Load(_keys);
        await using var db = Database();
        var secrets = new SecretStorage(db, encryption);
        _tenant = Guid.NewGuid();
        // Directory changes are audited as the installation's system actor.
        db.AddRange(new Tenant { TenantId = _tenant, Name = "Acme", Slug = "acme" }, new TenantAccessState { TenantId = _tenant },
            new TenantSlug { Slug = "acme", TenantId = _tenant, CreatedAt = DateTimeOffset.UtcNow },
            new Actor { ActorId = Guid.NewGuid(), Kind = ActorKind.System });
        (Guid Directory, string Token) AddDirectory(string issuer, SignInTemplate preset, SignInSubjectMapping mapping, bool syncing = false)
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
                TenantId = _tenant, DirectoryId = directory, CredentialId = Guid.NewGuid(), Hash = SHA256.HashData(secret), CreatedAt = DateTimeOffset.UtcNow,
                CreatedByActorId = Guid.NewGuid()
            });
            return (directory, Convert.ToBase64String(secret).TrimEnd('=').Replace('+', '-').Replace('/', '_'));
        }
        (_entra, _entraToken) = AddDirectory($"https://login.microsoftonline.com/{EntraTenant:D}/v2.0", SignInTemplate.EntraId, SignInSubjectMapping.EntraObjectId);
        (_okta, _oktaToken) = AddDirectory("https://acme.okta.test", SignInTemplate.Okta, SignInSubjectMapping.Subject);
        (_entraSyncing, _entraSyncingToken) = AddDirectory(EntraIssuer(SyncingEntraTenant), SignInTemplate.EntraId, SignInSubjectMapping.EntraObjectId, syncing: true);
        (_oktaSyncing, _oktaSyncingToken) = AddDirectory("https://people.okta.test", SignInTemplate.Okta, SignInSubjectMapping.Subject, syncing: true);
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
    public async Task An_Entra_shaped_sequence_stages_finds_updates_and_deletes_users()
    {
        using var http = await StartAsync();
        var users = $"/scim/v2/{_entra:D}/Users";
        var objectId = Guid.NewGuid();
        // Entra ID looks the user up before creating it.
        var lookup = await SendAsync(http, HttpMethod.Get, users + "?filter=" + Uri.EscapeDataString("userName eq \"Test_User@contoso.test\""), _entraToken);
        Assert.Equal((200, 0), (lookup.Status, (int)lookup.Body!["totalResults"]!));
        var create = $$"""
            {
              "schemas": ["urn:ietf:params:scim:schemas:core:2.0:User", "urn:ietf:params:scim:schemas:extension:enterprise:2.0:User"],
              "externalId": "{{objectId:D}}", "userName": "Test_User@contoso.test", "active": true,
              "emails": [{ "primary": true, "type": "work", "value": "Test_User@contoso.test" }],
              "meta": { "resourceType": "User" }, "name": { "formatted": "Test User", "familyName": "User", "givenName": "Test" }, "roles": [],
              "urn:ietf:params:scim:schemas:extension:enterprise:2.0:User": { "department": "Engineering" }
            }
            """;
        var created = await SendAsync(http, HttpMethod.Post, users, _entraToken, create);
        Assert.True(created.Status == 201, created.Text);
        var id = (string)created.Body!["id"]!;
        Assert.Equal($"https://{Workspace}{users}/{id}", created.Location);
        Assert.Equal((true, "Test", "work"), ((bool)created.Body["active"]!, (string?)created.Body["name"]!["givenName"], (string?)created.Body["emails"]![0]!["type"]));
        // The identity key is the one an Entra ID sign-in of the same person resolves to, which the directory's proof compares.
        var signIn = new OidcTrustConfiguration
        {
            ConnectionId = Guid.NewGuid(), Revision = 1, Name = "Entra ID", Issuer = $"https://login.microsoftonline.com/{EntraTenant:D}/v2.0", ClientId = "client",
            ClientSecret = "secret", Scopes = ["openid"], SubjectMapping = SignInSubjectMapping.EntraObjectId
        }.Subject(new ClaimsPrincipal(new ClaimsIdentity([new Claim("tid", EntraTenant.ToString("D")), new Claim("oid", objectId.ToString("D"))])));
        Assert.Equal(signIn, (await UserAsync(Guid.Parse(id))).Subject);

        // A repeated POST after a lost response conflicts, and Entra ID finds the user with a filter.
        var repeated = await SendAsync(http, HttpMethod.Post, users, _entraToken, create);
        Assert.Equal((409, "uniqueness"), (repeated.Status, (string?)repeated.Body!["scimType"]));
        var found = await SendAsync(http, HttpMethod.Get, users + "?filter=" + Uri.EscapeDataString($"externalId eq \"{objectId:D}\""), _entraToken);
        Assert.Equal([id], found.Body!["Resources"]!.AsArray().Select(x => (string)x!["id"]!));

        var patch = $$"""
            {
              "schemas": ["{{PatchSchema}}"],
              "Operations": [
                { "op": "Replace", "path": "active", "value": "False" },
                { "op": "Add", "path": "emails[type eq \"work\"].value", "value": "test.user@contoso.test" },
                { "op": "Replace", "path": "urn:ietf:params:scim:schemas:extension:enterprise:2.0:User:department", "value": "Sales" }
              ]
            }
            """;
        var patched = await SendAsync(http, HttpMethod.Patch, $"{users}/{id}", _entraToken, patch);
        Assert.Equal((200, false, "test.user@contoso.test"), (patched.Status, (bool)patched.Body!["active"]!, (string?)patched.Body["emails"]![0]!["value"]));
        var revision = (await UserAsync(Guid.Parse(id))).Revision;
        // IdPs resend unchanged state; it changes nothing.
        Assert.Equal(200, (await SendAsync(http, HttpMethod.Patch, $"{users}/{id}", _entraToken, patch)).Status);
        Assert.Equal(revision, (await UserAsync(Guid.Parse(id))).Revision);
        // The person a user describes never changes.
        var moved = await SendAsync(http, HttpMethod.Patch, $"{users}/{id}", _entraToken,
            $$"""{ "schemas": ["{{PatchSchema}}"], "Operations": [{ "op": "Replace", "path": "externalId", "value": "{{Guid.NewGuid():D}}" }] }""");
        Assert.Equal((400, "mutability"), (moved.Status, (string?)moved.Body!["scimType"]));
        var notObjectId = await SendAsync(http, HttpMethod.Post, users, _entraToken, """{ "userName": "other@contoso.test", "externalId": "not-a-guid" }""");
        Assert.Equal((400, "invalidValue"), (notObjectId.Status, (string?)notObjectId.Body!["scimType"]));

        Assert.Equal(204, (await SendAsync(http, HttpMethod.Delete, $"{users}/{id}", _entraToken)).Status);
        Assert.Equal(404, (await SendAsync(http, HttpMethod.Delete, $"{users}/{id}", _entraToken)).Status);
        Assert.Equal(404, (await SendAsync(http, HttpMethod.Get, $"{users}/{id}", _entraToken)).Status);
        Assert.Equal(0, (int)(await SendAsync(http, HttpMethod.Get, users, _entraToken)).Body!["totalResults"]!);
        // Tombstones do not count: provisioning again creates a user with a new id.
        var again = await SendAsync(http, HttpMethod.Post, users, _entraToken, create);
        Assert.Equal(201, again.Status);
        Assert.NotEqual(id, (string)again.Body!["id"]!);

        // Refused changes are problems until a later write to the same user succeeds: the deletion resolved the identity key change. The
        // repeated create, and reading or deleting a user that is gone, are no problems.
        await using var db = Database();
        Assert.Equal([(ScimProblemCause.IdentityKeyMissing, (Guid?)null, "other@contoso.test")], (await db.ScimRequestProblems.IgnoreQueryFilters()
            .Where(x => x.DirectoryId == _entra).Select(x => new { x.Cause, x.ResourceId, x.SubjectName }).ToListAsync(Ct)).Select(x => (x.Cause, x.ResourceId, x.SubjectName!)));
        // Staging changes no actor, identity or membership.
        Assert.All(await db.ScimDirectoryUsers.IgnoreQueryFilters().ToListAsync(Ct), x => Assert.Null(x.ActorId));
        Assert.Empty(await db.ExternalIdentities.IgnoreQueryFilters().ToListAsync(Ct));
    }

    [Fact]
    public async Task An_Okta_shaped_sequence_replaces_and_deactivates_users_and_pages_through_the_list()
    {
        using var http = await StartAsync();
        var users = $"/scim/v2/{_okta:D}/Users";
        string User(string userName, string externalId, string given, bool active = true) => $$"""
            {
              "schemas": ["urn:ietf:params:scim:schemas:core:2.0:User"], "userName": "{{userName}}", "externalId": "{{externalId}}",
              "name": { "givenName": "{{given}}", "familyName": "Jensen" }, "emails": [{ "primary": true, "value": "{{userName}}", "type": "work" }],
              "displayName": "{{given}} Jensen", "locale": "en-US", "groups": [], "password": "1mz050nq", "active": {{(active ? "true" : "false")}}
            }
            """;
        Assert.Equal(0, (int)(await SendAsync(http, HttpMethod.Get, users + "?filter=" + Uri.EscapeDataString("userName eq \"babs@acme.test\"") + "&startIndex=1&count=100",
            _oktaToken)).Body!["totalResults"]!);
        var created = await SendAsync(http, HttpMethod.Post, users, _oktaToken, User("babs@acme.test", "00u1", "Barbara"));
        Assert.Equal(201, created.Status);
        var id = (string)created.Body!["id"]!;
        // userName compares case-insensitively, for lookups and uniqueness.
        Assert.Equal(1, (int)(await SendAsync(http, HttpMethod.Get, users + "?filter=" + Uri.EscapeDataString("userName eq \"BABS@acme.test\""), _oktaToken))
            .Body!["totalResults"]!);
        Assert.Equal(409, (await SendAsync(http, HttpMethod.Post, users, _oktaToken, User("Babs@Acme.test", "00u2", "Other"))).Status);

        var replaced = await SendAsync(http, HttpMethod.Put, $"{users}/{id}", _oktaToken, User("babs@acme.test", "00u1", "Babs"));
        Assert.Equal((200, "Babs Jensen"), (replaced.Status, (string?)replaced.Body!["displayName"]));
        var revision = (await UserAsync(Guid.Parse(id))).Revision;
        Assert.Equal(200, (await SendAsync(http, HttpMethod.Put, $"{users}/{id}", _oktaToken, User("babs@acme.test", "00u1", "Babs"))).Status);
        Assert.Equal(revision, (await UserAsync(Guid.Parse(id))).Revision);
        // Okta's custom apps send every update, deactivation included, as a PUT without externalId, which keeps it.
        var deactivated = await SendAsync(http, HttpMethod.Put, $"{users}/{id}", _oktaToken, $$"""
            {
              "schemas": ["urn:ietf:params:scim:schemas:core:2.0:User"], "id": "{{id}}", "userName": "babs@acme.test",
              "name": { "givenName": "Babs", "familyName": "Jensen" }, "emails": [{ "primary": true, "value": "babs@acme.test", "type": "work" }],
              "active": false, "groups": [], "meta": { "resourceType": "User" }
            }
            """);
        Assert.Equal((200, false, "00u1"), (deactivated.Status, (bool)deactivated.Body!["active"]!, (string?)deactivated.Body["externalId"]));
        Assert.Equal("00u1", (await UserAsync(Guid.Parse(id))).ExternalId);
        var reactivated = await SendAsync(http, HttpMethod.Patch, $"{users}/{id}", _oktaToken,
            $$"""{ "schemas": ["{{PatchSchema}}"], "Operations": [{ "op": "replace", "value": { "active": true } }] }""");
        Assert.Equal((200, true), (reactivated.Status, (bool)reactivated.Body!["active"]!));
        var deactivatedAgain = await SendAsync(http, HttpMethod.Patch, $"{users}/{id}", _oktaToken,
            $$"""{ "schemas": ["{{PatchSchema}}"], "Operations": [{ "op": "replace", "value": { "active": false } }] }""");
        Assert.Equal((200, false), (deactivatedAgain.Status, (bool)deactivatedAgain.Body!["active"]!));
        // A PUT without active keeps it; a different externalId is refused.
        var kept = await SendAsync(http, HttpMethod.Put, $"{users}/{id}", _oktaToken, """{ "userName": "babs@acme.test", "externalId": "00u1" }""");
        Assert.Equal((false, false), ((bool)kept.Body!["active"]!, kept.Body.AsObject().ContainsKey("name")));
        var changed = await SendAsync(http, HttpMethod.Put, $"{users}/{id}", _oktaToken, """{ "userName": "babs@acme.test", "externalId": "00u5" }""");
        Assert.Equal((400, "mutability"), (changed.Status, (string?)changed.Body!["scimType"]));

        foreach (var (userName, externalId) in new[] { ("carol@acme.test", "00u3"), ("dave@acme.test", "00u4") })
            Assert.Equal(201, (await SendAsync(http, HttpMethod.Post, users, _oktaToken, User(userName, externalId, "X"))).Status);
        var pages = new List<string>();
        for (var start = 1; start <= 3; start++)
        {
            var page = await SendAsync(http, HttpMethod.Get, $"{users}?startIndex={start}&count=1", _oktaToken);
            Assert.Equal((3, 1, start), ((int)page.Body!["totalResults"]!, (int)page.Body["itemsPerPage"]!, (int)page.Body["startIndex"]!));
            pages.Add((string)page.Body["Resources"]![0]!["id"]!);
        }
        Assert.Equal(3, pages.Distinct().Count());
        var invalid = await SendAsync(http, HttpMethod.Get, users + "?filter=" + Uri.EscapeDataString("userName sw \"b\""), _oktaToken);
        Assert.Equal((400, "invalidFilter"), (invalid.Status, (string?)invalid.Body!["scimType"]));
        var large = await SendAsync(http, HttpMethod.Post, users, _oktaToken, User(new string('a', 70_000), "00u9", "Big"));
        Assert.Equal(413, large.Status);
    }

    [Fact]
    public async Task An_Entra_shaped_sequence_in_a_syncing_directory_adopts_deactivates_reactivates_removes_and_restores_a_member()
    {
        var (actor, session, objectId) = await AddEntraMemberAsync();
        using var http = await StartAsync();
        var users = $"/scim/v2/{_entraSyncing:D}/Users";
        var create = $$"""
            {
              "schemas": ["urn:ietf:params:scim:schemas:core:2.0:User"], "externalId": "{{objectId:D}}", "userName": "Dana@contoso.test", "active": true,
              "displayName": "Dana Directory", "emails": [{ "primary": true, "type": "work", "value": "Dana@contoso.test" }]
            }
            """;
        Assert.Equal(0, (int)(await SendAsync(http, HttpMethod.Get, users + "?filter=" + Uri.EscapeDataString("userName eq \"Dana@contoso.test\""), _entraSyncingToken))
            .Body!["totalResults"]!);
        var created = await SendAsync(http, HttpMethod.Post, users, _entraSyncingToken, create);
        Assert.True(created.Status == 201, created.Text);
        var id = (string)created.Body!["id"]!;
        var adopted = await MemberAsync(actor);
        Assert.Equal(((Guid?)_entraSyncing, "Dana Directory", 1L, (DateTimeOffset?)null), (adopted.SourceDirectoryId, adopted.DisplayName, adopted.CredentialRevision,
            await SessionRevokedAtAsync(session)));
        Assert.Equal(409, (await SendAsync(http, HttpMethod.Post, users, _entraSyncingToken, create)).Status);
        Assert.Equal(1, (int)(await SendAsync(http, HttpMethod.Get, users + "?filter=" + Uri.EscapeDataString($"externalId eq \"{objectId:D}\""), _entraSyncingToken))
            .Body!["totalResults"]!);

        string Active(string value) => $$"""{ "schemas": ["{{PatchSchema}}"], "Operations": [{ "op": "Replace", "path": "active", "value": "{{value}}" }] }""";
        // Deactivation revokes the member's credentials in the workspace and advances the credential revision; resending it changes nothing.
        Assert.Equal(200, (await SendAsync(http, HttpMethod.Patch, $"{users}/{id}", _entraSyncingToken, Active("False"))).Status);
        var deactivated = await MemberAsync(actor);
        Assert.Equal(2L, deactivated.CredentialRevision);
        Assert.NotNull(await SessionRevokedAtAsync(session));
        var audited = await AuditCountAsync();
        Assert.Equal(200, (await SendAsync(http, HttpMethod.Patch, $"{users}/{id}", _entraSyncingToken, Active("False"))).Status);
        Assert.Equal((2L, audited), ((await MemberAsync(actor)).CredentialRevision, await AuditCountAsync()));
        // Reactivation advances the revision again, so the person signs in afresh; the revoked session stays revoked.
        Assert.Equal(200, (await SendAsync(http, HttpMethod.Patch, $"{users}/{id}", _entraSyncingToken, Active("True"))).Status);
        Assert.Equal(3L, (await MemberAsync(actor)).CredentialRevision);

        // Deletion removes the membership and keeps its local state and managing directory; provisioning again restores it.
        Assert.Equal(204, (await SendAsync(http, HttpMethod.Delete, $"{users}/{id}", _entraSyncingToken)).Status);
        var removed = await MemberAsync(actor);
        Assert.Equal((true, MembershipState.Active, (Guid?)_entraSyncing), (removed.RemovedAt is not null, removed.State, removed.SourceDirectoryId));
        var again = await SendAsync(http, HttpMethod.Post, users, _entraSyncingToken, create);
        Assert.Equal(201, again.Status);
        Assert.NotEqual(id, (string)again.Body!["id"]!);
        var restored = await MemberAsync(actor);
        Assert.Equal(((DateTimeOffset?)null, MembershipRole.Member), (restored.RemovedAt, restored.Role));
        Assert.True(restored.CredentialRevision > removed.CredentialRevision);

        await using var db = Database();
        var events = await db.AuditEvents.IgnoreQueryFilters().Where(x => x.TenantId == _tenant && x.Source == AuditSourceKind.Directory).ToListAsync(Ct);
        var directoryReferenced = (await db.AuditEventReferences.IgnoreQueryFilters().Where(x => x.Role == AuditReferenceRole.Directory).Select(x => x.AuditEventId)
            .ToListAsync(Ct)).ToHashSet();
        Assert.Equal(new[] { "membership.removed", "scim.user.changed", "scim.user.changed", "scim.user.provisioned", "scim.user.provisioned", "session.revoked" },
            events.Select(x => x.Action).Order());
        var credential = await db.ScimDirectoryCredentials.IgnoreQueryFilters().Where(x => x.DirectoryId == _entraSyncing).Select(x => x.CredentialId).SingleAsync(Ct);
        Assert.All(events, x => Assert.Equal((AuditCredentialKind.ScimCredential, (Guid?)credential), (x.CredentialKind!.Value, x.CredentialReference)));
        Assert.All(events.Where(x => x.Action != "session.revoked"), x => Assert.Contains(x.AuditEventId, directoryReferenced));
    }

    [Fact]
    public async Task An_Okta_shaped_sequence_in_a_syncing_directory_provisions_a_new_person_and_follows_put_deactivation()
    {
        using var http = await StartAsync();
        var users = $"/scim/v2/{_oktaSyncing:D}/Users";
        string User(bool active, bool externalId = true) => $$"""
            {
              "schemas": ["urn:ietf:params:scim:schemas:core:2.0:User"], "userName": "eve@acme.test", {{(externalId ? "\"externalId\": \"00uE\"," : "")}}
              "name": { "givenName": "Eve", "familyName": "Ng" }, "emails": [{ "primary": true, "value": "eve@acme.test", "type": "work" }],
              "active": {{(active ? "true" : "false")}}, "groups": []
            }
            """;
        var created = await SendAsync(http, HttpMethod.Post, users, _oktaSyncingToken, User(true));
        Assert.True(created.Status == 201, created.Text);
        var id = Guid.Parse((string)created.Body!["id"]!);
        var actor = (await UserAsync(id)).ActorId!.Value;
        await using (var db = Database())
        {
            var identity = await db.ExternalIdentities.IgnoreQueryFilters().SingleAsync(x => x.ActorId == actor, Ct);
            Assert.Equal(("https://people.okta.test", "00uE", (DateTimeOffset?)null), (identity.Issuer, identity.Subject, identity.VerifiedAt));
        }
        var member = await MemberAsync(actor);
        Assert.Equal((MembershipState.Active, (Guid?)_oktaSyncing, "Eve Ng", 1L), (member.State, member.SourceDirectoryId, member.DisplayName, member.CredentialRevision));
        // Okta's custom apps deactivate and reactivate with a PUT that omits externalId.
        Assert.Equal(200, (await SendAsync(http, HttpMethod.Put, $"{users}/{id:D}", _oktaSyncingToken, User(false, externalId: false))).Status);
        Assert.Equal((false, 2L), ((await UserAsync(id)).Active, (await MemberAsync(actor)).CredentialRevision));
        Assert.Equal(200, (await SendAsync(http, HttpMethod.Put, $"{users}/{id:D}", _oktaSyncingToken, User(false, externalId: false))).Status);
        Assert.Equal(2L, (await MemberAsync(actor)).CredentialRevision);
        Assert.Equal(200, (await SendAsync(http, HttpMethod.Put, $"{users}/{id:D}", _oktaSyncingToken, User(true, externalId: false))).Status);
        Assert.Equal(3L, (await MemberAsync(actor)).CredentialRevision);
        Assert.Equal(204, (await SendAsync(http, HttpMethod.Delete, $"{users}/{id:D}", _oktaSyncingToken)).Status);
        Assert.NotNull((await MemberAsync(actor)).RemovedAt);
    }

    [Fact]
    public async Task User_names_compare_in_one_case_mapping_and_malformed_or_unrecorded_requests_get_their_own_error()
    {
        using var http = await StartAsync();
        var users = $"/scim/v2/{_okta:D}/Users";
        var created = await SendAsync(http, HttpMethod.Post, users, _oktaToken, """{ "userName": "Ägnes@acme.test", "externalId": "00u7" }""");
        Assert.Equal(201, created.Status);
        // Lookups and uniqueness compare the same lowered key, beyond ASCII too.
        var found = await SendAsync(http, HttpMethod.Get, users + "?filter=" + Uri.EscapeDataString("userName eq \"äGNES@ACME.test\""), _oktaToken);
        Assert.Equal([(string)created.Body!["id"]!], found.Body!["Resources"]!.AsArray().Select(x => (string)x!["id"]!));
        var duplicate = await SendAsync(http, HttpMethod.Post, users, _oktaToken, """{ "userName": "ÄGNES@ACME.TEST", "externalId": "00u8" }""");
        Assert.Equal((409, "uniqueness"), (duplicate.Status, (string?)duplicate.Body!["scimType"]));

        // Values PostgreSQL cannot store and bodies that repeat a property are refused as SCIM errors.
        var control = await SendAsync(http, HttpMethod.Post, users, _oktaToken, """{ "userName": "nul\u0000@acme.test", "externalId": "00u9" }""");
        Assert.Equal((400, "invalidValue"), (control.Status, (string?)control.Body!["scimType"]));
        var controlFilter = await SendAsync(http, HttpMethod.Get, users + "?filter=" + Uri.EscapeDataString("userName eq \"nul\\u0000\""), _oktaToken);
        Assert.Equal((400, "invalidFilter"), (controlFilter.Status, (string?)controlFilter.Body!["scimType"]));
        var repeated = await SendAsync(http, HttpMethod.Post, users, _oktaToken, """{ "userName": "a@acme.test", "userName": "b@acme.test", "externalId": "00u9" }""");
        Assert.Equal((400, "invalidSyntax"), (repeated.Status, (string?)repeated.Body!["scimType"]));

        // A problem that cannot be recorded still answers its own status: here the credential was revoked without the change being
        // announced, so the snapshot still accepts it and the recording's database check refuses it.
        await using (var db = Database())
            await db.ScimDirectoryCredentials.IgnoreQueryFilters().Where(x => x.DirectoryId == _okta)
                .ExecuteUpdateAsync(x => x.SetProperty(c => c.RevokedAt, DateTimeOffset.UtcNow), Ct);
        Assert.Equal(400, (await SendAsync(http, HttpMethod.Post, users, _oktaToken, """{ "userName": "c@acme.test", "userName": "d@acme.test" }""")).Status);
        // Two unreadable requests before it are one problem counted twice; a userName with a control character is not stored as the problem's name.
        await using var check = Database();
        Assert.Equal(new[] { (ScimProblemCause.Malformed, 2L, (string?)null), (ScimProblemCause.InvalidValue, 1L, null), (ScimProblemCause.UserNameTaken, 1L, "ÄGNES@ACME.TEST") }
            .Order(), (await check.ScimRequestProblems.IgnoreQueryFilters().Where(x => x.DirectoryId == _okta).Select(x => new { x.Cause, x.Count, x.SubjectName })
            .ToListAsync(Ct)).Select(x => (x.Cause, x.Count, x.SubjectName)).Order());
    }

    [Theory]
    // A rotation that ends the old credential at once sets its expiry while the change waits; the change evaluates expiry once it holds the lock.
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_credential_revoked_or_expired_while_a_change_waits_for_the_tenant_access_lock_is_refused(bool expired)
    {
        using var http = await StartAsync();
        var users = $"/scim/v2/{_okta:D}/Users";
        var created = await SendAsync(http, HttpMethod.Post, users, _oktaToken, """{ "userName": "erin@acme.test", "externalId": "00u5" }""");
        var id = Guid.Parse((string)created.Body!["id"]!);

        await using var holder = Database();
        await using (var transaction = await holder.Database.BeginTransactionAsync(Ct))
        {
            await holder.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM identity.tenant_access WHERE \"TenantId\" = {_tenant} FOR UPDATE", Ct);
            var change = SendAsync(http, HttpMethod.Patch, $"{users}/{id:D}", _oktaToken,
                $$"""{ "schemas": ["{{PatchSchema}}"], "Operations": [{ "op": "replace", "path": "displayName", "value": "Erin" }] }""");
            await using (var observer = Database())
                await Eventual.UntilAsync(async () => await observer.Database.SqlQueryRaw<bool>("""
                    SELECT EXISTS (SELECT 1 FROM pg_locks locks JOIN pg_stat_activity activity ON activity.pid = locks.pid
                        WHERE activity.datname = current_database() AND NOT locks.granted) AS "Value"
                    """).SingleAsync(Ct), "the change to wait for the tenant access lock");
            var credentials = holder.ScimDirectoryCredentials.IgnoreQueryFilters().Where(x => x.DirectoryId == _okta);
            if (expired) await credentials.ExecuteUpdateAsync(x => x.SetProperty(c => c.ExpiresAt, DateTimeOffset.UtcNow), Ct);
            else await credentials.ExecuteUpdateAsync(x => x.SetProperty(c => c.RevokedAt, DateTimeOffset.UtcNow), Ct);
            await transaction.CommitAsync(Ct);
            Assert.Equal(401, (await change).Status);
        }
        Assert.Null((await UserAsync(id)).DisplayName);
    }

    [Fact]
    public async Task A_problem_whose_detail_carries_a_NUL_from_the_request_is_recorded_with_it_escaped()
    {
        using var http = await StartAsync();
        var users = $"/scim/v2/{_okta:D}/Users";
        var ann = Guid.Parse((string)(await SendAsync(http, HttpMethod.Post, users, _oktaToken, """{ "userName": "ann@acme.test", "externalId": "00u1" }""")).Body!["id"]!);
        var patch = $$"""{ "schemas": ["{{PatchSchema}}"], "Operations": [{ "op": "replace", "path": "nick\u0000name", "value": "A" }] }""";
        Assert.Equal(400, (await SendAsync(http, HttpMethod.Patch, $"{users}/{ann:D}", _oktaToken, patch)).Status);
        await using var db = Database();
        var problem = await db.ScimRequestProblems.IgnoreQueryFilters().SingleAsync(x => x.DirectoryId == _okta, Ct);
        Assert.Equal("The path nick\\u0000name is not an attribute path.", problem.Detail);
    }

    [Fact]
    public async Task Problems_are_counted_per_cause_and_user_named_from_the_stored_user_resolved_by_a_later_success_and_kept_to_the_most_recent()
    {
        using var http = await StartAsync();
        var users = $"/scim/v2/{_okta:D}/Users";
        async Task<(ScimProblemCause Cause, Guid? ResourceId, string? Name, long Count)[]> ProblemsAsync()
        {
            await using var db = Database();
            return [.. (await db.ScimRequestProblems.IgnoreQueryFilters().Where(x => x.DirectoryId == _okta).ToListAsync(Ct))
                .Select(x => (x.Cause, x.ResourceId, x.SubjectName, x.Count)).Order()];
        }
        var ann = Guid.Parse((string)(await SendAsync(http, HttpMethod.Post, users, _oktaToken, """{ "userName": "Ann@acme.test", "externalId": "00u1" }""")).Body!["id"]!);

        // A second person with Ann's userName, sent twice, is one problem; an identity key change of Ann by id is named after the stored user.
        const string Other = """{ "userName": "ann@acme.test", "externalId": "00u2" }""";
        Assert.Equal(409, (await SendAsync(http, HttpMethod.Post, users, _oktaToken, Other)).Status);
        Assert.Equal(409, (await SendAsync(http, HttpMethod.Post, users, _oktaToken, Other)).Status);
        var move = $$"""{ "schemas": ["{{PatchSchema}}"], "Operations": [{ "op": "replace", "path": "externalId", "value": "00u9" }] }""";
        Assert.Equal(400, (await SendAsync(http, HttpMethod.Patch, $"{users}/{ann:D}", _oktaToken, move)).Status);
        // Repeating Ann's create, and reading or deleting users that do not exist, are expected and record nothing.
        Assert.Equal(409, (await SendAsync(http, HttpMethod.Post, users, _oktaToken, """{ "userName": "Ann@acme.test", "externalId": "00u1" }""")).Status);
        Assert.Equal(404, (await SendAsync(http, HttpMethod.Get, $"{users}/{Guid.NewGuid():D}", _oktaToken)).Status);
        Assert.Equal(404, (await SendAsync(http, HttpMethod.Delete, $"{users}/{Guid.NewGuid():D}", _oktaToken)).Status);
        Assert.Equal([(ScimProblemCause.IdentityKeyChanged, (Guid?)ann, "Ann@acme.test", 1L), (ScimProblemCause.UserNameTaken, null, "ann@acme.test", 2L)],
            await ProblemsAsync());

        // A successful change of Ann resolves her problem; once she is gone, the other person's create succeeds and resolves theirs.
        var rename = $$"""{ "schemas": ["{{PatchSchema}}"], "Operations": [{ "op": "replace", "path": "displayName", "value": "Ann" }] }""";
        Assert.Equal(200, (await SendAsync(http, HttpMethod.Patch, $"{users}/{ann:D}", _oktaToken, rename)).Status);
        Assert.Equal([(ScimProblemCause.UserNameTaken, (Guid?)null, "ann@acme.test", 2L)], await ProblemsAsync());
        Assert.Equal(204, (await SendAsync(http, HttpMethod.Delete, $"{users}/{ann:D}", _oktaToken)).Status);
        Assert.Equal(201, (await SendAsync(http, HttpMethod.Post, users, _oktaToken, Other)).Status);
        Assert.Empty(await ProblemsAsync());

        // The directory keeps its most recently seen problems.
        for (var index = 0; index < ProvisioningRules.KeptProblems + 3; index++)
            Assert.Equal(400, (await SendAsync(http, HttpMethod.Post, users, _oktaToken, $$"""{ "userName": "user{{index}}@acme.test" }""")).Status);
        var kept = await ProblemsAsync();
        Assert.Equal(ProvisioningRules.KeptProblems, kept.Length);
        Assert.DoesNotContain(kept, x => x.Name is "user0@acme.test" or "user1@acme.test" or "user2@acme.test");
        Assert.All(kept, x => Assert.Equal(ScimProblemCause.IdentityKeyMissing, x.Cause));
    }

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

    private static string EntraIssuer(Guid tenant) => $"https://login.microsoftonline.com/{tenant:D}/v2.0";

    // An active member with an Entra identity in the syncing directory's population and a live session in the workspace.
    private async Task<(Guid Actor, Guid Session, Guid ObjectId)> AddEntraMemberAsync()
    {
        await using var db = Database();
        var (actor, session, objectId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var issuer = EntraIssuer(SyncingEntraTenant);
        var connection = await db.ScimDirectories.IgnoreQueryFilters().Where(x => x.DirectoryId == _entraSyncing).Select(x => x.ConnectionId).SingleAsync(Ct);
        db.Actors.Add(new Actor { ActorId = actor });
        db.ExternalIdentities.Add(new()
        {
            ActorId = actor, Issuer = issuer, SubjectMapping = SignInSubjectMapping.EntraObjectId, Subject = $"{SyncingEntraTenant:D}/{objectId:D}", DisplayName = "Dana from sign-in"
        });
        db.Memberships.Add(new() { TenantId = _tenant, ActorId = actor, DisplayName = "Dana from sign-in" });
        db.AuthenticationSessions.Add(new()
        {
            SessionId = session, ActorId = actor, ConnectionId = connection, TenantId = _tenant, ActorSecurityRevision = 1, IdentityRevision = 1, CredentialRevision = 1,
            CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
        });
        await db.SaveChangesAsync(Ct);
        return (actor, session, objectId);
    }

    private async Task<TenantMembership> MemberAsync(Guid actor)
    {
        await using var db = Database();
        return await db.Memberships.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.TenantId == _tenant && x.ActorId == actor, Ct);
    }

    private async Task<DateTimeOffset?> SessionRevokedAtAsync(Guid session)
    {
        await using var db = Database();
        return await db.AuthenticationSessions.IgnoreQueryFilters().Where(x => x.SessionId == session).Select(x => x.RevokedAt).SingleAsync(Ct);
    }

    private async Task<int> AuditCountAsync()
    {
        await using var db = Database();
        return await db.AuditEvents.IgnoreQueryFilters().CountAsync(x => x.TenantId == _tenant, Ct);
    }

    private async Task<ScimDirectoryUser> UserAsync(Guid id)
    {
        await using var db = Database();
        return await db.ScimDirectoryUsers.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.UserId == id, Ct);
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
