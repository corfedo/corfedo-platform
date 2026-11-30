using Corfedo.Testing.Composition;
using Corfedo.Testing.Execution;
using Corfedo.Runtime.Execution;
using Corfedo.Identity.Composition;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Corfedo.Runtime.Audit;
using Corfedo.Identity.ApiKeys;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Corfedo.Runtime.Persistence;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;

namespace Corfedo.Host.Tests.Identity;

/// <summary>The real Host executable in the issuer role, behind a simulated trusted TLS-terminating proxy on loopback.</summary>
[Trait("Category", "Integration")]
public sealed class IssuerHostTests : IAsyncLifetime
{
    private PostgresDatabase _database = null!;
    private string _directory = null!;
    private string _secretKeys = null!;
    private string _keyFile = null!;
    private string _issuerConnection = null!;
    private readonly Dictionary<string, string> _workload = [];
    private readonly Dictionary<string, string> _internal = [];

    public async ValueTask InitializeAsync()
    {
        _database = await PostgresDatabase.CreateAsync();
        _directory = Path.Combine(Path.GetTempPath(), "corfedo-issuer-host-" + Guid.NewGuid().ToString("N"));
        _secretKeys = Path.Combine(_directory, "secrets");
        Directory.CreateDirectory(_secretKeys);
        File.WriteAllBytes(Path.Combine(_secretKeys, "host-v1.key"), RandomNumberGenerator.GetBytes(32));
        File.WriteAllText(Path.Combine(_secretKeys, "active-key"), "host-v1\n");
        _keyFile = OAuthKeyFiles.Write(_directory, "issuer-keys.json", OAuthKeyFiles.Set(
            OAuthKeyFiles.Signing("signing-new"), OAuthKeyFiles.Signing("signing-old"), OAuthKeyFiles.Encryption("encryption-1")));
        _issuerConnection = await _database.CreateConnectionAsync(GrantSet.Authentication, GrantSet.OAuthIssuer);
        // Without Web, the issuer admits sign-ins through its own Gateway client; the Gateway is never reached by these tests. Each profile
        // presents its own workload certificate.
        using (var certificates = new Corfedo.Testing.Transport.TestCertificates())
        {
            File.WriteAllText(_workload["CORFEDO_Workload__CertificateAuthorities"] = Path.Combine(_directory, "root.crt"), certificates.Root.ExportCertificatePem());
            _workload["CORFEDO_Workload__TrustDomain"] = Corfedo.Testing.Transport.TestCertificates.TrustDomain;
            foreach (var profile in new[] { "issuer", "issuer-gateway", "identity-and-resources", "api", "mcp" })
            {
                using var identity = certificates.IssueProfile(profile);
                Corfedo.Testing.Transport.TestCertificates.WritePem(identity, Path.Combine(_directory, $"{profile}.crt"), Path.Combine(_directory, $"{profile}.key"));
            }
            Identify(_workload, "issuer");
            _internal["CORFEDO_Kestrel__Endpoints__internal__Url"] = "https://127.0.0.1:0";
        }
        _workload["CORFEDO_Workload__Addresses__gateway"] = "https://gateway.test:8443";
        await using var db = new CorfedoDbContext(ProductDatabaseOptions.Create(_database.ConnectionString), new DatabaseAccessScope { Kind = DatabaseAccessKind.System });
        var workspace = Guid.NewGuid();
        // The previous slug stays an alias of the workspace.
        db.AddRange(new Tenant { TenantId = workspace, Name = "Acme", Slug = "acme" }, new TenantAccessState { TenantId = workspace },
            new TenantSlug { Slug = "acme-previous", TenantId = workspace, CreatedAt = DateTimeOffset.UtcNow },
            new TenantSlug { Slug = "acme", TenantId = workspace, CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
    }

    // Names the workload certificate of the profile the process serves.
    private void Identify(Dictionary<string, string> environment, string profile)
    {
        environment["CORFEDO_Workload__Certificate"] = Path.Combine(_directory, $"{profile}.crt");
        environment["CORFEDO_Workload__Key"] = Path.Combine(_directory, $"{profile}.key");
    }

    // The served workspace host; every other host under the base domain is unknown.
    private const string Workspace = "acme.corfedo.test";
    private const string Origin = "https://" + Workspace + "/";

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    private Dictionary<string, string> Environment(string? keyFile = null) => new Dictionary<string, string>
    {
        ["CORFEDO_ConnectionStrings__Corfedo"] = _issuerConnection, ["CORFEDO_ConnectionStrings__Authentication"] = _issuerConnection,
        ["CORFEDO_Secrets__KeyDirectory"] = _secretKeys,
        ["CORFEDO_Identity__OAuth__KeySetFile"] = keyFile ?? _keyFile
    }.Concat(Hosting()).Concat(_workload).ToDictionary();

    private static Dictionary<string, string> Hosting() => new()
    {
        ["CORFEDO_Hosting__Mode"] = "MultiTenant", ["CORFEDO_Hosting__BaseDomain"] = "corfedo.test", ["CORFEDO_Hosting__FinderOrigin"] = "https://app.corfedo.test/",
        ["CORFEDO_Hosting__TrustedProxies__0"] = "127.0.0.1", ["CORFEDO_Hosting__TrustedProxies__1"] = "::1"
    };

    private static HttpClient Client(Uri address) => new(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(15) };

    private static HttpRequestMessage Get(string path, bool proxiedHttps = true, string host = Workspace, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Host = host;
        if (proxiedHttps) request.Headers.Add("X-Forwarded-Proto", "https");
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        return request;
    }

    [Fact]
    public async Task The_issuer_role_starts_alone_and_publishes_only_public_signing_keys()
    {
        await using var host = HostProcess.Start(["serve", "--profile", "issuer"], Environment());
        using var client = Client(await host.ListeningAsync(TimeSpan.FromSeconds(60)));
        using var ready = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        using var jwks = await client.SendAsync(Get("/oauth/jwks"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, jwks.StatusCode);
        var text = await jwks.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var document = JsonDocument.Parse(text);
        var keys = document.RootElement.GetProperty("keys").EnumerateArray().ToArray();
        Assert.Equal(["signing-new", "signing-old"], keys.Select(x => x.GetProperty("kid").GetString()).Order());
        foreach (var key in keys)
            foreach (var secret in new[] { "d", "p", "q", "dp", "dq", "qi", "k" }) Assert.False(key.TryGetProperty(secret, out _), secret);
        Assert.DoesNotContain("encryption-1", text);
        Assert.DoesNotContain(_keyFile, host.Output);
        // PEM private key headers; temporary paths may contain "private" (macOS /private/var).
        Assert.DoesNotContain("PRIVATE KEY", host.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_issuer_starts_with_the_key_set_installation_secrets_generate_writes_and_publishes_its_signing_key()
    {
        var generatedSecrets = Path.Combine(_directory, "generated-secrets");
        var keyFile = Path.Combine(generatedSecrets, "oauth", "keys.json");
        await using (var generate = HostProcess.Start(["installation-secrets", "generate", "--output", generatedSecrets], new Dictionary<string, string>()))
        {
            await generate.Exited.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.True(generate.ExitCode == 0, generate.Output);
        }
        using var generated = JsonDocument.Parse(await File.ReadAllTextAsync(keyFile, TestContext.Current.CancellationToken));
        var signing = generated.RootElement.GetProperty("keys")[0];

        await using var host = HostProcess.Start(["serve", "--profile", "issuer"], Environment(keyFile));
        using var client = Client(await host.ListeningAsync(TimeSpan.FromSeconds(60)));
        using var ready = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        using var jwks = await client.SendAsync(Get("/oauth/jwks"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, jwks.StatusCode);
        using var document = JsonDocument.Parse(await jwks.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var published = Assert.Single(document.RootElement.GetProperty("keys").EnumerateArray());
        foreach (var member in new[] { "kid", "x", "y" }) Assert.Equal(signing.GetProperty(member).GetString(), published.GetProperty(member).GetString());
        Assert.False(published.TryGetProperty("d", out _));
    }

    [Fact]
    public async Task A_not_yet_valid_workload_certificate_fails_readiness_and_names_it_while_the_process_stays_live()
    {
        var path = Path.Combine(_directory, "issuer-future.crt");
        using (var certificates = new Corfedo.Testing.Transport.TestCertificates())
        using (var future = certificates.IssueProfile("issuer", notBefore: DateTimeOffset.UtcNow.AddHours(1)))
            Corfedo.Testing.Transport.TestCertificates.WritePem(future, path, Path.Combine(_directory, "issuer-future.key"));
        var environment = Environment();
        environment["CORFEDO_Workload__Certificate"] = path;
        environment["CORFEDO_Workload__Key"] = Path.Combine(_directory, "issuer-future.key");
        await using var host = HostProcess.Start(["serve", "--profile", "issuer"], environment);
        using var client = Client(await host.ListeningAsync(TimeSpan.FromSeconds(60)));
        using var ready = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        using var body = JsonDocument.Parse(await ready.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var failure = Assert.Single(body.RootElement.GetProperty("certificates").EnumerateArray());
        Assert.Equal((path, "presented", "CN=issuer", "not_yet_valid"), (failure.GetProperty("path").GetString(), failure.GetProperty("usage").GetString(),
            failure.GetProperty("subject").GetString(), failure.GetProperty("problem").GetString()));
        using var live = await client.GetAsync("/health/live", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        // A request the trusted proxy forwarded learns neither the failure nor that the process runs.
        foreach (var endpoint in new[] { "/health/ready", "/health/live" })
            Assert.Equal((HttpStatusCode.NotFound, ""), await HealthAsync(client, endpoint, ("X-Forwarded-For", "203.0.113.9")));
        Assert.Contains("Certificate not_yet_valid", host.Output);
    }

    [Fact]
    public async Task Health_endpoints_answer_direct_requests_and_are_unknown_paths_to_requests_a_trusted_proxy_forwarded()
    {
        await using var host = HostProcess.Start(["serve", "--profile", "issuer"], Environment());
        using var client = Client(await host.ListeningAsync(TimeSpan.FromSeconds(60)));
        var unknown = await HealthAsync(client, "/health/unknown", ("Host", Workspace), ("X-Forwarded-For", "203.0.113.9"));
        Assert.Equal((HttpStatusCode.NotFound, ""), unknown);
        // Any forwarding header from the proxy's address marks the request as forwarded, also one the platform never reads.
        foreach (var header in new[] { ("X-Forwarded-For", "203.0.113.9"), ("X-Forwarded-Proto", "https"), ("X-Forwarded-Host", Workspace), ("X-Forwarded-Port", "443"),
                     ("x-forwarded-prefix", "/"), ("Forwarded", "for=203.0.113.9;proto=https"), ("X-Real-IP", "203.0.113.9") })
            foreach (var path in new[] { "/health/live", "/health/ready" })
                Assert.Equal(unknown, await HealthAsync(client, path, ("Host", Workspace), header));
        // A probe from the proxy's own address carries no forwarding header.
        Assert.Equal((HttpStatusCode.OK, """{"status":"live"}"""), await HealthAsync(client, "/health/live"));
        Assert.Equal((HttpStatusCode.OK, """{"status":"live"}"""), await HealthAsync(client, "/health/live", ("Host", Workspace), ("Via", "1.1 proxy")));
        AssertReady(await HealthAsync(client, "/health/ready"));
    }

    [Fact]
    public async Task A_forwarded_health_request_is_an_unknown_path_whatever_its_method_and_the_form_of_its_path()
    {
        await using var host = HostProcess.Start(["serve", "--profile", "issuer"], Environment());
        using var client = Client(await host.ListeningAsync(TimeSpan.FromSeconds(60)));
        (string Name, string Value)[] forwarded = [("Host", Workspace), ("X-Forwarded-For", "203.0.113.9")];
        foreach (var method in new[] { HttpMethod.Head, HttpMethod.Options, HttpMethod.Post })
        {
            var unknown = await SendAsync(client, method, "/health/unknown", forwarded);
            Assert.Equal((HttpStatusCode.NotFound, "", ""), unknown);
            foreach (var path in new[] { "/health/live", "/health/ready" })
            {
                Assert.Equal(unknown, await SendAsync(client, method, path, forwarded));
                // A direct request learns the method the endpoint answers.
                Assert.Equal((HttpStatusCode.MethodNotAllowed, "", "GET"), await SendAsync(client, method, path));
            }
        }
        // Routing matches a path in any letter case and with a trailing slash, so a direct request reaches the endpoint.
        foreach (var path in new[] { "/HEALTH/Live", "/health/live/", "/Health/Ready", "/health/ready/" })
        {
            Assert.Equal(HttpStatusCode.OK, (await HealthAsync(client, path)).Status);
            Assert.Equal((HttpStatusCode.NotFound, ""), await HealthAsync(client, path, forwarded));
        }
        // A doubled or encoded slash names no endpoint, forwarded or not.
        var origin = client.BaseAddress!.GetLeftPart(UriPartial.Authority);
        foreach (var path in new[] { "/health//live", "/health/live%2F", "/health%2Flive", origin + "//health/live", "/health//ready", "/health%2Fready" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await HealthAsync(client, path)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await HealthAsync(client, path, forwarded)).Status);
        }
    }

    [Fact]
    public async Task Health_endpoints_answer_forwarding_headers_from_an_address_that_is_not_a_trusted_proxy()
    {
        var environment = Environment();
        environment["CORFEDO_Hosting__TrustedProxies__0"] = "192.0.2.1";
        environment.Remove("CORFEDO_Hosting__TrustedProxies__1");
        await using var host = HostProcess.Start(["serve", "--profile", "issuer"], environment);
        using var client = Client(await host.ListeningAsync(TimeSpan.FromSeconds(60)));
        (string Name, string Value)[] forwarded = [("X-Forwarded-For", "203.0.113.9"), ("X-Forwarded-Proto", "https")];
        Assert.Equal((HttpStatusCode.OK, """{"status":"live"}"""), await HealthAsync(client, "/health/live", forwarded));
        AssertReady(await HealthAsync(client, "/health/ready", forwarded));
    }

    private static async Task<(HttpStatusCode Status, string Body)> HealthAsync(HttpClient client, string path, params (string Name, string Value)[] headers)
    {
        var (status, body, _) = await SendAsync(client, HttpMethod.Get, path, headers);
        return (status, body);
    }

    private static async Task<(HttpStatusCode Status, string Body, string Allow)> SendAsync(HttpClient client, HttpMethod method, string path,
        params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(method, path);
        foreach (var (name, value) in headers) request.Headers.Add(name, value);
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), string.Join(",", response.Content.Headers.Allow));
    }

    private static void AssertReady((HttpStatusCode Status, string Body) ready)
    {
        Assert.Equal(HttpStatusCode.OK, ready.Status);
        using var body = JsonDocument.Parse(ready.Body);
        Assert.Equal(("ready", "issuer"), (body.RootElement.GetProperty("status").GetString(), body.RootElement.GetProperty("profile").GetString()));
        Assert.Equal(["issuer"], body.RootElement.GetProperty("roles").EnumerateArray().Select(role => role.GetString()));
    }

    [Fact]
    public async Task Published_urls_ignore_hostile_host_and_forwarding_headers_and_plain_http_is_rejected()
    {
        await using var host = HostProcess.Start(["serve", "--profile", "issuer"], Environment());
        using var client = Client(await host.ListeningAsync(TimeSpan.FromSeconds(60)));
        using var discovery = await client.SendAsync(Get("/.well-known/openid-configuration", headers:
            [("X-Forwarded-Host", "attacker.test"), ("X-Forwarded-Prefix", "/evil"), ("Forwarded", "host=attacker.test;proto=http")]), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, discovery.StatusCode);
        var text = await discovery.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("attacker", text);
        Assert.DoesNotContain("evil", text);
        using var document = JsonDocument.Parse(text);
        Assert.Equal(Origin, document.RootElement.GetProperty("issuer").GetString());
        Assert.Equal(Origin + "oauth/token", document.RootElement.GetProperty("token_endpoint").GetString());
        Assert.Equal(Origin + "oauth/authorize", document.RootElement.GetProperty("authorization_endpoint").GetString());
        Assert.Equal(Origin + "oauth/jwks", document.RootElement.GetProperty("jwks_uri").GetString());

        using var plain = await client.SendAsync(Get("/.well-known/openid-configuration", proxiedHttps: false), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, plain.StatusCode);
        Assert.Contains("https_required", await plain.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var tokenRequest = new HttpRequestMessage(HttpMethod.Post, "/oauth/token") { Content = new FormUrlEncodedContent([new("grant_type", "client_credentials")]) };
        tokenRequest.Headers.Host = Workspace;
        using var token = await client.SendAsync(tokenRequest, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, token.StatusCode);
        Assert.Contains("https_required", await token.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        foreach (var foreignHost in new[] { "attacker.test", "other.corfedo.test" })
        {
            using var foreign = await client.SendAsync(Get("/.well-known/openid-configuration", host: foreignHost), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        }
    }

    [Fact]
    public async Task Protocol_requests_leave_no_credentials_or_callback_queries_in_logs_even_at_trace_level()
    {
        var environment = Environment();
        environment["CORFEDO_Logging__LogLevel__Default"] = "Trace";
        environment["CORFEDO_Logging__LogLevel__OpenIddict.Server"] = "Trace";
        environment["CORFEDO_Logging__Console__LogLevel__OpenIddict.Server.OpenIddictServerDispatcher"] = "Trace";
        environment["CORFEDO_Logging__Console__LogLevel__Microsoft.AspNetCore.Hosting.Diagnostics"] = "Trace";
        var secrets = new[] { "refresh-SECRET-0c1d2e", "assertion-SECRET-7f8a9b", "code-SECRET-4d5e6f", "state-SECRET-123abc", "verifier-SECRET-aa55bb" };
        await using var host = HostProcess.Start(["serve", "--profile", "issuer"], environment);
        using var client = Client(await host.ListeningAsync(TimeSpan.FromSeconds(60)));
        var token = new HttpRequestMessage(HttpMethod.Post, "/oauth/token") { Content = new FormUrlEncodedContent(
        [
            new("grant_type", "refresh_token"), new("refresh_token", secrets[0]), new("client_id", "ghost"),
            new("client_assertion_type", "urn:ietf:params:oauth:client-assertion-type:jwt-bearer"), new("client_assertion", secrets[1])
        ]) };
        token.Headers.Host = Workspace; token.Headers.Add("X-Forwarded-Proto", "https");
        using var refused = await client.SendAsync(token, TestContext.Current.CancellationToken);
        Assert.True(refused.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized, refused.StatusCode.ToString());
        var exchange = new HttpRequestMessage(HttpMethod.Post, "/oauth/token") { Content = new FormUrlEncodedContent(
        [
            new("grant_type", "authorization_code"), new("code", secrets[2]), new("code_verifier", secrets[4]), new("client_id", "ghost"),
            new("redirect_uri", "http://localhost/callback")
        ]) };
        exchange.Headers.Host = Workspace; exchange.Headers.Add("X-Forwarded-Proto", "https");
        using var exchanged = await client.SendAsync(exchange, TestContext.Current.CancellationToken);
        Assert.True(exchanged.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized, exchanged.StatusCode.ToString());
        using var authorize = await client.SendAsync(Get($"/oauth/authorize?client_id=ghost&response_type=code&state={secrets[3]}&code_challenge=abc&code_challenge_method=S256"), TestContext.Current.CancellationToken);
        Assert.NotEqual(HttpStatusCode.InternalServerError, authorize.StatusCode);
        await Task.Delay(500, TestContext.Current.CancellationToken);
        var output = host.Output;
        foreach (var secret in secrets)
            Assert.True(!output.Contains(secret), string.Join('\n', output.Split('\n').Select((l, i) => (l, i)).Where(x => x.l.Contains(secret)).Select(x => output.Split('\n')[Math.Max(0, x.i - 2)].Trim() + " || " + x.l.Trim()[..Math.Min(300, x.l.Trim().Length)])));
        Assert.DoesNotContain("BEGIN PRIVATE", output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Now listening", output);
    }

    [Fact]
    public async Task Successful_api_key_issuance_keeps_assertions_and_issued_tokens_out_of_specific_provider_trace_logs()
    {
        using var signing = new Corfedo.Testing.Hosting.Identity.OAuth.ApiKeySigningKey();
        using var proof = new Corfedo.Testing.Hosting.Identity.OAuth.DpopKey();
        var tenant = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var system = Guid.NewGuid();
        string clientId;
        // The operator's stores in a process hosting no operations.
        using var operators = ComponentHost.Build<OAuthStores>(new Dictionary<string, string?> { ["ConnectionStrings:Corfedo"] = _database.ConnectionString },
            services => services.AddLogging().AddSingleton(new HostedOwners([])).AddSingleton(new OperationCatalogue([])));
        await using (var scope = operators.Services.CreateAsyncScope())
        {
            // The operator's provisioning runs as a system operation, as the api-key command does.
            ActorOperation.BindNonActor(scope.ServiceProvider, DatabaseAccessKind.System);
            var db = scope.ServiceProvider.GetRequiredService<CorfedoDbContext>();
            db.AddRange(new Actor { ActorId = system, Kind = ActorKind.System }, new Actor { ActorId = actor, Kind = ActorKind.ServiceAccount },
                new Tenant { TenantId = tenant, Name = "API-key tenant", Slug = "api-key-tenant" }, new TenantAccessState { TenantId = tenant },
                new TenantSlug { Slug = "api-key-tenant", TenantId = tenant, CreatedAt = DateTimeOffset.UtcNow },
                new TenantMembership { TenantId = tenant, ActorId = actor },
                new ServiceAccount { ActorId = actor, TenantId = tenant, Name = "Bot", CreatedByActorId = system, CreatedAt = DateTimeOffset.UtcNow },
                new Installation { SingleTenant = false, DefaultTenantId = tenant, SetupCompletedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
            var created = await ApiKeyProvisioning.CreateAsync(db, scope.ServiceProvider.GetRequiredService<OpenIddict.Abstractions.IOpenIddictApplicationManager>(),
                scope.ServiceProvider.GetRequiredService<OpenIddict.Abstractions.IOpenIddictAuthorizationManager>(), new(),
                new() { Mode = HostingMode.MultiTenant, BaseDomain = "corfedo.test", FinderOrigin = new("https://app.corfedo.test/") },
                new AuditLog(TimeProvider.System), AuditSource.Operator(system, "api-key create"), tenant, actor, "Trace logs", [Corfedo.Contracts.Identity.ClientScopes.RepositoriesCodeRead],
                Corfedo.Contracts.Authorization.ResourceKindSelection.All, signing.Public, null, null, DateTimeOffset.UtcNow, TestContext.Current.CancellationToken);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            await transaction.CommitAsync(TestContext.Current.CancellationToken);
            clientId = created.ClientId;
        }
        var environment = Environment();
        environment["CORFEDO_Logging__LogLevel__Default"] = "Trace";
        environment["CORFEDO_Logging__LogLevel__OpenIddict.Server"] = "Trace";
        environment["CORFEDO_Logging__Console__LogLevel__OpenIddict.Server.OpenIddictServerDispatcher"] = "Trace";
        environment["CORFEDO_Logging__Console__LogLevel__Microsoft.AspNetCore.Hosting.Diagnostics"] = "Trace";
        environment["CORFEDO_Identity__OAuth__Assertions__MaximumJtiLength"] = "64";
        await using var host = HostProcess.Start(["serve", "--profile", "issuer"], environment);
        using var client = Client(await host.ListeningAsync(TimeSpan.FromSeconds(60)));
        // Workspace hosts resolve only after the change feed's startup load, which readiness reports.
        var deadline = DateTime.UtcNow.AddSeconds(60);
        HttpResponseMessage ready;
        do { ready = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken); if (ready.IsSuccessStatusCode) break; await Task.Delay(250, TestContext.Current.CancellationToken); } while (DateTime.UtcNow < deadline);
        Assert.True(ready.IsSuccessStatusCode, host.Output);
        var identifier = "jti-SECRET-" + Guid.NewGuid().ToString("N");
        // API keys obtain tokens on their own workspace's host.
        const string keyHost = "api-key-tenant.corfedo.test";
        var tokenEndpoint = new Uri($"https://{keyHost}/oauth/token");
        var assertion = signing.Assertion(clientId, jti: identifier, audience: $"https://{keyHost}/");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/oauth/token") { Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials", ["client_id"] = clientId, ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
            ["client_assertion"] = assertion
        }) };
        request.Headers.Add("DPoP", proof.Proof(endpoint: tokenEndpoint)); request.Headers.Host = keyHost; request.Headers.Add("X-Forwarded-Proto", "https");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken) + host.Output);
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var access = result.RootElement.GetProperty("access_token").GetString()!;
        var oversized = signing.Assertion(clientId, jti: new string('x', 65), audience: $"https://{keyHost}/");
        using var excessive = new HttpRequestMessage(HttpMethod.Post, "/oauth/token") { Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials", ["client_id"] = clientId, ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
            ["client_assertion"] = oversized
        }) };
        excessive.Headers.Add("DPoP", proof.Proof(endpoint: tokenEndpoint)); excessive.Headers.Host = keyHost; excessive.Headers.Add("X-Forwarded-Proto", "https");
        using var rejected = await client.SendAsync(excessive, TestContext.Current.CancellationToken);
        Assert.Contains("invalid_client", await rejected.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        await Task.Delay(200, TestContext.Current.CancellationToken);
        foreach (var secret in new[] { assertion, access, identifier, oversized }) Assert.DoesNotContain(secret, host.Output);
        Assert.DoesNotContain("BEGIN PRIVATE", host.Output);
    }

    [Fact]
    public async Task Persistent_keys_give_every_restart_the_same_public_set()
    {
        async Task<string[]> KeysAsync()
        {
            await using var host = HostProcess.Start(["serve", "--profile", "issuer"], Environment());
            using var client = Client(await host.ListeningAsync(TimeSpan.FromSeconds(60)));
            using var jwks = await client.SendAsync(Get("/oauth/jwks"));
            using var document = JsonDocument.Parse(await jwks.Content.ReadAsStringAsync());
            return document.RootElement.GetProperty("keys").EnumerateArray().Select(x => x.GetProperty("kid").GetString() + ":" + x.GetProperty("n").GetString()).Order().ToArray();
        }
        var first = await KeysAsync();
        Assert.Equal(first, await KeysAsync());
    }

    [Fact]
    public async Task The_issuer_without_web_or_gateway_needs_a_remote_gateway_for_admission()
    {
        var environment = Environment();
        environment.Remove("CORFEDO_Workload__Addresses__gateway");
        await using var host = HostProcess.Start(["serve", "--profile", "issuer"], environment);
        await host.Exited.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        Assert.NotEqual(0, host.ExitCode);
        Assert.Contains("section Workload:Addresses:gateway is required because Corfedo.Host.Roles.GatewayHost is not composed", host.Output);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("public-only")]
    public async Task Missing_or_public_only_issuer_keys_stop_the_host_and_generate_nothing(string defect)
    {
        var path = defect == "missing" ? Path.Combine(_directory, "absent.json")
            : OAuthKeyFiles.Write(_directory, "public.json", OAuthKeyFiles.Set(OAuthKeyFiles.Signing("signing-new", includePrivate: false), OAuthKeyFiles.Encryption("encryption-1")));
        await using var host = HostProcess.Start(["serve", "--profile", "issuer"], Environment(path));
        await host.Exited.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        Assert.NotEqual(0, host.ExitCode);
        Assert.Contains("OAuth", host.Output);
        Assert.False(File.Exists(Path.Combine(_directory, "absent.json")));
    }

    [Theory]
    [InlineData("configure-access")]
    [InlineData("provision-service")]
    public async Task The_retired_credential_commands_no_longer_exist(string command)
    {
        await using var host = HostProcess.Start([command, "--configuration", Path.Combine(_directory, "unused.json")], Environment());
        await host.Exited.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Equal(2, host.ExitCode);
        Assert.Contains("Usage:", host.Output);
        Assert.DoesNotContain(command + " --configuration", host.Output.Replace("Usage:", ""), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("00:00:05")]
    [InlineData("00:02:05")]
    public async Task Gateway_startup_rejects_lifetimes_at_or_below_configured_operation_budgets(string lifetime)
    {
        var environment = Environment().Concat(_internal).ToDictionary();
        Identify(environment, "issuer-gateway");
        environment["CORFEDO_ConnectionStrings__Corfedo"] = await _database.CreateConnectionAsync(GrantSet.Runtime, GrantSet.Authentication, GrantSet.OAuthIssuer);
        environment["CORFEDO_Invocation__MaximumUnaryLifetime"] = lifetime;
        environment["CORFEDO_Kestrel__Endpoints__public__Url"] = "http://127.0.0.1:0";
        var result = await Corfedo.Testing.Processes.TestProcess.RunAsync("dotnet",
            [typeof(Corfedo.Host.Commands.OAuthAdministrationCommand).Assembly.Location, "serve", "--profile", "issuer-gateway"],
            environment, "", TimeSpan.FromSeconds(30));
        Assert.NotEqual(0, result.ExitCode);
        Assert.True(result.Output.Contains("Invocation lifetimes must exceed operation budgets", StringComparison.Ordinal), result.Output);
    }

    [Fact]
    public async Task Issuer_gateway_api_and_mcp_compose_in_one_process_with_shared_ingress_and_one_set_of_schemes()
    {
        var combined = await _database.CreateConnectionAsync(GrantSet.Runtime, GrantSet.Authentication, GrantSet.OAuthIssuer);
        var environment = Environment().Concat(_internal).ToDictionary();
        environment["CORFEDO_ConnectionStrings__Corfedo"] = combined;
        environment["CORFEDO_ConnectionStrings__Authentication"] = combined;
        environment["CORFEDO_Invocation__MaximumUnaryLifetime"] = "00:02:10";
        Identify(environment, "identity-and-resources");
        // The api role's public AI operations are served by the AI API role in the same process.
        await using var host = HostProcess.Start(["serve", "--profile", "identity-and-resources"], environment);
        using var client = Client(await host.ListeningAsync(TimeSpan.FromSeconds(90)));
        var deadline = DateTime.UtcNow.AddSeconds(60);
        HttpResponseMessage ready;
        do { ready = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken); if (ready.IsSuccessStatusCode) break; await Task.Delay(250, TestContext.Current.CancellationToken); } while (DateTime.UtcNow < deadline);
        Assert.True(ready.IsSuccessStatusCode, host.Output);
        using var discovery = await client.SendAsync(Get("/.well-known/openid-configuration"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, discovery.StatusCode);
        using var api = await client.SendAsync(Get("/api/v1/connection", host: Workspace), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, api.StatusCode);
        var apiFailure = JsonSerializer.Deserialize<Corfedo.Channel.Api.ApiFailure>(await api.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), Corfedo.Channel.Api.ApiJson.Options)!;
        Assert.Equal("unauthenticated", apiFailure.Code);
        Assert.Equal("Bearer", api.Headers.WwwAuthenticate.ToString());
        using var mcpRequest = Get("/mcp", host: Workspace);
        mcpRequest.Method = HttpMethod.Post;
        using var mcp = await client.SendAsync(mcpRequest, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, mcp.StatusCode);
        Assert.Equal("Bearer resource_metadata=\"" + Origin + ".well-known/oauth-protected-resource/mcp\", scope=\"corfedo:repositories:code:read corfedo:repositories:dependencies:read corfedo:ai:invoke corfedo:repositories:security:read\"",
            mcp.Headers.WwwAuthenticate.ToString());
        using var discoveryMetadata = await client.SendAsync(Get("/.well-known/oauth-authorization-server", host: Workspace), TestContext.Current.CancellationToken);
        using var issuerMetadata = JsonDocument.Parse(await discoveryMetadata.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(["none", "private_key_jwt"], issuerMetadata.RootElement.GetProperty("token_endpoint_auth_methods_supported").EnumerateArray().Select(x => x.GetString()).Order());
        Assert.DoesNotContain("openid", issuerMetadata.RootElement.GetProperty("scopes_supported").EnumerateArray().Select(x => x.GetString()));
        using var plainApi = await client.SendAsync(Get("/api/v1/connection", proxiedHttps: false, host: Workspace), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, plainApi.StatusCode);
        Assert.Equal("https_required", JsonSerializer.Deserialize<Corfedo.Channel.Api.ApiFailure>(await plainApi.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), Corfedo.Channel.Api.ApiJson.Options)!.Code);
    }

    [Theory]
    [InlineData("api")] [InlineData("mcp")]
    public async Task The_resource_role_with_a_remote_gateway_needs_only_public_keys_and_validation_grants(string role)
    {
        var publicKeys = OAuthKeyFiles.Write(_directory, "verification.json", Corfedo.Identity.OAuth.Keys.OAuthKeys.PublicSet(File.ReadAllText(_keyFile)));
        var validation = await _database.CreateConnectionAsync(GrantSet.OAuthValidation);
        var environment = new Dictionary<string, string>
        {
            ["CORFEDO_ConnectionStrings__Corfedo"] = validation, ["CORFEDO_Workload__Addresses__gateway"] = "https://gateway.test:8443",
            ["CORFEDO_Workload__TrustDomain"] = _workload["CORFEDO_Workload__TrustDomain"],
            ["CORFEDO_Workload__CertificateAuthorities"] = _workload["CORFEDO_Workload__CertificateAuthorities"],
            ["CORFEDO_Identity__OAuth__VerificationKeySetFile"] = publicKeys
        }.Concat(Hosting()).ToDictionary();
        Identify(environment, role);
        if (role is "api" or "mcp") environment["CORFEDO_Workload__Addresses__ai-api"] = "https://ai-api.invalid:8443/";
        await using var host = HostProcess.Start(["serve", "--profile", role], environment);
        using var client = Client(await host.ListeningAsync(TimeSpan.FromSeconds(60)));
        // Readiness follows the first change-feed read, which includes the workspace hosts.
        var deadline = DateTime.UtcNow.AddSeconds(30);
        HttpResponseMessage ready;
        do { ready = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken); if (ready.IsSuccessStatusCode) break; await Task.Delay(250, TestContext.Current.CancellationToken); } while (DateTime.UtcNow < deadline);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        using var discovery = await client.SendAsync(Get("/.well-known/openid-configuration", host: Workspace), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, discovery.StatusCode);
        using var connectionRequest = Get(role == "api" ? "/api/v1/connection" : "/mcp", host: Workspace);
        if (role == "mcp") connectionRequest.Method = HttpMethod.Post;
        using var connection = await client.SendAsync(connectionRequest, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, connection.StatusCode);
        Assert.Contains("Bearer", connection.Headers.WwwAuthenticate.ToString());
        if (role == "api")
        {
            Assert.Equal("unauthenticated", JsonSerializer.Deserialize<Corfedo.Channel.Api.ApiFailure>(await connection.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), Corfedo.Channel.Api.ApiJson.Options)!.Code);
            foreach (var headers in new[] { Array.Empty<(string, string)>(), new[] { ("Authorization", "Bearer invalid-token") } })
            {
                using var metadata = await client.SendAsync(Get("/api/v1/authentication", host: Workspace, headers: headers), TestContext.Current.CancellationToken);
                Assert.Equal(HttpStatusCode.OK, metadata.StatusCode);
                Assert.Equal("no-store", metadata.Headers.CacheControl!.ToString());
                using var json = JsonDocument.Parse(await metadata.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
                Assert.Equal(3, json.RootElement.EnumerateObject().Count());
                Assert.Equal(Origin, json.RootElement.GetProperty("issuer").GetString());
                Assert.Equal(Origin + "api", json.RootElement.GetProperty("resource").GetString());
                Assert.Equal(["ES256"], json.RootElement.GetProperty("dpop").GetProperty("algs").EnumerateArray().Select(x => x.GetString()));
            }
            // A client configured with the previous host discovers the canonical issuer and resource.
            using (var alias = await client.SendAsync(Get("/api/v1/authentication", host: "acme-previous.corfedo.test"), TestContext.Current.CancellationToken))
            {
                using var json = JsonDocument.Parse(await alias.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
                Assert.Equal(Origin, json.RootElement.GetProperty("issuer").GetString());
                Assert.Equal(Origin + "api", json.RootElement.GetProperty("resource").GetString());
            }
            using var query = await client.SendAsync(Get("/api/v1/authentication?x=1", host: Workspace), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, query.StatusCode);
            Assert.Contains("invalid_argument", await query.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            using var foreign = await client.SendAsync(Get("/api/v1/authentication", host: "attacker.test"), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
            using var bodyRequest = Get("/api/v1/authentication", host: Workspace);
            bodyRequest.Content = new StringContent("{}");
            using var body = await client.SendAsync(bodyRequest, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, body.StatusCode);
            // The anonymous discovery document is not served over plain HTTP either; the trusted proxy's forwarded HTTPS above admits it.
            using var plain = await client.SendAsync(Get("/api/v1/authentication", proxiedHttps: false, host: Workspace), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, plain.StatusCode);
            Assert.Equal("no-store", plain.Headers.CacheControl!.ToString());
            Assert.Equal("https_required", JsonSerializer.Deserialize<Corfedo.Channel.Api.ApiFailure>(await plain.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), Corfedo.Channel.Api.ApiJson.Options)!.Code);
        }
        else
        {
            const string metadataPath = "/.well-known/oauth-protected-resource/mcp";
            Assert.Contains(Origin.TrimEnd('/') + metadataPath, connection.Headers.WwwAuthenticate.ToString());
            Assert.Equal("no-store", connection.Headers.CacheControl!.ToString());
            using (var failure = JsonDocument.Parse(await connection.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)))
                Assert.Equal("unauthenticated", failure.RootElement.GetProperty("error").GetString());
            using var metadata = await client.SendAsync(Get(metadataPath, host: Workspace), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, metadata.StatusCode);
            using var json = JsonDocument.Parse(await metadata.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            Assert.Equal(Origin + "mcp", json.RootElement.GetProperty("resource").GetString());
            Assert.Equal([Origin], json.RootElement.GetProperty("authorization_servers").EnumerateArray().Select(x => x.GetString()));
            using var plain = await client.SendAsync(Get(metadataPath, proxiedHttps: false, host: Workspace), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, plain.StatusCode);
            using var foreign = await client.SendAsync(Get(metadataPath, host: "attacker.test"), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        }
        // PEM private key headers; temporary paths may contain "private" (macOS /private/var).
        Assert.DoesNotContain("PRIVATE KEY", host.Output, StringComparison.Ordinal);

        // The same role cannot start with the issuer's private key file in place of the verification set.
        var withPrivate = new Dictionary<string, string>(environment) { ["CORFEDO_Identity__OAuth__VerificationKeySetFile"] = _keyFile };
        await using var rejected = HostProcess.Start(["serve", "--profile", role], withPrivate);
        await rejected.Exited.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        Assert.NotEqual(0, rejected.ExitCode);
    }
}
