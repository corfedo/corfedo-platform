using System.Text.Json;
using Corfedo.Contracts.Execution;
using Corfedo.Identity.OAuth.Keys;
using Microsoft.IdentityModel.Tokens;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Host.Tests.Transport;

/// <summary>Issuer and resource executables delegate to the test process's real mTLS Gateway.</summary>
internal sealed class DpopDeployment : IAsyncDisposable
{
    public OAuthWorld World { get; private set; } = null!;
    public HttpClient Issuer { get; private set; } = null!;
    public HttpClient Api { get; private set; } = null!;
    public HttpClient Mcp { get; private set; } = null!;
    private AccessTransport _gateway = null!;
    private readonly List<HostProcess> _processes = [];
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "corfedo-dpop-" + Guid.NewGuid().ToString("N"));

    public static async Task<DpopDeployment> StartAsync()
    {
        var deployment = new DpopDeployment();
        try
        {
            deployment.World = await OAuthWorld.CreateAsync();
            deployment._gateway = await AccessTransport.StartAsync(deployment.World.Identity, TestOperations.Register);
            var secrets = Path.Combine(deployment._directory, "secrets");
            Directory.CreateDirectory(secrets);
            // The processes read the workspace sign-in secrets with the fixture's key, as the in-process issuer does.
            File.WriteAllBytes(Path.Combine(secrets, Corfedo.Testing.Identity.IdentityFixture.SecretKeyId + ".key"), deployment.World.Identity.SecretKey);
            File.WriteAllText(Path.Combine(secrets, "active-key"), Corfedo.Testing.Identity.IdentityFixture.SecretKeyId + "\n");
            var signing = JsonWebKeyConverter.ConvertFromRSASecurityKey(deployment.World.SigningKey);
            signing.Use = "sig";
            var encryption = JsonWebKeyConverter.ConvertFromSymmetricSecurityKey(deployment.World.EncryptionKey);
            encryption.Use = "enc";
            var json = JsonSerializer.Serialize(new { keys = new[] { signing, encryption } });
            var keyFile = Path.Combine(deployment._directory, "issuer.json");
            var publicFile = Path.Combine(deployment._directory, "verification.json");
            File.WriteAllText(keyFile, json);
            File.WriteAllText(publicFile, OAuthKeys.PublicSet(json));
            var issuer = Environment();
            issuer["CORFEDO_ConnectionStrings__Corfedo"] = deployment.World.IssuerConnection;
            issuer["CORFEDO_ConnectionStrings__Authentication"] = deployment.World.IssuerConnection;
            issuer["CORFEDO_Secrets__KeyDirectory"] = secrets;
            issuer["CORFEDO_Identity__OAuth__KeySetFile"] = keyFile;
            deployment.Issuer = await deployment.StartAsync("issuer", deployment.Delegating("issuer", InvocationChannel.Issuer, issuer));
            deployment.Api = await deployment.ResourceAsync("api", InvocationChannel.Api, publicFile);
            deployment.Mcp = await deployment.ResourceAsync("mcp", InvocationChannel.Mcp, publicFile);
            return deployment;
        }
        catch { await deployment.DisposeAsync(); throw; }
    }

    // Every role serves the fixture's workspace hosts behind a trusted proxy on loopback.
    private static Dictionary<string, string> Environment() => new()
    {
        ["CORFEDO_Hosting__Mode"] = "MultiTenant", ["CORFEDO_Hosting__BaseDomain"] = OAuthWorld.BaseDomain,
        ["CORFEDO_Hosting__FinderOrigin"] = OAuthWorld.Hosting.FinderOrigin!.AbsoluteUri,
        ["CORFEDO_Hosting__TrustedProxies__0"] = "127.0.0.1", ["CORFEDO_Hosting__TrustedProxies__1"] = "::1"
    };

    private async Task<HttpClient> ResourceAsync(string role, InvocationChannel channel, string publicFile)
    {
        var environment = Delegating(role, channel, Environment());
        environment["CORFEDO_ConnectionStrings__Corfedo"] = World.ValidationConnection;
        environment["CORFEDO_Identity__OAuth__VerificationKeySetFile"] = publicFile;
        // Api also starts runs for integration ingress, so it requires an AI API address; these tests never call it.
        if (role is "api" or "mcp") environment["CORFEDO_Workload__Addresses__ai-api"] = "https://ai-api.invalid:8443/";
        return await StartAsync(role, environment);
    }

    // The role's Gateway client: the remote Gateway and the workload certificate of the role's profile, whose role asserts its channel.
    private Dictionary<string, string> Delegating(string role, InvocationChannel channel, Dictionary<string, string> environment)
    {
        var workload = Path.Combine(_directory, role);
        _gateway.WriteWorkloadFiles(workload, channel);
        environment["CORFEDO_Workload__Addresses__gateway"] = _gateway.Address.AbsoluteUri;
        environment["CORFEDO_Workload__TrustDomain"] = Corfedo.Testing.Transport.TestCertificates.TrustDomain;
        environment["CORFEDO_Workload__Certificate"] = Path.Combine(workload, "workload.crt");
        environment["CORFEDO_Workload__Key"] = Path.Combine(workload, "workload.key");
        environment["CORFEDO_Workload__CertificateAuthorities"] = Path.Combine(workload, "root.crt");
        return environment;
    }

    private async Task<HttpClient> StartAsync(string role, Dictionary<string, string> environment)
    {
        var process = HostProcess.Start(["serve", "--profile", role], environment);
        _processes.Add(process);
        var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
        { BaseAddress = await process.ListeningAsync(TimeSpan.FromSeconds(60)), Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.Host = OAuthWorld.IssuerUri.Host;
        client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        return client;
    }

    public async Task<string> InteractiveTokenAsync(string client, Uri resource, DpopKey? proof)
    {
        var clientId = await World.RegisterClientAsync(client, requireDpop: proof is not null);
        var browserIssuer = await World.StartIssuerAsync();
        using var browser = browserIssuer.Client();
        await browserIssuer.SignInAsync(browser);
        var start = await OAuthClient.BeginAsync(browser, clientId, resource.AbsoluteUri);
        using var response = await OAuthClient.SubmitAsync(browser, start);
        var code = OAuthClient.Code(response) ?? throw new InvalidOperationException("Consent did not issue a code.");
        var result = await OAuthClient.ExchangeAsync(Issuer, code, start.Verifier, clientId, proofKey: proof);
        if (!result.Succeeded) throw new InvalidOperationException("Exchange failed: " + result.Error);
        return result.AccessToken!;
    }

    public async ValueTask DisposeAsync()
    {
        Issuer?.Dispose(); Api?.Dispose(); Mcp?.Dispose();
        foreach (var process in _processes.AsEnumerable().Reverse()) await process.DisposeAsync();
        if (_gateway is not null) await _gateway.DisposeAsync();
        if (World is not null) await World.DisposeAsync();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
