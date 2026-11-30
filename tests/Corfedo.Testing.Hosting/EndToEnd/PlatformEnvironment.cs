using System.Buffers.Text;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Containers;
using Corfedo.Testing.Processes;
using Corfedo.Testing.Transport;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Corfedo.Testing.Hosting.EndToEnd;

/// <summary>
/// A platform installation in containers, owned by one test: the platform image built from this checkout, PostgreSQL with
/// the migrated schema and runtime grants, a test certificate authority with one workload certificate per single-role profile, and roles
/// started on demand with any number of replicas. Containers reach each other by role name on a private network.
/// </summary>
public sealed class PlatformEnvironment : IAsyncDisposable
{
    /// <summary>Roles the environment can start, each serving its single-role profile with that profile's workload certificate.</summary>
    private static readonly string[] Roles = ["web", "issuer", "gateway", "ai-api", "control", "scim"];
    private static readonly SemaphoreSlim BuildLock = new(1, 1);
    private static string? _builtImage;
    private readonly TestCertificates _certificates = new(freshAuthority: true);
    private readonly Dictionary<string, X509Certificate2> _workloads = [];
    private readonly string _migratorPassword = Secret(), _runtimePassword = Secret(), _authenticationPassword = Secret();
    private PostgreSqlContainer? _postgres;
    private int _replica;

    public ContainerWorkspace Containers { get; }
    public INetwork Network { get; }
    public string Image { get; }
    public X509Certificate2 Root => _certificates.Root;
    /// <summary>Host path of the PEM test root that every role and container trusts.</summary>
    public string RootPath => Path.Combine(Containers.Workspace, "certs", "ca.crt");
    /// <summary>The migrator credential, reachable from the test host.</summary>
    public string MigratorConnection { get; private set; } = "";
    /// <summary>The setup secret every web replica reads from <c>Access:Setup:SecretFile</c>.</summary>
    public string SetupSecret { get; } = Secret();

    /// <summary>The <c>Hosting</c> settings of every role.</summary>
    public IReadOnlyDictionary<string, string> Hosting { get; }

    private PlatformEnvironment(string image, IReadOnlyDictionary<string, string> hosting)
    {
        Image = image; Hosting = hosting;
        Containers = new(Path.Combine(RepositoryRoot, ".local", "platform-tests"));
        Network = new NetworkBuilder().WithName(Path.GetFileName(Containers.Workspace)).Build();
    }

    /// <summary>Starts the environment; without <paramref name="hosting"/> settings it serves a single-tenant installation on https://localhost/.</summary>
    public static async Task<PlatformEnvironment> StartAsync(IReadOnlyDictionary<string, string>? hosting = null)
    {
        var environment = new PlatformEnvironment(await BuildImageAsync(),
            hosting ?? new Dictionary<string, string> { ["CORFEDO_Hosting__Mode"] = "SingleTenant", ["CORFEDO_Hosting__PublicOrigin"] = "https://localhost/" });
        try
        {
            await environment.Network.CreateAsync();
            await environment.WriteCertificatesAsync();
            await File.WriteAllTextAsync(environment.Local("setup-secret"), environment.SetupSecret);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(environment.Local("setup-secret"), (UnixFileMode)420);
            await environment.StartDatabaseAsync();
            return environment;
        }
        catch { await environment.DisposeAsync(); throw; }
    }

    /// <summary>The workload identity of <paramref name="role"/>'s profile.</summary>
    public WorkloadIdentity Workload(string role) => new(_workloads[role], [], TestCertificates.TrustDomain, role);
    public string Local(string relative) => Path.Combine(Containers.Workspace, relative);

    /// <summary>Starts replicas of one role and waits until each reports ready.</summary>
    public async Task<IReadOnlyList<IContainer>> StartRoleAsync(string role, int replicas, IReadOnlyDictionary<string, string>? settings = null)
    {
        var started = new List<IContainer>();
        for (var index = 0; index < replicas; index++)
        {
            var builder = Platform(1024L << 20, Runtime()).WithNetworkAliases(role)
                .WithBindMount(Local("certs/ca.crt"), "/certs/ca.crt", AccessMode.ReadOnly)
                .WithBindMount(Local($"certs/{role}.crt"), "/certs/workload.crt", AccessMode.ReadOnly)
                .WithBindMount(Local($"certs/{role}.key"), "/certs/workload.key", AccessMode.ReadOnly)
                .WithBindMount(Local("keys"), "/secrets/keys", AccessMode.ReadOnly)
                .WithEnvironment(RoleSettings(role)).WithEnvironment(settings ?? new Dictionary<string, string>())
                .WithCommand("serve", "--profile", role)
                .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("bash", "/app/healthcheck.sh"));
            builder = role switch
            {
                "web" => File.Exists(Local(BundledClientSecret))
                    ? WebBuilder(builder).WithBindMount(Local(BundledClientSecret), "/secrets/" + BundledClientSecret, AccessMode.ReadOnly)
                    : WebBuilder(builder),
                "issuer" => builder.WithPortBinding(8081, true).WithBindMount(Local("oauth-keys.json"), "/secrets/oauth-keys.json", AccessMode.ReadOnly),
                "gateway" or "ai-api" => builder.WithPortBinding(8443, true),
                // The SCIM endpoint answers on the public HTTP listener behind a front that terminates TLS.
                "scim" => builder,
                "control" => builder.WithPortBinding(8444, true)
                    .WithBindMount(Containers.Workspace + "/artifacts", "/artifacts"),
                _ => throw new ArgumentException("Unknown platform role: " + role, nameof(role)),
            };
            started.Add(await Containers.StartAsync($"{role}-{++_replica}", builder));
        }
        return started;
    }

    /// <summary>A file of the workspace that, when present, Web mounts at <c>/secrets/bundled-client-secret</c> for <c>Access:Setup:BundledProvider</c>.</summary>
    public const string BundledClientSecret = "bundled-client-secret";

    private ContainerBuilder WebBuilder(ContainerBuilder builder) =>
        builder.WithPortBinding(8081, true).WithBindMount(Local("setup-secret"), "/secrets/setup-secret", AccessMode.ReadOnly);

    /// <summary>Runs a host command of the platform image to completion with the migrator credential and the secret keys.</summary>
    public async Task<string> RunHostCommandAsync(string label, IReadOnlyDictionary<string, string> environment, params string[] command)
    {
        var container = await Containers.StartAsync(label + "-" + ++_replica, Platform(512L << 20, environment)
            .WithBindMount(Containers.Workspace, "/workspace", AccessMode.ReadOnly).WithCommand(command));
        var exit = await container.GetExitCodeAsync();
        // Host commands print credentials on stdout; only the exit code and stderr reach failure messages.
        var (stdout, stderr) = await container.GetLogsAsync(timestampsEnabled: false);
        if (exit != 0) throw new InvalidOperationException($"Platform {command[0]} failed (exit {exit}): {stderr}");
        return stdout.Trim();
    }

    /// <summary>An indexer certificate for <paramref name="nodeId"/> from the environment's CA, with its key.</summary>
    public X509Certificate2 IssueIndexer(string nodeId) => _certificates.IssueEngine("indexer", nodeId, issuer: _certificates.Root);

    /// <summary>Issues a recovery URL for the workspace with the deployment command.</summary>
    public Task<string> IssueRecoveryAsync(string slug) => RunHostCommandAsync("recovery", new Dictionary<string, string>(Hosting)
        { ["CORFEDO_ConnectionStrings__Migration"] = NetworkConnection("corfedo_migrator", _migratorPassword) }, "recovery", "issue", "--workspace", slug);

    private ContainerBuilder Platform(long memoryBytes, IReadOnlyDictionary<string, string> environment) =>
        ContainerWorkspace.Container(Image, memoryBytes).WithNetwork(Network).WithEnvironment(environment);

    private Dictionary<string, string> Runtime() => new(Hosting)
    {
        ["CORFEDO_Invocation__MaximumUnaryLifetime"] = "00:02:10",
        ["CORFEDO_ConnectionStrings__Corfedo"] = NetworkConnection("corfedo_runtime", _runtimePassword),
        ["SSL_CERT_FILE"] = "/certs/ca.crt",
        // Test issuers run on the container network.
        ["CORFEDO_Identity__IssuerEgress__Mode"] = "AllowPrivateNetwork",
    };

    // Roles with remote destinations or an internal listener read the workload credentials.
    private static readonly Dictionary<string, string> WorkloadSettings = new()
    {
        ["CORFEDO_Workload__TrustDomain"] = TestCertificates.TrustDomain, ["CORFEDO_Workload__CertificateAuthorities"] = "/certs/ca.crt",
        ["CORFEDO_Workload__Certificate"] = "/certs/workload.crt", ["CORFEDO_Workload__Key"] = "/certs/workload.key"
    };

    private Dictionary<string, string> RoleSettings(string role)
    {
        var settings = Settings(role);
        if (role != "control") foreach (var (key, value) in WorkloadSettings) settings[key] = value;
        return settings;
    }

    private Dictionary<string, string> Settings(string role)
    {
        var authentication = NetworkConnection("corfedo_authentication", _authenticationPassword);
        return role switch
        {
            "web" => new()
            {
                ["CORFEDO_Workload__Addresses__gateway"] = "https://gateway:8443", ["CORFEDO_Workload__Addresses__ai-api"] = "https://ai-api:8443",
                ["CORFEDO_ConnectionStrings__Authentication"] = authentication, ["CORFEDO_Secrets__KeyDirectory"] = "/secrets/keys",
                ["CORFEDO_Browser__Https__Port"] = "8081", ["CORFEDO_Browser__Https__Certificate"] = "/certs/workload.crt", ["CORFEDO_Browser__Https__Key"] = "/certs/workload.key",
                ["CORFEDO_Access__Setup__SecretFile"] = "/secrets/setup-secret",
            },
            // The issuer completes the sign-ins Web starts; ingress routes the sign-in callbacks to it.
            "issuer" => new()
            {
                ["CORFEDO_Workload__Addresses__gateway"] = "https://gateway:8443",
                ["CORFEDO_ConnectionStrings__Authentication"] = authentication, ["CORFEDO_Secrets__KeyDirectory"] = "/secrets/keys",
                ["CORFEDO_Browser__Https__Port"] = "8081", ["CORFEDO_Browser__Https__Certificate"] = "/certs/workload.crt", ["CORFEDO_Browser__Https__Key"] = "/certs/workload.key",
                ["CORFEDO_Identity__OAuth__KeySetFile"] = "/secrets/oauth-keys.json",
            },
            "gateway" => new()
            {
                ["CORFEDO_Kestrel__Endpoints__internal__Url"] = "https://+:8443", ["CORFEDO_ConnectionStrings__Authentication"] = authentication,
                ["CORFEDO_Secrets__KeyDirectory"] = "/secrets/keys",
            },
            "scim" => new()
            {
                ["CORFEDO_ConnectionStrings__Authentication"] = authentication, ["CORFEDO_Secrets__KeyDirectory"] = "/secrets/keys",
            },
            "ai-api" => new()
            {
                ["CORFEDO_Kestrel__Endpoints__internal__Url"] = "https://+:8443", ["CORFEDO_Secrets__KeyDirectory"] = "/secrets/keys",
            },
            "control" => new()
            {
                ["CORFEDO_ConnectionStrings__Authentication"] = authentication, ["CORFEDO_Secrets__KeyDirectory"] = "/secrets/keys",
                ["CORFEDO_Kestrel__Endpoints__engine__Url"] = "https://+:8444",
                ["CORFEDO_Storage__Disk__Root"] = "/artifacts",
            },
            _ => throw new ArgumentException("Unknown platform role: " + role, nameof(role)),
        };
    }

    private string NetworkConnection(string user, string password) =>
        $"Host=postgres;GSS Encryption Mode=Disable;Database=corfedo;Username={user};Password={password};Timeout=5;Command Timeout=60";

    private async Task WriteCertificatesAsync()
    {
        var directory = Local("certs"); Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "ca.crt"), Root.ExportCertificatePem());
        foreach (var role in Roles) _workloads[role] = await WriteCertificateAsync(_certificates.IssueProfile(role, dnsNames: role), role);
        await File.WriteAllTextAsync(Local("oauth-keys.json"), IssuerKeys());
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Local("oauth-keys.json"), (UnixFileMode)420);
        var keys = Local("keys"); Directory.CreateDirectory(keys);
        await File.WriteAllBytesAsync(Path.Combine(keys, "test-v1.key"), RandomNumberGenerator.GetBytes(32));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(keys, "test-v1.key"), (UnixFileMode)420);
        await File.WriteAllTextAsync(Path.Combine(keys, "active-key"), "test-v1\n");
    }

    /// <summary>The issuer's JWK Set: a P-256 signing key and a 256-bit symmetric encryption key.</summary>
    private static string IssuerKeys()
    {
        using var signing = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var key = signing.ExportParameters(true);
        return JsonSerializer.Serialize(new
        {
            keys = new object[]
            {
                new { kty = "EC", crv = "P-256", use = "sig", alg = "ES256", kid = "test-signing-1", x = Base64Url.EncodeToString(key.Q.X),
                    y = Base64Url.EncodeToString(key.Q.Y), d = Base64Url.EncodeToString(key.D) },
                new { kty = "oct", use = "enc", kid = "test-encryption-1", k = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32)) }
            }
        });
    }

    /// <summary>Issues a server and client certificate under the test root and writes it to certs/NAME.crt and certs/NAME.key.</summary>
    public Task<X509Certificate2> WriteCertificateAsync(string name, params string[] dnsNames) =>
        WriteCertificateAsync(_certificates.IssueWorkload(name, dnsNames), name);

    private async Task<X509Certificate2> WriteCertificateAsync(X509Certificate2 certificate, string name)
    {
        TestCertificates.WritePem(certificate, Local($"certs/{name}.crt"), Local($"certs/{name}.key"));
        // Container users differ from the test user; the workspace is private to the test.
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Local($"certs/{name}.key"), (UnixFileMode)420);
        return certificate;
    }

    private async Task StartDatabaseAsync()
    {
        _postgres = new PostgreSqlBuilder(TestImages.Postgres).WithNetwork(Network).WithNetworkAliases("postgres")
            .WithUsername("corfedo_migrator").WithPassword(_migratorPassword).WithDatabase("corfedo").Build();
        await _postgres.StartAsync();
        MigratorConnection = new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString()) { Timeout = 5, CommandTimeout = 60 }.ConnectionString;
        await using (var connection = new NpgsqlConnection(MigratorConnection))
        {
            await connection.OpenAsync();
            await using var roles = connection.CreateCommand();
            // The generated hex credentials contain no quotes.
            roles.CommandText = $"""
                CREATE ROLE corfedo_runtime LOGIN PASSWORD '{_runtimePassword}';
                CREATE ROLE corfedo_authentication LOGIN PASSWORD '{_authenticationPassword}';
                REVOKE CREATE ON DATABASE corfedo FROM corfedo_runtime, corfedo_authentication;
                """;
            await roles.ExecuteNonQueryAsync();
        }
        await RunHostCommandAsync("migrate", new Dictionary<string, string>
        {
            ["CORFEDO_ConnectionStrings__Migration"] = NetworkConnection("corfedo_migrator", _migratorPassword),
            ["CORFEDO_Database__Grants__Runtime"] = "corfedo_runtime", ["CORFEDO_Database__Grants__Authentication"] = "corfedo_authentication",
            ["CORFEDO_Database__Grants__OAuthIssuer"] = "corfedo_runtime,corfedo_authentication"
        }, "migrate");
    }

    /// <summary>
    /// Builds the platform image from this checkout once per test process. The Dockerfile uses build contexts, which the
    /// Testcontainers image builder cannot pass, so the Docker CLI builds it.
    /// </summary>
    private static async Task<string> BuildImageAsync()
    {
        await BuildLock.WaitAsync();
        try
        {
            if (_builtImage is not null) return _builtImage;
            const string tag = "corfedo-platform:test";
            List<string> arguments = ["build", "--platform", "linux/" + (RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "amd64"),
                "--build-arg", "DOTNET_GCHeapHardLimit=0x100000000"];
            // The NuGet configuration that `dotnet` restores with here (RestoreConfigFile) also restores the image.
            if (Environment.GetEnvironmentVariable("RestoreConfigFile") is { Length: > 0 } configuration)
            {
                if (Path.GetFileName(configuration) != "NuGet.Config")
                    throw new InvalidOperationException($"RestoreConfigFile must name a file called NuGet.Config to build the platform image: {configuration}");
                arguments.AddRange(["--build-context", "nuget-config=" + Path.GetDirectoryName(Path.GetFullPath(configuration))]);
            }
            var result = await TestProcess.RunAsync("docker", [.. arguments, "-t", tag, RepositoryRoot], new Dictionary<string, string>(), "", TimeSpan.FromMinutes(20));
            if (result.ExitCode != 0) throw new InvalidOperationException($"Platform image build failed (exit {result.ExitCode}): {result.StandardError[^Math.Min(4000, result.StandardError.Length)..]}");
            return _builtImage = tag;
        }
        finally { BuildLock.Release(); }
    }

    public static string RepositoryRoot { get; } = FindRepositoryRoot();
    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Corfedo.slnx"))) return directory.FullName;
        throw new InvalidOperationException("The test assembly is not inside a Corfedo platform checkout.");
    }

    private static string Secret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));

    public async ValueTask DisposeAsync()
    {
        try { await Containers.DisposeAsync(); }
        finally
        {
            try
            {
                if (_postgres is not null) await _postgres.DisposeAsync();
                await Network.DisposeAsync();
            }
            finally
            {
                foreach (var certificate in _workloads.Values) certificate.Dispose();
                _certificates.Dispose();
            }
        }
    }
}
