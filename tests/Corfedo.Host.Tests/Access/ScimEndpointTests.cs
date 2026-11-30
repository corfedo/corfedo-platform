using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Persistence;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using Corfedo.Troupe.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Host.Tests.Access;

/// <summary>
/// The scim role alone on the runtime grant set, behind a simulated trusted TLS-terminating proxy: the real Host executable, and the profile
/// composed in process where a test observes its database commands and operations.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ScimEndpointTests : IAsyncLifetime
{
    private const string Workspace = "acme.corfedo.test", UserSchema = "urn:ietf:params:scim:schemas:core:2.0:User";
    private PostgresDatabase _database = null!;
    private string _keys = null!;
    private Guid _tenant, _directory, _otherTenant, _otherDirectory;
    private string _token = null!, _rotated = null!, _revoked = null!, _expired = null!, _otherToken = null!, _otherRotated = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _database = await PostgresDatabase.CreateAsync();
        _keys = Path.Combine(Path.GetTempPath(), "corfedo-scim-host-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_keys);
        File.WriteAllBytes(Path.Combine(_keys, "host-v1.key"), RandomNumberGenerator.GetBytes(32));
        File.WriteAllText(Path.Combine(_keys, "active-key"), "host-v1\n");
        using var encryption = SecretKeyDirectory.Load(_keys);
        await using var db = Database();
        var secrets = new SecretStorage(db, encryption);
        var now = DateTimeOffset.UtcNow;
        (Guid Directory, string[] Tokens) AddWorkspace(string slug, params (DateTimeOffset? Expires, bool Revoked)[] credentials)
        {
            var tenant = Guid.NewGuid();
            db.AddRange(new Tenant { TenantId = tenant, Name = slug, Slug = slug }, new TenantAccessState { TenantId = tenant },
                new TenantSlug { Slug = slug, TenantId = tenant, CreatedAt = now });
            var connection = SignInConnectionSeed.Add(db, secrets, tenant, Guid.NewGuid(), "https://idp.example.test/" + slug, "client").ConnectionId;
            var directory = Guid.NewGuid();
            db.ScimDirectories.Add(new()
            {
                TenantId = tenant, DirectoryId = directory, ConnectionId = connection, Preset = SignInTemplate.Okta, State = ScimDirectoryState.Draft,
                Issuer = "https://idp.example.test/" + slug, SubjectMapping = SignInSubjectMapping.Subject, CreatedAt = now, CreatedByActorId = Guid.NewGuid()
            });
            var tokens = credentials.Select(credential =>
            {
                var (token, hash) = Generate();
                db.ScimDirectoryCredentials.Add(new()
                {
                    TenantId = tenant, DirectoryId = directory, CredentialId = Guid.NewGuid(), Hash = hash, CreatedAt = now, CreatedByActorId = Guid.NewGuid(),
                    ExpiresAt = credential.Expires, RevokedAt = credential.Revoked ? now : null
                });
                return token;
            }).ToArray();
            if (slug == "acme-previous") _tenant = tenant; else _otherTenant = tenant;
            return (directory, tokens);
        }
        string[] acme;
        (_directory, acme) = AddWorkspace("acme-previous", (null, false), (now.AddDays(1), false), (null, true), (now.AddMinutes(-1), false));
        (_token, _rotated, _revoked, _expired) = (acme[0], acme[1], acme[2], acme[3]);
        string[] other;
        (_otherDirectory, other) = AddWorkspace("beta", (null, false), (now.AddDays(1), false));
        (_otherToken, _otherRotated) = (other[0], other[1]);
        await db.SaveChangesAsync(Ct);
        (await db.Tenants.IgnoreQueryFilters().SingleAsync(x => x.TenantId == _tenant, Ct)).Slug = "acme";
        db.TenantSlugs.Add(new() { Slug = "acme", TenantId = _tenant, CreatedAt = now });
        await db.SaveChangesAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        if (Directory.Exists(_keys)) Directory.Delete(_keys, true);
    }

    [Fact]
    public async Task Discovery_answers_only_a_working_credential_of_the_directory_in_the_hosts_workspace()
    {
        await using var host = HostProcess.Start(["serve", "--profile", "scim"], new Dictionary<string, string>
        {
            ["CORFEDO_ConnectionStrings__Corfedo"] = await _database.CreateConnectionAsync(GrantSet.Runtime),
            ["CORFEDO_Hosting__Mode"] = "MultiTenant", ["CORFEDO_Hosting__BaseDomain"] = "corfedo.test", ["CORFEDO_Hosting__FinderOrigin"] = "https://app.corfedo.test/",
            ["CORFEDO_Hosting__TrustedProxies__0"] = "127.0.0.1", ["CORFEDO_Hosting__TrustedProxies__1"] = "::1"
        });
        var address = await host.ListeningAsync(TimeSpan.FromSeconds(60));
        using var http = Client(address, Workspace);
        await ReadyAsync(http, () => host.Output);
        var root = $"/scim/v2/{_directory:D}/";

        var config = await SendAsync(http, root + "ServiceProviderConfig", _token);
        Assert.True(config.Status == 200, host.Output);
        Assert.Equal("application/scim+json", config.MediaType);
        Assert.Equal((true, false, 200), ((bool)config.Body!["patch"]!["supported"]!, (bool)config.Body["bulk"]!["supported"]!, (int)config.Body["filter"]!["maxResults"]!));
        Assert.Equal($"https://{Workspace}{root}ServiceProviderConfig", (string?)config.Body["meta"]!["location"]);
        var types = await SendAsync(http, root + "ResourceTypes", _token);
        Assert.Equal(["User", "Group"], types.Body!["Resources"]!.AsArray().Select(x => (string)x!["id"]!));
        var schema = await SendAsync(http, root + "Schemas/" + UserSchema, _token);
        Assert.Equal((200, UserSchema), (schema.Status, (string?)schema.Body!["id"]));
        Assert.Equal(["userName", "name", "displayName", "active", "emails"], schema.Body["attributes"]!.AsArray().Select(x => (string)x!["name"]!));
        await using (var db = Database())
            Assert.NotNull((await db.ScimDirectoryCredentials.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.DirectoryId == _directory && x.Hash == Hash(_token), Ct)).LastUsedAt);

        // A rotated-in credential works, and so does the directory URL on the workspace's previous host.
        Assert.Equal(200, (await SendAsync(http, root + "ResourceTypes/User", _rotated)).Status);
        using (var alias = Client(address, "acme-previous.corfedo.test"))
            Assert.Equal(200, (await SendAsync(alias, root + "Schemas", _token)).Status);

        // No credential, a malformed one, a wrong, revoked or expired one, an unknown directory and another workspace's directory with its own
        // credential get the same answer.
        var refusals = new[]
        {
            await SendAsync(http, root + "ServiceProviderConfig", null), await SendAsync(http, root + "ServiceProviderConfig", "not-a-token"),
            await SendAsync(http, root + "ServiceProviderConfig", Generate().Token), await SendAsync(http, root + "ServiceProviderConfig", _revoked),
            await SendAsync(http, root + "ServiceProviderConfig", _expired), await SendAsync(http, $"/scim/v2/{Guid.NewGuid():D}/ServiceProviderConfig", _token),
            await SendAsync(http, $"/scim/v2/{_otherDirectory:D}/ServiceProviderConfig", _otherToken)
        };
        Assert.All(refusals, x => Assert.Equal((401, "Bearer", refusals[0].Text), (x.Status, x.Challenge, x.Text)));
        Assert.Equal(["urn:ietf:params:scim:api:messages:2.0:Error"], refusals[0].Body!["schemas"]!.AsArray().Select(x => (string)x!));
        Assert.Equal("401", (string?)refusals[0].Body!["status"]);

        // A read of an unknown schema answers 404 without a problem for the Provisioning page; it counts as the credential's use.
        await using (var db = Database())
            await db.ScimDirectoryCredentials.IgnoreQueryFilters().Where(x => x.DirectoryId == _directory).ExecuteUpdateAsync(x => x.SetProperty(c => c.LastUsedAt, (DateTimeOffset?)null), Ct);
        Assert.Equal(404, (await SendAsync(http, root + "Schemas/urn:example:unknown", _token)).Status);
        Assert.Equal(401, (await SendAsync(http, root + "Schemas/urn:example:other", null)).Status);
        await using (var db = Database())
        {
            Assert.Empty(await db.ScimRequestProblems.IgnoreQueryFilters().ToListAsync(Ct));
            Assert.True(await db.ScimDirectoryCredentials.IgnoreQueryFilters().AnyAsync(x => x.DirectoryId == _directory && x.LastUsedAt != null, Ct));
        }

        // Other paths under /scim, and the finder host, answer 404 in the SCIM error format.
        var unknown = await SendAsync(http, root + "Bulk", _token);
        Assert.Equal((404, "application/scim+json"), (unknown.Status, unknown.MediaType));
        using (var finder = Client(address, "app.corfedo.test"))
        {
            var refused = await SendAsync(finder, root + "ServiceProviderConfig", _token);
            Assert.Equal((404, "404"), (refused.Status, (string?)refused.Body!["status"]));
        }

        // A credential sent over plain HTTP is not used.
        using (var plain = Client(address, Workspace, https: false))
            Assert.Equal(400, (await SendAsync(plain, root + "ServiceProviderConfig", _token)).Status);

        // Credentials are checked in memory; a change is refused once it is announced. A revoked credential:
        await ChangeDirectoryAsync(_directory, db => Credential(db, _rotated).RevokedAt = DateTimeOffset.UtcNow);
        await RefusedAsync(http, root, _rotated);
        Assert.Equal(200, (await SendAsync(http, root + "Schemas", _token)).Status);
        // A credential rotated out (its expiry brought forward), then a detached directory, in another workspace:
        using (var beta = Client(address, "beta.corfedo.test"))
        {
            var other = $"/scim/v2/{_otherDirectory:D}/";
            Assert.Equal(200, (await SendAsync(beta, other + "Schemas", _otherRotated)).Status);
            await ChangeDirectoryAsync(_otherDirectory, db => Credential(db, _otherRotated).ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1));
            await RefusedAsync(beta, other, _otherRotated);
            Assert.Equal(200, (await SendAsync(beta, other + "Schemas", _otherToken)).Status);
            await ChangeDirectoryAsync(_otherDirectory, async db =>
            {
                var directory = await db.ScimDirectories.IgnoreQueryFilters().SingleAsync(x => x.DirectoryId == _otherDirectory, Ct);
                (directory.State, directory.DetachedAt) = (ScimDirectoryState.Detached, DateTimeOffset.UtcNow);
            });
            await RefusedAsync(beta, other, _otherToken);
        }
        // A suspended workspace:
        await using (var db = Database())
        {
            (await db.Tenants.IgnoreQueryFilters().SingleAsync(x => x.TenantId == _tenant, Ct)).State = TenantState.Suspended;
            var access = await db.TenantAccessStates.IgnoreQueryFilters().SingleAsync(x => x.TenantId == _tenant, Ct);
            access.Revision++;
            ChangeFeed.Record(db, ChangeKind.TenantAccess, _tenant, (string?)null, access.Revision);
            await db.SaveChangesAsync(Ct);
        }
        await RefusedAsync(http, root, _token);
    }

    [Fact]
    public async Task Refused_requests_are_answered_from_memory_without_an_operation_or_a_transaction()
    {
        var capture = new DatabaseCommandCapture();
        capture.ScopeToRequests();
        var operations = new ConcurrentQueue<string>();
        using var files = new ProfileFiles();
        await using var app = await ProfileHost.StartAsync("scim",
            ProfileHost.Configuration(files, OAuthWorld.Hosting, await _database.CreateConnectionAsync(GrantSet.Runtime), null), builder =>
            {
                builder.InterceptProductDatabase(capture);
                builder.TestServices(ProfileHost.Owner, services => services.AddHttpContextAccessor()
                    .AddSingleton<IInvocationObserver>(new OperationLog(operations)));
            });
        using var http = Client(app.ListenerAddress("http"), Workspace);
        await ReadyAsync(http, () => string.Empty);
        var root = $"/scim/v2/{_directory:D}/";
        // The first request on the workspace's host loads the workspace's snapshot.
        Assert.Equal(200, (await SendAsync(http, root + "ServiceProviderConfig", _token)).Status);
        Assert.Equal(["access.scim.authenticate"], operations);

        // Wrong credentials, another workspace's directory and a directory that does not exist are refused from the held value.
        capture.Reset();
        operations.Clear();
        foreach (var token in new[] { null, "not-a-token", Generate().Token, _revoked, _expired })
            Assert.Equal(401, (await SendAsync(http, root + "ServiceProviderConfig", token)).Status);
        Assert.Equal(401, (await SendAsync(http, root + "Schemas/urn:example:unknown", Generate().Token)).Status);
        Assert.Equal(401, (await SendAsync(http, $"/scim/v2/{_otherDirectory:D}/ServiceProviderConfig", _otherToken)).Status);
        Assert.Equal(401, (await SendAsync(http, $"/scim/v2/{Guid.NewGuid():D}/ServiceProviderConfig", _token)).Status);
        Assert.Empty(operations);
        Assert.Empty(capture.Commands);
        Assert.Equal(0, capture.TransactionStarts);
    }

    private sealed class OperationLog(ConcurrentQueue<string> operations) : IInvocationObserver
    {
        public IDisposable? Begin(OperationDescriptor descriptor)
        {
            operations.Enqueue(descriptor.Id);
            return null;
        }
    }

    private static ScimDirectoryCredential Credential(CorfedoDbContext db, string token) =>
        db.ScimDirectoryCredentials.IgnoreQueryFilters().Single(x => x.Hash == Hash(token));

    /// <summary>Changes a directory or its credentials and announces it, as directory administration does.</summary>
    private async Task ChangeDirectoryAsync(Guid directoryId, Func<CorfedoDbContext, Task> change)
    {
        await using var db = Database();
        await change(db);
        var directory = await db.ScimDirectories.IgnoreQueryFilters().SingleAsync(x => x.DirectoryId == directoryId, Ct);
        directory.Revision++;
        ChangeFeed.Record(db, ChangeKind.ScimDirectory, directory.TenantId, directory.DirectoryId, directory.Revision);
        await db.SaveChangesAsync(Ct);
    }

    private Task ChangeDirectoryAsync(Guid directoryId, Action<CorfedoDbContext> change) =>
        ChangeDirectoryAsync(directoryId, db => { change(db); return Task.CompletedTask; });

    private static Task RefusedAsync(HttpClient http, string root, string token) =>
        Eventual.UntilAsync(async () => (await SendAsync(http, root + "ServiceProviderConfig", token)).Status == 401, "the announced change to refuse the credential");

    private static (string Token, byte[] Hash) Generate()
    {
        var secret = RandomNumberGenerator.GetBytes(32);
        return (Convert.ToBase64String(secret).TrimEnd('=').Replace('+', '-').Replace('/', '_'), SHA256.HashData(secret));
    }

    private static byte[] Hash(string token) =>
        SHA256.HashData(Convert.FromBase64String(token.Replace('-', '+').Replace('_', '/') + "="));

    private CorfedoDbContext Database() =>
        new(ProductDatabaseOptions.Create(_database.ConnectionString), new DatabaseAccessScope { Kind = DatabaseAccessKind.System });

    private sealed record Response(int Status, string? MediaType, string? Challenge, string Text, JsonNode? Body);

    private static async Task<Response> SendAsync(HttpClient http, string path, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return new((int)response.StatusCode, response.Content.Headers.ContentType?.MediaType, response.Headers.WwwAuthenticate.ToString() is { Length: > 0 } c ? c : null,
            text, text.Length == 0 ? null : JsonNode.Parse(text));
    }

    private static async Task ReadyAsync(HttpClient http, Func<string> output)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        HttpResponseMessage ready;
        // A readiness probe reaches the process directly: the health endpoints do not answer a request the trusted proxy forwards.
        using var direct = new HttpClient { BaseAddress = http.BaseAddress };
        do { ready = await direct.GetAsync("/health/ready", Ct); if (ready.IsSuccessStatusCode) break; await Task.Delay(250, Ct); } while (DateTime.UtcNow < deadline);
        Assert.True(ready.IsSuccessStatusCode, output());
    }

    // Requests go to the host process on loopback as a trusted proxy forwards them: the public host and the HTTPS scheme.
    private static HttpClient Client(Uri address, string host, bool https = true) =>
        new(new Proxy(address, host, https) { InnerHandler = new HttpClientHandler { AllowAutoRedirect = false } }) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(15) };

    private sealed class Proxy(Uri address, string host, bool https) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri = new Uri(address, request.RequestUri!.PathAndQuery);
            request.Headers.Host = host;
            request.Headers.Add("X-Forwarded-Proto", https ? "https" : "http");
            return base.SendAsync(request, cancellationToken);
        }
    }
}
