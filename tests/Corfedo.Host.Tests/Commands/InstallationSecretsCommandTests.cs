using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Corfedo.Contracts.Execution;
using Corfedo.Host.Commands;
using Corfedo.Identity.OAuth.Keys;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Processes;
using Corfedo.Testing.Transport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace Corfedo.Host.Tests.Commands;

/// <summary>
/// <c>installation-secrets generate</c>: the directory mode through the real Host executable, and the Kubernetes mode against a local
/// API server that answers Secret creation like the Kubernetes API.
/// </summary>
[Trait("Category", "Integration")]
public sealed class InstallationSecretsCommandTests : IDisposable
{
    private const string Token = "service-account-token-for-the-test";
    private const string Namespace = "corfedo-test";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "corfedo-installation-secrets-" + Guid.NewGuid().ToString("N"));

    public InstallationSecretsCommandTests() => Directory.CreateDirectory(_directory);

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }

    private string Output => Path.Combine(_directory, "generated");

    private static Task<TestProcessResult> HostAsync(params string[] arguments) =>
        TestProcess.RunAsync("dotnet", [typeof(InstallationSecretsCommand).Assembly.Location, .. arguments], new Dictionary<string, string>(), "",
            TimeSpan.FromMinutes(1));

    private Task<TestProcessResult> GenerateAsync() => HostAsync("installation-secrets", "generate", "--output", Output);

    private static IConfiguration Configuration(string name, string path) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [name] = path }).Build();

    private Dictionary<string, byte[]> Files() => Directory.EnumerateFiles(Output, "*", SearchOption.AllDirectories)
        .ToDictionary(x => Path.GetRelativePath(Output, x).Replace('\\', '/'), File.ReadAllBytes);

    [Fact]
    public async Task Directory_mode_creates_every_group_in_the_layout_the_platform_reads()
    {
        var result = await GenerateAsync();
        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Equal(["keys: created.", "oauth: created.", "setup-secret: created."], result.StandardOutput.Trim().Split('\n').Select(x => x.Trim()));

        var files = Files();
        Assert.Equal(["keys/active-key", "keys/install-1.key", "oauth/keys.json", "oauth/verification.json", "setup-secret"], files.Keys.Order());
        if (!OperatingSystem.IsWindows())
        {
            foreach (var file in files.Keys) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(Output, file)));
            foreach (var directory in new[] { "", "keys", "oauth" })
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.Combine(Output, directory)));
        }

        using (SecretKeyDirectory.Load(Path.Combine(Output, "keys"))) { }
        Assert.Equal(32, files["keys/install-1.key"].Length);
        Assert.Equal("install-1\n", Encoding.UTF8.GetString(files["keys/active-key"]));
        var issuer = OAuthKeys.LoadIssuer(Configuration("Identity:OAuth:KeySetFile", Path.Combine(Output, "oauth/keys.json")));
        Assert.Equal(["signing-1"], issuer.SigningKeys.Select(x => x.KeyId));
        Assert.Equal(["encryption-1"], issuer.EncryptionKeys.Select(x => x.KeyId));
        var validation = OAuthKeys.LoadValidation(Configuration("Identity:OAuth:VerificationKeySetFile", Path.Combine(Output, "oauth/verification.json")));
        Assert.Equal(["signing-1"], validation.VerificationKeys.Select(x => x.KeyId));
        var setup = Encoding.UTF8.GetString(files["setup-secret"]);
        Assert.Matches("^[0-9a-f]{48}\n$", setup);

        // The private scalar, the symmetric key, the setup secret and the product key stay in their files.
        using var document = JsonDocument.Parse(files["oauth/keys.json"]);
        var keys = document.RootElement.GetProperty("keys").EnumerateArray().ToArray();
        var verification = Encoding.UTF8.GetString(files["oauth/verification.json"]);
        foreach (var secret in new[] { keys[0].GetProperty("d").GetString()!, keys[1].GetProperty("k").GetString()! })
        {
            Assert.DoesNotContain(secret, result.Output);
            Assert.DoesNotContain(secret, verification);
        }
        Assert.Contains(keys[0].GetProperty("x").GetString()!, verification);
        Assert.DoesNotContain(setup.Trim(), result.Output);
        Assert.DoesNotContain(Convert.ToHexStringLower(files["keys/install-1.key"]), result.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Directory_mode_keeps_every_existing_group_unchanged()
    {
        Directory.CreateDirectory(Output);
        await File.WriteAllTextAsync(Path.Combine(Output, "setup-secret"), "operator-chosen-setup-secret-of-enough-length\n", TestContext.Current.CancellationToken);
        var first = await GenerateAsync();
        Assert.True(first.ExitCode == 0, first.Output);
        Assert.Contains("setup-secret: kept.", first.StandardOutput);
        Assert.Equal("operator-chosen-setup-secret-of-enough-length\n", await File.ReadAllTextAsync(Path.Combine(Output, "setup-secret"), TestContext.Current.CancellationToken));
        var files = Files();

        var second = await GenerateAsync();
        Assert.True(second.ExitCode == 0, second.Output);
        Assert.Equal(["keys: kept.", "oauth: kept.", "setup-secret: kept."], second.StandardOutput.Trim().Split('\n').Select(x => x.Trim()));
        var after = Files();
        Assert.Equal(files.Keys.Order(), after.Keys.Order());
        foreach (var (name, content) in files) Assert.Equal(content, after[name]);
    }

    [Fact]
    public async Task Directory_mode_derives_a_missing_verification_set_from_the_existing_key_set()
    {
        var first = await GenerateAsync();
        Assert.True(first.ExitCode == 0, first.Output);
        var keySet = await File.ReadAllBytesAsync(Path.Combine(Output, "oauth/keys.json"), TestContext.Current.CancellationToken);
        File.Delete(Path.Combine(Output, "oauth/verification.json"));

        var second = await GenerateAsync();
        Assert.True(second.ExitCode == 0, second.Output);
        Assert.Contains("oauth: kept, verification.json derived.", second.StandardOutput);
        Assert.Equal(keySet, await File.ReadAllBytesAsync(Path.Combine(Output, "oauth/keys.json"), TestContext.Current.CancellationToken));
        Assert.Equal(OAuthKeys.PublicSet(Encoding.UTF8.GetString(keySet)) + "\n",
            await File.ReadAllTextAsync(Path.Combine(Output, "oauth/verification.json"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Generate_without_a_mode_prints_the_usage_and_writes_nothing()
    {
        var result = await HostAsync("installation-secrets", "generate");
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("installation-secrets generate --output DIR", result.StandardError);
        Assert.Empty(Directory.GetFileSystemEntries(_directory));
    }

    [Fact]
    public async Task Kubernetes_mode_creates_each_missing_secret_with_the_bearer_token_labels_and_platform_layout()
    {
        await using var api = await FakeKubernetes.StartAsync();
        await RunKubernetesAsync(api, new
        {
            KeysSecret = "corfedo-keys", OAuthSecret = "corfedo-oauth", SetupSecret = "corfedo-setup",
            Labels = new Dictionary<string, string> { ["app.kubernetes.io/instance"] = "corfedo", ["app.kubernetes.io/name"] = "corfedo" }
        });

        Assert.Equal(["corfedo-keys", "corfedo-oauth", "corfedo-setup"], api.Requests.Select(x => x.Body.GetProperty("metadata").GetProperty("name").GetString()));
        foreach (var request in api.Requests)
        {
            Assert.Equal(("POST", $"/api/v1/namespaces/{Namespace}/secrets", $"Bearer {Token}"), (request.Method, request.Path, request.Authorization));
            Assert.Equal(("v1", "Secret", "Opaque"), (request.Body.GetProperty("apiVersion").GetString(), request.Body.GetProperty("kind").GetString(),
                request.Body.GetProperty("type").GetString()));
            Assert.Equal("""{"app.kubernetes.io/instance":"corfedo","app.kubernetes.io/name":"corfedo"}""",
                request.Body.GetProperty("metadata").GetProperty("labels").GetRawText());
        }

        var keys = api.Data("corfedo-keys");
        Assert.Equal(["active-key", "install-1.key"], keys.Keys.Order());
        Assert.Equal(32, keys["install-1.key"].Length);
        Assert.Equal("install-1\n", Encoding.UTF8.GetString(keys["active-key"]));
        var oauth = api.Data("corfedo-oauth");
        Assert.Equal(["keys.json", "verification.json"], oauth.Keys.Order());
        Assert.Equal(OAuthKeys.PublicSet(Encoding.UTF8.GetString(oauth["keys.json"])) + "\n", Encoding.UTF8.GetString(oauth["verification.json"]));
        var setup = api.Data("corfedo-setup");
        Assert.Equal(["setup-secret"], setup.Keys);
        Assert.Matches("^[0-9a-f]{48}\n$", Encoding.UTF8.GetString(setup["setup-secret"]));

        // Mounted as files, the Secrets are what the platform loads.
        var mounted = Path.Combine(_directory, "mounted");
        foreach (var (secret, data) in new[] { ("keys", keys), ("oauth", oauth) })
        {
            Directory.CreateDirectory(Path.Combine(mounted, secret));
            foreach (var (name, content) in data) await File.WriteAllBytesAsync(Path.Combine(mounted, secret, name), content, TestContext.Current.CancellationToken);
        }
        using (SecretKeyDirectory.Load(Path.Combine(mounted, "keys"))) { }
        OAuthKeys.LoadIssuer(Configuration("Identity:OAuth:KeySetFile", Path.Combine(mounted, "oauth/keys.json")));
        OAuthKeys.LoadValidation(Configuration("Identity:OAuth:VerificationKeySetFile", Path.Combine(mounted, "oauth/verification.json")));
    }

    [Fact]
    public async Task Kubernetes_mode_treats_a_conflict_as_an_existing_secret_and_never_reads_or_changes_one()
    {
        await using var api = await FakeKubernetes.StartAsync(["corfedo-oauth"]);
        var configuration = new { KeysSecret = "corfedo-keys", OAuthSecret = "corfedo-oauth", SetupSecret = "corfedo-setup" };
        await RunKubernetesAsync(api, configuration);
        Assert.Equal(["corfedo-keys", "corfedo-setup"], api.Created.Keys.Order());
        var created = api.Created.ToDictionary(x => x.Key, x => x.Value.GetRawText());

        // A repeated run finds all three and changes none.
        await RunKubernetesAsync(api, configuration);
        Assert.Equal(6, api.Requests.Count);
        Assert.All(api.Requests, request => Assert.Equal("POST", request.Method));
        Assert.Equal(created, api.Created.ToDictionary(x => x.Key, x => x.Value.GetRawText()));
    }

    [Fact]
    public async Task Kubernetes_mode_creates_only_the_secrets_the_configuration_names()
    {
        await using var api = await FakeKubernetes.StartAsync();
        await RunKubernetesAsync(api, new { SetupSecret = "corfedo-setup" });
        var request = Assert.Single(api.Requests);
        Assert.Equal("corfedo-setup", request.Body.GetProperty("metadata").GetProperty("name").GetString());
        Assert.Equal(["setup-secret"], api.Data("corfedo-setup").Keys);
    }

    [Theory]
    [InlineData(403, FailureCode.PermissionDenied, "the service account may not create Secrets in this namespace")]
    [InlineData(422, FailureCode.InvalidArgument, "the API or an admission webhook rejected the Secret")]
    [InlineData(302, FailureCode.Unavailable, "the API answered with a redirect, which the command does not follow")]
    public async Task Kubernetes_mode_reports_a_refused_create_by_status_without_the_response_or_following_a_redirect(int status, FailureCode code,
        string explanation)
    {
        await using var api = await FakeKubernetes.StartAsync();
        api.Rejection = status;
        var failure = await Assert.ThrowsAsync<OperationFailure>(() => RunKubernetesAsync(api, new { SetupSecret = "corfedo-setup" }));
        Assert.Equal(code, failure.Code);
        Assert.Equal($"The Kubernetes API did not create Secret corfedo-setup in namespace {Namespace}: {status}, {explanation}.", failure.Message);
        // The fake's answer echoes the submitted value, as an admission webhook may.
        var submitted = Assert.Single(api.Requests).Body.GetProperty("data").GetProperty("setup-secret").GetString()!;
        Assert.DoesNotContain(submitted, failure.Message);
        Assert.DoesNotContain(Encoding.UTF8.GetString(Convert.FromBase64String(submitted)).Trim(), failure.Message);
        Assert.DoesNotContain("echo", failure.Message);
    }

    // The cluster CA is the only trusted root, and the certificate must name the API host: the test certificate names localhost only.
    [Theory]
    [InlineData(true, "localhost")]
    [InlineData(false, "127.0.0.1")]
    public async Task Kubernetes_mode_refuses_an_api_server_certificate_of_another_authority_or_for_another_name(bool otherAuthority, string host)
    {
        await using var api = await FakeKubernetes.StartAsync(otherAuthority: otherAuthority);
        await Assert.ThrowsAsync<HttpRequestException>(() => RunKubernetesAsync(api, new { SetupSecret = "corfedo-setup" }, host));
        Assert.Empty(api.Requests);
    }

    private async Task RunKubernetesAsync(FakeKubernetes api, object configuration, string host = "localhost")
    {
        var serviceAccount = Path.Combine(_directory, "serviceaccount");
        Directory.CreateDirectory(serviceAccount);
        await File.WriteAllTextAsync(Path.Combine(serviceAccount, "token"), Token + "\n", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(serviceAccount, "namespace"), Namespace, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(serviceAccount, "ca.crt"), api.Root, TestContext.Current.CancellationToken);
        var file = Path.Combine(_directory, "kubernetes-secrets.json");
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(configuration), TestContext.Current.CancellationToken);
        await InstallationSecretsCommand.CreateKubernetesSecretsAsync(file, serviceAccount, host, api.Port.ToString(), TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A local HTTPS server that answers Secret creation like the Kubernetes API: 201 for a new name, 409 for one that exists, and
    /// <see cref="Rejection"/>, when set, for every request, with a message that echoes the submitted data and, for a 3xx, a redirect.
    /// </summary>
    private sealed class FakeKubernetes : IAsyncDisposable
    {
        private readonly TestCertificates _certificates = new();
        private WebApplication _app = null!;
        public ConcurrentQueue<(string Method, string Path, string Authorization, JsonElement Body)> Requests { get; } = new();
        public ConcurrentDictionary<string, JsonElement> Created { get; } = new();
        private readonly ConcurrentDictionary<string, bool> _existing = new();
        public int? Rejection { get; set; }
        public int Port { get; private set; }
        public string Root => _certificates.Root.ExportCertificatePem() + "\n";

        public static async Task<FakeKubernetes> StartAsync(string[]? existing = null, bool otherAuthority = false)
        {
            var api = new FakeKubernetes();
            foreach (var name in existing ?? []) api._existing[name] = true;
            // Kestrel on macOS needs a certificate whose key is persisted, as one loaded from PKCS#12 is.
            using var other = otherAuthority ? new TestCertificates(freshAuthority: true) : null;
            var certificate = X509CertificateLoader.LoadPkcs12((other ?? api._certificates).Server.Export(X509ContentType.Pkcs12), null);
            var builder = WebApplication.CreateEmptyBuilder(new());
            builder.WebHost.UseKestrelCore().ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
            api._app = builder.Build();
            api._app.Run(api.HandleAsync);
            await api._app.StartAsync(TestContext.Current.CancellationToken);
            api.Port = api._app.ListenerAddress(Uri.UriSchemeHttps).Port;
            return api;
        }

        public Dictionary<string, byte[]> Data(string name) =>
            Created[name].GetProperty("data").EnumerateObject().ToDictionary(x => x.Name, x => Convert.FromBase64String(x.Value.GetString()!));

        private async Task HandleAsync(HttpContext context)
        {
            using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            var body = document.RootElement.Clone();
            Requests.Enqueue((context.Request.Method, context.Request.Path.Value!, context.Request.Headers.Authorization.ToString(), body));
            var name = body.GetProperty("metadata").GetProperty("name").GetString()!;
            context.Response.ContentType = "application/json";
            if (Rejection is { } status)
            {
                context.Response.StatusCode = status;
                if (status is >= 300 and < 400) context.Response.Headers.Location = "/api/v1/namespaces/elsewhere/secrets";
                var echo = $"echo of {body.GetProperty("data").GetRawText()} and {string.Join(' ', body.GetProperty("data").EnumerateObject()
                    .Select(x => Encoding.UTF8.GetString(Convert.FromBase64String(x.Value.GetString()!))))}";
                await context.Response.WriteAsync(JsonSerializer.Serialize(new { kind = "Status", status = "Failure", message = echo, code = status }));
                return;
            }
            if (context.Request.Method != "POST" || !_existing.TryAdd(name, true))
            {
                context.Response.StatusCode = context.Request.Method == "POST" ? StatusCodes.Status409Conflict : StatusCodes.Status405MethodNotAllowed;
                await context.Response.WriteAsync($$"""{"kind":"Status","status":"Failure","message":"secrets \"{{name}}\" already exists","reason":"AlreadyExists","code":409}""");
                return;
            }
            Created[name] = body;
            context.Response.StatusCode = StatusCodes.Status201Created;
            await context.Response.WriteAsync(body.GetRawText());
        }

        public async ValueTask DisposeAsync()
        {
            await _app.DisposeAsync();
            _certificates.Dispose();
        }
    }
}
