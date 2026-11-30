using System.Security.Cryptography.X509Certificates;
using Corfedo.Contracts.Execution;
using Corfedo.Host.Roles;
using Corfedo.Host.Transport;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Transport;
using Corfedo.Troupe.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Host.Tests.Transport;

/// <summary>
/// Two processes composed with the production transport: a receiver within the <c>gateway</c> profile that serves this assembly's test
/// operations on its internal listener, and a caller within the <c>web</c> profile whose keyed Web gateway reaches it through the process's
/// channel generations. Both read the workload files of one <see cref="ProfileFiles"/>, so tests renew identities and rotate the CA by rewriting
/// those files and polling each process's credentials. The database is configured and never contacted.
/// </summary>
public sealed class WorkloadWorld : IAsyncDisposable
{
    private const string Database = "Host=localhost;Database=corfedo";

    private WorkloadWorld(ProfileFiles files) => Files = files;

    public ProfileFiles Files { get; }
    public ProbeState State { get; } = new();
    public WebApplication Receiver { get; private set; } = null!;
    public IHost Caller { get; private set; } = null!;
    public IGateway Gateway => Caller.Services.GetRequiredKeyedService<IGateway>(PlatformRole.Web);
    public WorkloadCredentials ReceiverCredentials => Receiver.Services.GetRequiredService<WorkloadCredentials>();
    public WorkloadCredentials CallerCredentials => Caller.Services.GetRequiredService<WorkloadCredentials>();
    public Uri Address { get; private set; } = null!;
    public InvocationAuthority Authority { get; } = Authorities.For(InvocationChannel.Browser);

    /// <summary>
    /// Starts the receiver with <paramref name="receiver"/> settings and, unless <paramref name="caller"/> is null, the caller with those
    /// settings; <paramref name="scheme"/> is the scheme of the internal listener and of the caller's address.
    /// </summary>
    public static async Task<WorkloadWorld> StartAsync(IReadOnlyDictionary<string, string?>? receiver = null,
        IReadOnlyDictionary<string, string?>? caller = null, string scheme = "https", bool startCaller = true)
    {
        var world = new WorkloadWorld(new ProfileFiles());
        try
        {
            // Servers in one process that serve the same certificate share TLS session tickets on Linux, so a caller could resume a
            // session of another world's receiver without presenting its client certificate. Each receiver serves its own.
            world.Renew("gateway").Dispose();
            await world.StartReceiverAsync(receiver, scheme);
            if (startCaller) await world.StartCallerAsync(caller, scheme);
            return world;
        }
        catch { await world.DisposeAsync(); throw; }
    }

    private async Task StartReceiverAsync(IReadOnlyDictionary<string, string?>? settings, string scheme)
    {
        var values = new Dictionary<string, string?>(settings ?? new Dictionary<string, string?>())
        {
            ["Kestrel:Endpoints:internal:Url"] = $"{scheme}://127.0.0.1:0"
        };
        Receiver = ProfileHost.BuildWebSlice("gateway", root => root.Requires<InternalListener>(),
            ProfileHost.Configuration(Files, OAuthWorld.Hosting, Database, null, values), (builder, _) => Operations(builder, State));
        await Receiver.StartAsync(TestContext.Current.CancellationToken);
        Address = Receiver.ListenerAddress(scheme);
    }

    /// <summary>Starts the caller; it fails when the caller's composition or startup checks fail.</summary>
    public async Task StartCallerAsync(IReadOnlyDictionary<string, string?>? settings = null, string scheme = "https")
    {
        var values = new Dictionary<string, string?>(Files.CallerIdentity(PlatformRole.Web))
        {
            [WorkloadSettingKeys.Address(PlatformRole.Gateway)] = new UriBuilder(scheme, "localhost", Address.Port).Uri.ToString(),
            [WorkloadSettingKeys.Address(PlatformRole.AiApi)] = "https://ai-api.invalid:8443"
        };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>()) values[key] = value;
        Caller = ProfileHost.BuildSlice("web", root => root.Requires<OperationCatalogueComponent>().Requires<WebCalls>(),
            ProfileHost.Configuration(Files, OAuthWorld.Hosting, Database, null, values), (builder, _) => Operations(builder, null));
        await Caller.StartAsync(TestContext.Current.CancellationToken);
    }

    // The test operations of this assembly in the composed catalogue, with their handlers and the handlers' services where the process hosts
    // the Gateway, whose production handlers the slice leaves out.
    private static void Operations(IHostApplicationBuilder builder, ProbeState? state)
    {
        TestOperationCatalogue.Add(builder, typeof(EchoRequest).Assembly, Corfedo.Generated.Operations.AddCatalogue,
            state is null ? (_, _) => { } : Corfedo.Generated.Operations.AddHandlers);
        if (state is null) return;
        builder.TestServices("probes", services => services.AddSingleton(state).AddScoped<ScopeProbe>());
        builder.ReplaceForTest<Corfedo.Runtime.Execution.HostedOwners>("probes", ServiceDescriptor.Singleton(new Corfedo.Runtime.Execution.HostedOwners([PlatformRole.Gateway])));
    }

    /// <summary>
    /// Writes a new workload certificate of <paramref name="profile"/>, issued by <paramref name="issuer"/> or the files' CA, or through
    /// <paramref name="intermediate"/>, which the certificate file then carries after it.
    /// </summary>
    public X509Certificate2 Renew(string profile, TestCertificates? issuer = null, DateTimeOffset? notAfter = null, X509Certificate2? intermediate = null)
    {
        using var shared = issuer is null ? new TestCertificates() : null;
        var certificate = (issuer ?? shared!).IssueProfile(profile, notAfter: notAfter, issuer: intermediate);
        TestCertificates.WritePem(certificate, Identity(profile, "crt"), Identity(profile, "key"), intermediate is null ? [] : [intermediate]);
        return certificate;
    }

    /// <summary>Writes the CA bundle both processes read.</summary>
    public void Trust(params X509Certificate2[] authorities) => File.WriteAllText(Path.Combine(Files.Directory, "root.crt"),
        string.Concat(authorities.Select(authority => authority.ExportCertificatePem() + "\n")));

    /// <summary>The files' test CA.</summary>
    public X509Certificate2 Root => X509Certificate2.CreateFromPem(Files.RootCertificate);

    private string Identity(string profile, string extension) => Path.Combine(Files.Directory, $"workload-{profile}.{extension}");

    public async ValueTask DisposeAsync()
    {
        if (Caller is not null) { await Caller.StopAsync(); Caller.Dispose(); }
        if (Receiver is not null) await Receiver.DisposeAsync();
        Files.Dispose();
    }
}
