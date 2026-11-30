using Corfedo.Testing.Hosting.EndToEnd;
using Microsoft.Playwright;

namespace Corfedo.Channel.Web.Tests.Browser;

// Runs alone: another installation starting containers changes the host's network interfaces, which aborts Chromium's in-flight requests.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SingleTenantBrowserCollection : ICollectionFixture<SingleTenantBrowserEnvironment> { public const string Name = "Single-tenant browser"; }

/// <summary>
/// A single-tenant installation for browser checks, set up through <c>/setup</c> on <see cref="Origin"/> with the developer as its
/// administrator: Keycloak with the developer, one web replica and the issuer behind the nginx front, which serves the workspace and every route, one
/// gateway and one AI API, and Chromium.
/// </summary>
public sealed class SingleTenantBrowserEnvironment : IBrowserInstallation, IAsyncLifetime
{
    private static readonly int Port = BrowserEnvironment.FreePort();
    private readonly Guid _developerId = Guid.NewGuid();
    private readonly string _clientSecret = BrowserEnvironment.Secret();
    private PlatformEnvironment? _platform;
    private IPlaywright? _playwright;

    public PlatformEnvironment Platform => _platform!;
    public IBrowser Browser { get; private set; } = null!;
    public string Origin { get; } = $"https://{BrowserEnvironment.BaseDomain}:{Port}";
    public BrowserTenant Workspace { get; private set; } = new(Guid.Empty, "Browser Single", "browser-single");
    public (string Username, string Password) Developer { get; } = ("developer", BrowserEnvironment.Secret());
    public string Logs { get; } = Path.Combine(PlatformEnvironment.RepositoryRoot, ".local", "logs");

    public async ValueTask InitializeAsync()
    {
        _platform = await PlatformEnvironment.StartAsync(new Dictionary<string, string> { ["CORFEDO_Hosting__Mode"] = "SingleTenant", ["CORFEDO_Hosting__PublicOrigin"] = Origin + "/" });
        var issuer = await BrowserEnvironment.StartKeycloakAsync(Platform, [Origin], _clientSecret, ["corfedo-web"],
            [new(_developerId.ToString(), Developer.Username, Developer.Password, "Local", "Developer")]);
        await Platform.StartRoleAsync("gateway", 1);
        await Platform.StartRoleAsync("ai-api", 1);
        await Platform.StartRoleAsync("web", 1);
        await Platform.StartRoleAsync("issuer", 1);
        await BrowserEnvironment.StartFrontAsync(Platform, Port);
        Workspace = await BrowserEnvironment.SetUpAsync(Platform, new(Origin), Workspace,
            new(issuer, "corfedo-web", _clientSecret, BrowserEnvironment.ConnectionName), Developer);
        (_playwright, Browser) = await BrowserEnvironment.LaunchChromiumAsync(Logs);
    }

    public Task<IBrowserContext> NewContextAsync() => Browser.NewContextAsync(new() { BaseURL = Origin, IgnoreHTTPSErrors = true });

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
