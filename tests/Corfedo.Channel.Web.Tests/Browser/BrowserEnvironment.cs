using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Catalog;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Containers;
using Corfedo.Testing.Hosting.EndToEnd;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Microsoft.Playwright;
using Npgsql;

namespace Corfedo.Channel.Web.Tests.Browser;

[CollectionDefinition(Name)]
public sealed class BrowserCollection : ICollectionFixture<BrowserEnvironment> { public const string Name = "Browser"; }

/// <summary>A fixture tenant of the browser checks, identified by a fixed ID.</summary>
public sealed record BrowserTenant(Guid TenantId, string Name, string Slug, string? Alias = null);

/// <summary>What a browser check needs from its installation: the workspace setup created, its origin, the signed-in user and Chromium.</summary>
public interface IBrowserInstallation
{
    /// <summary>The workspace setup created; its ID is known once setup has run.</summary>
    BrowserTenant Workspace { get; }
    /// <summary>The origin of the setup workspace.</summary>
    string Origin { get; }
    (string Username, string Password) Developer { get; }
    /// <summary>Screenshots of nonsensitive views.</summary>
    string Logs { get; }
    /// <summary>A browser context whose relative URLs address the setup workspace.</summary>
    Task<IBrowserContext> NewContextAsync();
}


/// <summary>A user of the fixture realm.</summary>
public sealed record KeycloakUser(string Id, string Username, string Password, string FirstName, string LastName);

/// <summary>
/// The split browser topology of one test run: Keycloak with the developer and a recipient user, two OIDC clients,
/// two web replicas and the issuer behind an nginx front that names the answering replica, the scim role behind the same front, one gateway,
/// a multi-tenant installation set up
/// through <c>/setup</c> with the developer as its administrator, fixture tenants, each on its own host under
/// <see cref="BaseDomain"/>, and Chromium.
/// </summary>
/// <remarks>
/// The issuer and the browser port use loopback ports chosen before any container starts: Keycloak listens on its
/// published port inside its container too, under a name that resolves to it on the platform network and to loopback in
/// the browser, so both see one issuer URL, and the realm import carries the sign-in callbacks of the known workspace origins.
/// Chromium resolves every name under <c>localhost</c> to loopback.
/// </remarks>
public sealed class BrowserEnvironment : IBrowserInstallation, IAsyncLifetime
{
    public const int WebReplicas = 2;
    public const string ConnectionName = "Test OIDC";
    /// <summary>The second workspace's repository, which access administration binds roles on.</summary>
    public const string RepositoryName = "corfedo/browser-access";
    public const string BaseDomain = "corfedo.localhost";
    private const string KeycloakHost = "keycloak." + BaseDomain;
    private static readonly int Port = FreePort();
    // The second and hidden workspaces' connections on the primary client, and the strict workspace's connection on the alternate client.
    private readonly Guid _secondConnection = Guid.NewGuid(), _hiddenConnection = Guid.NewGuid(), _alternateConnection = Guid.NewGuid(),
        _provisioningConnection = Guid.NewGuid();
    private readonly string _clientSecret = Secret();
    private PlatformEnvironment? _platform;
    private IPlaywright? _playwright;

    public PlatformEnvironment Platform => _platform!;
    public IBrowser Browser { get; private set; } = null!;
    /// <summary>The origin of the setup workspace.</summary>
    public string Origin => WorkspaceOrigin(Workspace.Slug);
    public string FinderOrigin { get; } = $"https://app.{BaseDomain}:{Port}";
    public BrowserTenant Workspace { get; private set; } = new(Guid.Empty, "Browser Primary", "browser-primary");
    public (string Username, string Password) Developer { get; } = ("developer", Secret());
    public (string Username, string Password) Recipient { get; } = ("browser-" + Guid.NewGuid().ToString("N")[..12], Secret());
    /// <summary>The Keycloak user IDs, the <c>sub</c> of their sign-ins.</summary>
    public Guid DeveloperSubject { get; } = Guid.NewGuid();
    public Guid RecipientSubject { get; } = Guid.NewGuid();
    public BrowserTenant Second { get; } = new(new("b70e0000-0000-4000-8000-000000000001"), "Browser Second", "browser-second", "browser-second-old");
    /// <summary>Its sign-in policy requires the alternate connection.</summary>
    public BrowserTenant Strict { get; } = new(new("b70e0000-0000-4000-8000-000000000002"), "Browser Strict", "browser-strict");
    /// <summary>The developer is not a member, and its connection's admission conditions do not admit the developer.</summary>
    public BrowserTenant Hidden { get; } = new(new("b70e0000-0000-4000-8000-000000000003"), "Browser Hidden", "browser-hidden");
    /// <summary>The developer administers it through its own connection, which the provisioning check gives a directory.</summary>
    public BrowserTenant Provisioning { get; } = new(new("b70e0000-0000-4000-8000-000000000004"), "Browser Provisioning", "browser-provisioning");
    /// <summary>Screenshots of nonsensitive views.</summary>
    public string Logs { get; } = Path.Combine(PlatformEnvironment.RepositoryRoot, ".local", "logs");

    public static string WorkspaceOrigin(string slug) => $"https://{slug}.{BaseDomain}:{Port}";

    public async ValueTask InitializeAsync()
    {
        _platform = await PlatformEnvironment.StartAsync(new Dictionary<string, string>
        {
            ["CORFEDO_Hosting__Mode"] = "MultiTenant", ["CORFEDO_Hosting__BaseDomain"] = BaseDomain, ["CORFEDO_Hosting__Port"] = Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["CORFEDO_Hosting__FinderOrigin"] = FinderOrigin + "/", ["CORFEDO_Hosting__ReservedSlugs__0"] = "keycloak",
        });
        // Every fixture workspace signs in on its own host; Keycloak redirect URIs take no host wildcards.
        var origins = new[] { Workspace.Slug, Second.Slug, Strict.Slug, Hidden.Slug, Provisioning.Slug }.Select(WorkspaceOrigin).ToArray();
        var issuer = await StartKeycloakAsync(Platform, origins, _clientSecret, ["corfedo-web", "corfedo-web-alternate"],
            [new(DeveloperSubject.ToString(), Developer.Username, Developer.Password, "Local", "Developer"),
                new(RecipientSubject.ToString(), Recipient.Username, Recipient.Password, "Browser", "Recipient")]);
        // Workspaces appear on their hosts when the web replicas start; setup then finds the developer's identity and makes it the
        // setup workspace's administrator.
        await ProvisionTenantsAsync(issuer);
        await Platform.StartRoleAsync("gateway", 1);
        await Platform.StartRoleAsync("ai-api", 1);
        await Platform.StartRoleAsync("web", WebReplicas);
        await Platform.StartRoleAsync("issuer", 1);
        var front = await StartFrontAsync(Platform, Port);
        // SCIM requires HTTPS: the scim role takes the scheme from the front's forwarded headers and trusts only the front.
        await Platform.StartRoleAsync("scim", 1, new Dictionary<string, string> { ["CORFEDO_Hosting__TrustedProxies__0"] = front.IpAddress });
        Workspace = await SetUpAsync(Platform, new(FinderOrigin), Workspace, new(issuer, "corfedo-web", _clientSecret, ConnectionName), Developer);
        (_playwright, Browser) = await LaunchChromiumAsync(Logs);
    }

    /// <summary>Waits for the host's network to settle, then starts Chromium; Playwright installs it when missing.</summary>
    internal static async Task<(IPlaywright Playwright, IBrowser Browser)> LaunchChromiumAsync(string logs)
    {
        await WaitForHostAddressesAsync();
        Directory.CreateDirectory(logs);
        if (Microsoft.Playwright.Program.Main(["install", "chromium"]) != 0) throw new InvalidOperationException("Playwright could not install Chromium.");
        var playwright = await Playwright.CreateAsync();
        Assertions.SetDefaultExpectTimeout(15_000);
        return (playwright, await playwright.Chromium.LaunchAsync());
    }

    public Task<IBrowserContext> NewContextAsync() =>
        Browser.NewContextAsync(new() { BaseURL = Origin, IgnoreHTTPSErrors = true });

    /// <summary>Sets the installation up through the setup Web API on <paramref name="baseOrigin"/> and returns the workspace it created.</summary>
    internal static async Task<BrowserTenant> SetUpAsync(PlatformEnvironment platform, Uri baseOrigin, BrowserTenant workspace, SetupProvider provider,
        (string Username, string Password) administrator)
    {
        using var setup = new InstallationSetup();
        var (tenant, _) = await setup.RunAsync(baseOrigin, platform.SetupSecret, workspace.Name, workspace.Slug, provider,
            new(administrator.Username, administrator.Password));
        return workspace with { TenantId = tenant };
    }

    /// <summary>
    /// Starts Keycloak with the <c>corfedo</c> realm: <paramref name="clients"/> redirect to the sign-in callbacks of every workspace origin.
    /// Returns the issuer.
    /// </summary>
    internal static async Task<string> StartKeycloakAsync(PlatformEnvironment platform, string[] origins, string clientSecret, string[] clients,
        KeycloakUser[] users)
    {
        var port = FreePort();
        var origin = $"https://{KeycloakHost}:{port}";
        await platform.WriteCertificateAsync("keycloak", KeycloakHost);
        // Setup generates its connection's ID, so callbacks match by prefix.
        var redirects = origins.Select(origin => origin + "/oauth/callback/*").ToArray();
        Directory.CreateDirectory(platform.Local("keycloak"));
        await File.WriteAllTextAsync(platform.Local("keycloak/corfedo.json"), JsonSerializer.Serialize(new
        {
            realm = "corfedo", enabled = true, sslRequired = "all", registrationAllowed = false,
            clients = clients.Select(client => new
            {
                clientId = client, enabled = true, publicClient = false, protocol = "openid-connect", secret = clientSecret,
                standardFlowEnabled = true, directAccessGrantsEnabled = false, serviceAccountsEnabled = false,
                redirectUris = redirects, webOrigins = origins,
                attributes = new Dictionary<string, string> { ["pkce.code.challenge.method"] = "S256", ["post.logout.redirect.uris"] = string.Join("##", origins.Select(x => x + "/")) },
            }),
            users = users.Select(user => new
            {
                id = user.Id, username = user.Username, enabled = true, emailVerified = true, email = user.Username + "@example.test", firstName = user.FirstName,
                lastName = user.LastName, credentials = new[] { new { type = "password", temporary = false, value = user.Password } },
            }),
        }));
        ContainerWorkspace.ShareReadOnly(platform.Local("keycloak"));
        await platform.Containers.StartAsync("keycloak", ContainerWorkspace.Container(TestImages.Keycloak, 1024L << 20)
            .WithNetwork(platform.Network).WithNetworkAliases(KeycloakHost).WithPortBinding(port, port).WithPortBinding(9000, true)
            .WithBindMount(platform.Local("certs/keycloak.crt"), "/certs/keycloak.crt", AccessMode.ReadOnly)
            .WithBindMount(platform.Local("certs/keycloak.key"), "/certs/keycloak.key", AccessMode.ReadOnly)
            .WithBindMount(platform.Local("keycloak"), "/opt/keycloak/data/import", AccessMode.ReadOnly)
            .WithEnvironment(new Dictionary<string, string>
            {
                ["JAVA_OPTS_KC_HEAP"] = "-Xms64m -Xmx384m", ["KC_DB"] = "dev-file", ["KC_HOSTNAME"] = origin,
                ["KC_HTTPS_PORT"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["KC_HTTPS_CERTIFICATE_FILE"] = "/certs/keycloak.crt", ["KC_HTTPS_CERTIFICATE_KEY_FILE"] = "/certs/keycloak.key",
                ["KC_HEALTH_ENABLED"] = "true", ["KC_HTTP_MANAGEMENT_SCHEME"] = "http",
            })
            .WithCommand("start", "--import-realm")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(request => request.ForPort(9000).ForPath("/health/ready"))));
        return origin + "/realms/corfedo";
    }

    /// <summary>
    /// Adds the developer's identity and the fixture tenants with their connections: the developer is a member of the second and strict
    /// tenants, the second and hidden tenants sign in through the primary client, the strict tenant only through the alternate client.
    /// </summary>
    private async Task ProvisionTenantsAsync(string issuer)
    {
        await using (var connection = new NpgsqlConnection(Platform.MigratorConnection))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                BEGIN;
                INSERT INTO identity.actors ("ActorId", "Kind", "State", "SecurityRevision") VALUES (@developer, 0, 0, 1);
                INSERT INTO identity.external_identities ("Issuer", "SubjectMapping", "Subject", "ActorId", "DisplayName", "Email", "VerifiedAt")
                VALUES (@issuer, 0, @subject, @developer, 'Local Developer', @email, now());
                INSERT INTO identity.tenants ("TenantId", "Name", "Slug", "State", "BaseRepositoryRole") VALUES
                  (@second, @second_name, @second_alias, 0, 0), (@strict, @strict_name, @strict_slug, 0, 0), (@hidden, @hidden_name, @hidden_slug, 0, 0),
                  (@provisioning, @provisioning_name, @provisioning_slug, 0, 0);
                -- Renaming keeps the previous slug as an alias.
                UPDATE identity.tenants SET "Slug" = @second_slug WHERE "TenantId" = @second;
                INSERT INTO identity.tenant_slugs ("Slug", "TenantId", "CreatedAt")
                SELECT "Slug", "TenantId", now() FROM identity.tenants WHERE "TenantId" IN (@second, @strict, @hidden, @provisioning)
                UNION ALL SELECT @second_alias, @second, now();
                INSERT INTO identity.tenant_access ("TenantId", "Revision") VALUES (@second, 1), (@strict, 1), (@hidden, 1), (@provisioning, 1);
                INSERT INTO identity.memberships ("TenantId", "ActorId", "Role", "State", "PersonalApiKeys")
                SELECT tenant, @developer, 1, 0, 0 FROM unnest(ARRAY[@second, @strict, @provisioning]) AS tenant;
                COMMIT;
                """;
            foreach (var (name, value) in new (string, object)[]
            {
                ("issuer", issuer), ("subject", DeveloperSubject.ToString()), ("developer", DeveloperSubject), ("email", Developer.Username + "@example.test"),
                ("second", Second.TenantId), ("second_name", Second.Name), ("second_slug", Second.Slug), ("second_alias", Second.Alias!),
                ("strict", Strict.TenantId), ("strict_name", Strict.Name), ("strict_slug", Strict.Slug),
                ("hidden", Hidden.TenantId), ("hidden_name", Hidden.Name), ("hidden_slug", Hidden.Slug),
                ("provisioning", Provisioning.TenantId), ("provisioning_name", Provisioning.Name), ("provisioning_slug", Provisioning.Slug),
            }) command.Parameters.AddWithValue(name, value);
            await command.ExecuteNonQueryAsync();
        }
        // Client secrets are encrypted for their tenant with the deployment's key directory.
        using var encryption = SecretKeyDirectory.Load(Platform.Local("keys"));
        await using var db = new CorfedoDbContext(ProductDatabaseOptions.Create(Platform.MigratorConnection), new() { Kind = DatabaseAccessKind.System });
        var secrets = new SecretStorage(db, encryption);
        SignInConnectionSeed.Add(db, secrets, Second.TenantId, _secondConnection, issuer, "corfedo-web", _clientSecret, preferred: true, name: ConnectionName);
        SignInConnectionSeed.Add(db, secrets, Hidden.TenantId, _hiddenConnection, issuer, "corfedo-web", _clientSecret, preferred: true, name: ConnectionName);
        SignInConnectionSeed.Add(db, secrets, Provisioning.TenantId, _provisioningConnection, issuer, "corfedo-web", _clientSecret, preferred: true,
            name: ConnectionName);
        // No fixture user carries the claim the hidden workspace's connection admits by, so signing in there does not admit the developer.
        db.SignInConnectionRevisions.Local.Single(x => x.ConnectionId == _hiddenConnection).AdmissionConditions =
            [new() { Claim = "groups", Kind = SignInConditionKind.Contains, Value = "browser-hidden" }];
        SignInConnectionSeed.Add(db, secrets, Strict.TenantId, _alternateConnection, issuer, "corfedo-web-alternate", _clientSecret, preferred: true,
            name: "Test OIDC (alternate)");
        db.Add(CatalogTestData.NewRepository(Second.TenantId, "browser-access"));
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// The nginx front terminates TLS on the browser origin and distributes requests round-robin across every web replica, except the
    /// sign-in callbacks, which go to the issuer, and SCIM requests, which go to the scim role. X-Corfedo-Test-Upstream names the replica that
    /// answered, so a check can prove one session works across replicas.
    /// </summary>
    internal static async Task<IContainer> StartFrontAsync(PlatformEnvironment platform, int port)
    {
        await File.WriteAllTextAsync(platform.Local("nginx.conf"), """
            worker_processes 2;
            pid /tmp/nginx.pid;
            error_log /dev/stderr warn;
            events { worker_connections 1024; }
            http {
                access_log off;
                resolver 127.0.0.11 valid=5s ipv6=off;
                upstream browser {
                    zone browser 64k;
                    server web:8081 resolve;
                }
                upstream issuer {
                    zone issuer 64k;
                    server issuer:8081 resolve;
                }
                upstream scim {
                    zone scim 64k;
                    server scim:8080 resolve;
                }
                proxy_ssl_trusted_certificate /certs/ca.crt;
                proxy_ssl_verify on;
                proxy_ssl_server_name on;
                proxy_set_header Host $http_host;
                proxy_http_version 1.1;
                proxy_set_header Connection "";
                proxy_connect_timeout 5s;
                proxy_read_timeout 30s;
                proxy_send_timeout 30s;
                client_max_body_size 16k;
                server {
                    listen 8081 ssl;
                    http2 on;
                    ssl_certificate /certs/web.crt;
                    ssl_certificate_key /certs/web.key;
                    ssl_protocols TLSv1.2 TLSv1.3;
                    add_header X-Corfedo-Test-Upstream $upstream_addr always;
                    location / {
                        proxy_pass https://browser;
                        proxy_ssl_name web;
                        proxy_buffering off;
                    }
                    # The issuer serves its paths and metadata at the workspace origin and completes every sign-in there.
                    location ~ ^/(oauth/|\.well-known/(oauth-authorization-server|openid-configuration)$) {
                        proxy_pass https://issuer;
                        proxy_ssl_name issuer;
                    }
                    # The scim role serves SCIM on its public HTTP listener and takes the scheme and client from the front. Headers set here
                    # replace the inherited ones, so Host and Connection are set again.
                    location /scim/ {
                        proxy_pass http://scim;
                        proxy_set_header Host $http_host;
                        proxy_set_header Connection "";
                        proxy_set_header X-Forwarded-Proto https;
                        proxy_set_header X-Forwarded-For $remote_addr;
                    }
                }
            }
            """);
        ContainerWorkspace.ShareReadOnly(platform.Local("nginx.conf"));
        return await platform.Containers.StartAsync("front", ContainerWorkspace.Container(TestImages.Nginx, 64L << 20, user: "101:101")
            .WithNetwork(platform.Network).WithPortBinding(port, 8081)
            .WithBindMount(platform.Local("nginx.conf"), "/etc/nginx/nginx.conf", AccessMode.ReadOnly)
            .WithBindMount(platform.Local("certs/web.crt"), "/certs/web.crt", AccessMode.ReadOnly)
            .WithBindMount(platform.Local("certs/web.key"), "/certs/web.key", AccessMode.ReadOnly)
            .WithBindMount(platform.Local("certs/ca.crt"), "/certs/ca.crt", AccessMode.ReadOnly)
            .WithCreateParameterModifier(parameters =>
            {
                parameters.HostConfig!.ReadonlyRootfs = true;
                parameters.HostConfig.CapDrop = ["ALL"];
                parameters.HostConfig.Tmpfs = new Dictionary<string, string> { ["/tmp"] = "", ["/var/cache/nginx"] = "uid=101,gid=101,mode=0700,size=16m" };
            })
            .WithEntrypoint("nginx", "-g", "daemon off;")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(8081)));
    }

    /// <summary>
    /// Waits until no IPv6 address of an up host interface is in duplicate address detection. On a Linux Docker host each
    /// container's host-side veth gets a link-local address that becomes usable a second or two after the container starts;
    /// Chromium treats that new address as a network change and aborts its in-flight requests with
    /// <c>net::ERR_NETWORK_CHANGED</c>. Hosts without <c>/proc/net/if_inet6</c> run Docker in a VM and see no such change.
    /// </summary>
    private static async Task WaitForHostAddressesAsync()
    {
        const string addresses = "/proc/net/if_inet6";
        const int tentative = 0x40, dadFailed = 0x08;
        if (!File.Exists(addresses)) return;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            // Columns: address, interface index, prefix length, scope, flags (hex), interface name.
            var pending = (await File.ReadAllLinesAsync(addresses)).Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Where(columns => (Convert.ToInt32(columns[4], 16) & (tentative | dadFailed)) == tentative)
                .Select(columns => columns[5]).Distinct()
                .Where(name => File.Exists($"/sys/class/net/{name}/operstate") && File.ReadAllText($"/sys/class/net/{name}/operstate").Trim() == "up")
                .ToArray();
            if (pending.Length == 0) return;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("IPv6 duplicate address detection did not finish on " + string.Join(", ", pending) + ".");
            await Task.Delay(100);
        }
    }

    internal static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    internal static string Secret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (Browser is not null) await Browser.DisposeAsync();
            _playwright?.Dispose();
        }
        finally { if (_platform is not null) await _platform.DisposeAsync(); }
    }
}
