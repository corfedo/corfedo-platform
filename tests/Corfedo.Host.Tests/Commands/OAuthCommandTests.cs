using Corfedo.Contracts.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using System.Text.Json;
using Corfedo.Data.Entities.Identity;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Processes;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Host.Tests.Commands;

/// <summary>Runs the real privileged operator commands against PostgreSQL with configuration files.</summary>
[Trait("Category", "Integration")]
public sealed class OAuthCommandTests : IAsyncLifetime
{
    private IdentityFixture _identity = null!;
    private string _directory = null!;

    public async ValueTask InitializeAsync()
    {
        _identity = await IdentityFixture.CreateAsync();
        _directory = Path.Combine(Path.GetTempPath(), "corfedo-oauth-commands-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    public async ValueTask DisposeAsync()
    {
        await _identity.DisposeAsync();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    private async Task<(int Exit, string Output, string Error)> RunAsync(string family, string action, object configuration, string? connection = null)
    {
        var file = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(configuration));
        var result = await TestProcess.RunAsync("dotnet", [typeof(Corfedo.Host.Commands.OAuthAdministrationCommand).Assembly.Location, family, action, "--configuration", file],
            new Dictionary<string, string>
            {
                ["CORFEDO_ConnectionStrings__Migration"] = connection ?? _identity.Database.ConnectionString,
                ["CORFEDO_Hosting__Mode"] = "MultiTenant", ["CORFEDO_Hosting__BaseDomain"] = OAuthWorld.BaseDomain,
                ["CORFEDO_Hosting__FinderOrigin"] = OAuthWorld.Hosting.FinderOrigin!.AbsoluteUri
            }, "", TimeSpan.FromSeconds(60));
        return (result.ExitCode, result.StandardOutput, result.StandardError);
    }

    [Fact]
    public async Task Api_key_creation_takes_a_public_key_file_and_rotation_needs_the_connection_revision()
    {
        var repository = await Corfedo.Testing.Catalog.CatalogTestData.AddRepositoryAsync(_identity);
        var provisioned = await RunAsync("service-account", "create", new { TenantId = _identity.Tenant, Name = "Indexer", Description = "Search indexer",
            TenantRoles = new[] { "RepositoryReader" }, RepositoryReaderIds = new[] { repository } });
        Assert.True(provisioned.Exit == 0, provisioned.Output + provisioned.Error);
        var actor = JsonDocument.Parse(provisioned.Output).RootElement.GetProperty("ActorId").GetGuid();
        await using (var db = _identity.SystemDb())
        {
            Assert.Equal(ActorKind.ServiceAccount, (await db.Actors.SingleAsync(x => x.ActorId == actor, cancellationToken: TestContext.Current.CancellationToken)).Kind);
            Assert.Equal(MembershipRole.Member, (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.ActorId == actor, cancellationToken: TestContext.Current.CancellationToken)).Role);
            var profile = await db.ServiceAccounts.IgnoreQueryFilters().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal("Indexer", profile.Name); Assert.Equal("Search indexer", profile.Description);
            Assert.Equal(TenantRole.RepositoryReader, (await db.ActorGrants.IgnoreQueryFilters().SingleAsync(x => x.ActorId == actor, cancellationToken: TestContext.Current.CancellationToken)).Role);
            Assert.Equal(repository, (await db.RepositoryActorGrants.IgnoreQueryFilters().SingleAsync(x => x.ActorId == actor, cancellationToken: TestContext.Current.CancellationToken)).RepositoryId);
            var audit = await db.AuditEvents.IgnoreQueryFilters().SingleAsync(x => x.Action == "oauth.service_account.created", cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(_identity.Tenant, audit.TenantId);
            Assert.Equal(ActorKind.System, (await db.Actors.SingleAsync(x => x.ActorId == audit.ActorId, cancellationToken: TestContext.Current.CancellationToken)).Kind);
            Assert.Equal(2, (await db.TenantAccessStates.IgnoreQueryFilters().SingleAsync(x => x.TenantId == _identity.Tenant, cancellationToken: TestContext.Current.CancellationToken)).Revision);
        }
        using var first = new ApiKeySigningKey(); using var second = new ApiKeySigningKey();
        await File.WriteAllTextAsync(Path.Combine(_directory, "public.json"), JsonSerializer.Serialize(first.Public, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(_directory, "keys.json"), JsonSerializer.Serialize(new { keys = new[] { second.Public } }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), TestContext.Current.CancellationToken);
        var registered = await RunAsync("api-key", "create", new { TenantId = _identity.Tenant, ActorId = actor, Label = "Indexer key",
            Capabilities = new[] { ClientScopes.RepositoriesCodeRead }, PublicKeyFile = "public.json", RepositorySelection = new { Mode = "Only", RepositoryIds = new[] { repository } } });
        Assert.True(registered.Exit == 0, registered.Output + registered.Error);
        var connectionId = JsonDocument.Parse(registered.Output).RootElement.GetProperty("ClientConnectionId").GetGuid();
        await using (var db = _identity.SystemDb())
        {
            Assert.Equal(Corfedo.Data.Entities.OAuth.RepositorySelectionMode.Only, (await db.ClientConnections.IgnoreQueryFilters().SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).RepositorySelection);
            Assert.Equal(repository, (await db.ClientConnectionRepositories.IgnoreQueryFilters().SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).RepositoryId);
        }
        var status = JsonDocument.Parse((await RunAsync("api-key", "status", new { ClientConnectionId = connectionId })).Output).RootElement;
        Assert.Equal([first.Private.KeyId], status.GetProperty("KeyIds").EnumerateArray().Select(x => x.GetString()));
        Assert.True(status.GetProperty("Valid").GetBoolean());
        var stale = await RunAsync("api-key", "set-keys", new { TenantId = _identity.Tenant, ClientConnectionId = connectionId, RetainKeyIds = Array.Empty<string>(), PublicKeySetFile = "keys.json", ExpectedRevision = 9 });
        Assert.NotEqual(0, stale.Exit);
        var rotated = await RunAsync("api-key", "set-keys", new { TenantId = _identity.Tenant, ClientConnectionId = connectionId, RetainKeyIds = Array.Empty<string>(), PublicKeySetFile = "keys.json", ExpectedRevision = status.GetProperty("Revision").GetInt64() });
        Assert.True(rotated.Exit == 0, rotated.Output + rotated.Error);
        var changed = JsonDocument.Parse(rotated.Output).RootElement;
        Assert.Equal([second.Private.KeyId], changed.GetProperty("KeyIds").EnumerateArray().Select(x => x.GetString()));
        await File.WriteAllTextAsync(Path.Combine(_directory, "overlap.json"), JsonSerializer.Serialize(new { keys = new[] { first.Public } },
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), TestContext.Current.CancellationToken);
        var overlap = await RunAsync("api-key", "set-keys", new { TenantId = _identity.Tenant, ClientConnectionId = connectionId, RetainKeyIds = new[] { second.Private.KeyId },
            PublicKeySetFile = "overlap.json", ExpectedRevision = changed.GetProperty("Revision").GetInt64() });
        Assert.True(overlap.Exit == 0, overlap.Output + overlap.Error);
        var overlapping = JsonDocument.Parse(overlap.Output).RootElement;
        Assert.Equal(new[] { first.Private.KeyId, second.Private.KeyId }.Order(), overlapping.GetProperty("KeyIds").EnumerateArray().Select(x => x.GetString()).Order());
        var retired = await RunAsync("api-key", "set-keys", new { TenantId = _identity.Tenant, ClientConnectionId = connectionId, RetainKeyIds = new[] { second.Private.KeyId },
            ExpectedRevision = overlapping.GetProperty("Revision").GetInt64() });
        Assert.True(retired.Exit == 0, retired.Output + retired.Error);
        changed = JsonDocument.Parse(retired.Output).RootElement;
        Assert.Equal([second.Private.KeyId], changed.GetProperty("KeyIds").EnumerateArray().Select(x => x.GetString()));
        var wrongRevision = await RunAsync("api-key", "revoke", new { TenantId = _identity.Tenant, ClientConnectionId = connectionId, ExpectedRevision = 9 });
        Assert.NotEqual(0, wrongRevision.Exit);
        // A key named with another workspace does not exist for the command.
        var wrongTenant = await RunAsync("api-key", "revoke", new { TenantId = _identity.OtherTenant, ClientConnectionId = connectionId,
            ExpectedRevision = changed.GetProperty("Revision").GetInt64() });
        Assert.NotEqual(0, wrongTenant.Exit); Assert.Contains("The API key does not exist", wrongTenant.Error);
        var wrongTenantKeys = await RunAsync("api-key", "set-keys", new { TenantId = _identity.OtherTenant, ClientConnectionId = connectionId,
            RetainKeyIds = new[] { second.Private.KeyId }, PublicKeySetFile = "overlap.json", ExpectedRevision = changed.GetProperty("Revision").GetInt64() });
        Assert.NotEqual(0, wrongTenantKeys.Exit); Assert.Contains("The API key does not exist", wrongTenantKeys.Error);
        var wrongTenantConnection = await RunAsync("oauth-connection", "revoke", new { TenantId = _identity.OtherTenant, ClientConnectionId = connectionId,
            ExpectedRevision = changed.GetProperty("Revision").GetInt64() });
        Assert.NotEqual(0, wrongTenantConnection.Exit); Assert.Contains("The connection does not exist", wrongTenantConnection.Error);
        var revoked = await RunAsync("api-key", "revoke", new { TenantId = _identity.Tenant, ClientConnectionId = connectionId, ExpectedRevision = changed.GetProperty("Revision").GetInt64() });
        Assert.True(revoked.Exit == 0, revoked.Output + revoked.Error);
        var result = JsonDocument.Parse(revoked.Output).RootElement;
        Assert.True(result.GetProperty("Revoked").GetBoolean()); Assert.False(result.GetProperty("Valid").GetBoolean());
        var connectionStatus = JsonDocument.Parse((await RunAsync("api-key", "status", new { ClientConnectionId = connectionId })).Output).RootElement;
        Assert.False(connectionStatus.GetProperty("Valid").GetBoolean());
        Assert.Equal([second.Private.KeyId], connectionStatus.GetProperty("KeyIds").EnumerateArray().Select(x => x.GetString()));
        var again = await RunAsync("api-key", "revoke", new { TenantId = _identity.Tenant, ClientConnectionId = connectionId, ExpectedRevision = connectionStatus.GetProperty("Revision").GetInt64() });
        Assert.False(JsonDocument.Parse(again.Output).RootElement.GetProperty("Revoked").GetBoolean());
        Assert.Equal(connectionStatus.GetProperty("Revision").GetInt64(), JsonDocument.Parse(again.Output).RootElement.GetProperty("Revision").GetInt64());
        Assert.NotEqual(0, (await RunAsync("api-key", "set-keys", new { TenantId = _identity.Tenant, ClientConnectionId = connectionId, RetainKeyIds = Array.Empty<string>(), PublicKeySetFile = "keys.json", ExpectedRevision = connectionStatus.GetProperty("Revision").GetInt64() })).Exit);
    }

    [Fact]
    public async Task Generated_api_key_registers_rotates_and_authenticates_a_code_read_grant()
    {
        await using var world = await OAuthWorld.CreateAsync();
        var provisioned = await RunAsync("service-account", "create", new { TenantId = world.Identity.Tenant, Name = "Generated account",
            TenantRoles = Array.Empty<string>(), RepositoryReaderIds = Array.Empty<long>() }, world.Database.ConnectionString);
        Assert.True(provisioned.Exit == 0, provisioned.Output + provisioned.Error);
        var actor = JsonDocument.Parse(provisioned.Output).RootElement.GetProperty("ActorId").GetGuid();
        object Registration(string? publicFile, string? keyFile, Guid? targetActor = null) => new
        {
            TenantId = world.Identity.Tenant, ActorId = targetActor ?? actor, Label = "Generated",
            Capabilities = new[] { ClientScopes.RepositoriesCodeRead }, PublicKeyFile = publicFile, KeyFile = keyFile,
            RepositorySelection = new { Mode = "All", RepositoryIds = Array.Empty<long>() }
        };
        async Task<(int Exit, string Output, string Error)> Command(string action, object config) =>
            await RunAsync("api-key", action, config, world.Database.ConnectionString);
        var path = Path.Combine(_directory, "credential.json");
        var registered = await Command("create", Registration(null, "credential.json"));
        Assert.True(registered.Exit == 0, registered.Output + registered.Error);
        using var file = JsonDocument.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
        var root = file.RootElement;
        Assert.Equal("corfedo_api_key", root.GetProperty("type").GetString());
        Assert.False(root.TryGetProperty("version", out _));
        var clientId = root.GetProperty("clientId").GetString()!;
        Assert.StartsWith("ck_", clientId); Assert.Equal(25, clientId.Length);
        var connectionId = root.GetProperty("clientConnectionId").GetGuid();
        Assert.Equal(world.Identity.Tenant, root.GetProperty("tenantId").GetGuid());
        Assert.Equal(actor, root.GetProperty("actorId").GetGuid());
        Assert.Equal(OAuthWorld.IssuerUri.AbsoluteUri, root.GetProperty("apiBaseUri").GetString());
        var key = new JsonWebKey(root.GetProperty("key").GetRawText());
        Assert.Equal("EC", key.Kty); Assert.Equal("P-256", key.Crv); Assert.True(key.HasPrivateKey);
        Assert.Equal(Base64UrlEncoder.Encode(key.ComputeJwkThumbprint()), key.Kid);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        await world.OperatorServicesAsync(async services =>
        {
            var applications = services.GetRequiredService<IOpenIddictApplicationManager>();
            var application = (await applications.FindByClientIdAsync(clientId, TestContext.Current.CancellationToken))!;
            var publicKeys = (await applications.GetJsonWebKeySetAsync(application, TestContext.Current.CancellationToken))!;
            Assert.Single(publicKeys.Keys); Assert.False(publicKeys.Keys[0].HasPrivateKey);
            Assert.Equal(key.X, publicKeys.Keys[0].X); Assert.Equal(key.Y, publicKeys.Keys[0].Y);
            Assert.Contains("ft:dpop", await applications.GetRequirementsAsync(application, TestContext.Current.CancellationToken));
            return 0;
        });
        Assert.DoesNotContain(key.D, registered.Output + registered.Error);
        Assert.Equal(path, JsonDocument.Parse(registered.Output).RootElement.GetProperty("KeyFile").GetString());
        var issuer = await world.StartIssuerAsync(); using var client = issuer.Client(); using var proof = new DpopKey();
        var token = await OAuthClient.AssertionAsync(client, clientId, OAuthClient.Assertion(key, SecurityAlgorithms.EcdsaSha256, clientId), proofKey: proof);
        Assert.True(token.Succeeded, token.Error);
        var jwt = new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(token.AccessToken);
        Assert.Equal(ClientScopes.RepositoriesCodeRead, jwt.GetClaim("scope").Value);
        var api = await world.StartApiAsync();
        using var reader = proof.Client(api, token.AccessToken!);
        using var response = await reader.GetAsync("/api/v1/connection", TestContext.Current.CancellationToken);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var info = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        Assert.Equal(world.Identity.Tenant, info.GetProperty("tenantId").GetGuid()); Assert.Equal(actor, info.GetProperty("actorId").GetGuid());
        Assert.Equal(connectionId, info.GetProperty("clientConnectionId").GetGuid());
        async Task<(string[] KeyIds, long Revision)> StatusAsync()
        {
            var status = JsonDocument.Parse((await Command("status", new { ClientConnectionId = connectionId })).Output).RootElement;
            return (status.GetProperty("KeyIds").EnumerateArray().Select(x => x.GetString()!).ToArray(), status.GetProperty("Revision").GetInt64());
        }
        var before = await StatusAsync();
        var existing = await Command("create", Registration(null, "credential.json"));
        Assert.NotEqual(0, existing.Exit);
        await using (var db = world.Identity.SystemDb()) Assert.Single(await db.ClientConnectionsInScope().ToArrayAsync(TestContext.Current.CancellationToken));
        Assert.Equal(key.D, JsonDocument.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)).RootElement.GetProperty("key").GetProperty("d").GetString());
        var collision = await Command("set-keys", new { TenantId = world.Identity.Tenant, ClientConnectionId = connectionId, RetainKeyIds = Array.Empty<string>(), KeyFile = "credential.json", ExpectedRevision = before.Revision });
        Assert.NotEqual(0, collision.Exit);
        var unchanged = await StatusAsync();
        Assert.Equal([key.Kid], unchanged.KeyIds);
        Assert.Equal(before.Revision, unchanged.Revision);
        var failed = await Command("create", Registration(null, "failed.json", world.Identity.Actor));
        Assert.NotEqual(0, failed.Exit); Assert.False(File.Exists(Path.Combine(_directory, "failed.json")));
        foreach (var config in new[] { Registration("public.json", "both.json"), Registration(null, null) })
            Assert.NotEqual(0, (await Command("create", config)).Exit);
        foreach (var config in new[] {
            new { TenantId = world.Identity.Tenant, ClientConnectionId = connectionId, RetainKeyIds = Array.Empty<string>(), PublicKeySetFile = (string?)"public.json", KeyFile = (string?)"both.json", ExpectedRevision = before.Revision },
            new { TenantId = world.Identity.Tenant, ClientConnectionId = connectionId, RetainKeyIds = Array.Empty<string>(), PublicKeySetFile = (string?)null, KeyFile = (string?)null, ExpectedRevision = before.Revision } })
            Assert.NotEqual(0, (await Command("set-keys", config)).Exit);
        var failedRotation = await Command("set-keys", new { TenantId = world.Identity.Tenant, ClientConnectionId = connectionId, RetainKeyIds = Array.Empty<string>(), KeyFile = "failed-rotation.json", ExpectedRevision = 9 });
        Assert.NotEqual(0, failedRotation.Exit); Assert.False(File.Exists(Path.Combine(_directory, "failed-rotation.json")));
        var rotated = await Command("set-keys", new { TenantId = world.Identity.Tenant, ClientConnectionId = connectionId, RetainKeyIds = Array.Empty<string>(), KeyFile = "rotated.json", ExpectedRevision = before.Revision });
        Assert.True(rotated.Exit == 0, rotated.Output + rotated.Error);
        var rotation = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_directory, "rotated.json"), TestContext.Current.CancellationToken)).RootElement;
        Assert.Equal(connectionId, rotation.GetProperty("clientConnectionId").GetGuid()); Assert.Equal(actor, rotation.GetProperty("actorId").GetGuid());
        var nextKey = new JsonWebKey(rotation.GetProperty("key").GetRawText());
        Assert.DoesNotContain(nextKey.D, rotated.Output + rotated.Error);
        var nextToken = await OAuthClient.AssertionAsync(client, clientId, OAuthClient.Assertion(nextKey, SecurityAlgorithms.EcdsaSha256, clientId), proofKey: proof);
        Assert.True(nextToken.Succeeded, nextToken.Error);
        var retired = await OAuthClient.AssertionAsync(client, clientId, OAuthClient.Assertion(key, SecurityAlgorithms.EcdsaSha256, clientId), proofKey: proof);
        Assert.Equal("invalid_client", retired.Error);
        using var retained = await reader.GetAsync("/api/v1/connection", TestContext.Current.CancellationToken);
        Assert.True(retained.IsSuccessStatusCode, await retained.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal([nextKey.Kid], (await StatusAsync()).KeyIds);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_directory, "rotated.json")));
        var fresh = JsonDocument.Parse((await Command("status", new { ClientConnectionId = connectionId })).Output).RootElement;
        var revoked = await Command("revoke", new { TenantId = world.Identity.Tenant, ClientConnectionId = connectionId, ExpectedRevision = fresh.GetProperty("Revision").GetInt64() });
        Assert.True(revoked.Exit == 0, revoked.Output + revoked.Error);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await reader.GetAsync("/api/v1/connection", TestContext.Current.CancellationToken)).StatusCode);
        Assert.NotNull((await OAuthClient.AssertionAsync(client, clientId, OAuthClient.Assertion(nextKey, SecurityAlgorithms.EcdsaSha256, clientId), proofKey: proof)).Error);
    }

    [Fact]
    public async Task Service_account_inputs_cannot_assign_access_management_or_foreign_repositories()
    {
        var foreign = await Corfedo.Testing.Catalog.CatalogTestData.AddRepositoryAsync(_identity, _identity.OtherTenant);
        foreach (var roles in new[] { new[] { "AccessManager" }, new[] { "unknown" }, new[] { "RepositoryReader", "RepositoryReader" } })
            Assert.NotEqual(0, (await RunAsync("service-account", "create", new { TenantId = _identity.Tenant, Name = "Invalid",
                TenantRoles = roles, RepositoryReaderIds = Array.Empty<long>() })).Exit);
        Assert.NotEqual(0, (await RunAsync("service-account", "create", new { TenantId = _identity.Tenant, Name = "Invalid",
            TenantRoles = Array.Empty<string>(), RepositoryReaderIds = new[] { foreign } })).Exit);
        await using (var db = _identity.SystemDb()) Assert.Empty(await db.ServiceAccounts.IgnoreQueryFilters().ToArrayAsync(TestContext.Current.CancellationToken));
        var created = await RunAsync("service-account", "create", new { TenantId = _identity.Tenant, Name = "Unique",
            TenantRoles = new[] { "RepositoryReader", "RepositoryAdministrator" }, RepositoryReaderIds = Array.Empty<long>() });
        Assert.True(created.Exit == 0, created.Output + created.Error);
        Assert.NotEqual(0, (await RunAsync("service-account", "create", new { TenantId = _identity.Tenant, Name = "UNIQUE",
            TenantRoles = Array.Empty<string>(), RepositoryReaderIds = Array.Empty<long>() })).Exit);
        await using var check = _identity.SystemDb();
        Assert.Single(await check.ServiceAccounts.IgnoreQueryFilters().ToArrayAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, await check.ActorGrants.IgnoreQueryFilters().CountAsync(x => x.ActorId == JsonDocument.Parse(created.Output).RootElement.GetProperty("ActorId").GetGuid(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Unknown_fields_and_private_keys_are_rejected()
    {
        var unknown = await RunAsync("oauth-connection", "status", new { ClientConnectionId = Guid.NewGuid(), Surprise = true });
        Assert.NotEqual(0, unknown.Exit);
        using var key = new ApiKeySigningKey();
        var privateJwk = JsonWebKeyConverter.ConvertFromECDsaSecurityKey(key.Private);
        File.WriteAllText(Path.Combine(_directory, "private.json"), JsonSerializer.Serialize(privateJwk));
        var privateKeys = await RunAsync("api-key", "create", new { TenantId = _identity.Tenant, ActorId = _identity.Actor, Label = "Private key",
            Capabilities = new[] { ClientScopes.RepositoriesCodeRead }, PublicKeyFile = "private.json", ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
            RepositorySelection = new { Mode = "All", RepositoryIds = Array.Empty<long>() } });
        Assert.NotEqual(0, privateKeys.Exit);
        Assert.DoesNotContain(privateJwk.D, privateKeys.Output + privateKeys.Error);
        Assert.DoesNotContain("PRIVATE", privateKeys.Output + privateKeys.Error, StringComparison.OrdinalIgnoreCase);
    }
}
