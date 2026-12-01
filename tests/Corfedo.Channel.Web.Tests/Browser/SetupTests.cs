using System.Text.RegularExpressions;
using Corfedo.Testing.Containers;
using Corfedo.Testing.Hosting.EndToEnd;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Corfedo.Channel.Web.Tests.Browser;

// Runs alone: another installation starting containers changes the host's network interfaces, which aborts Chromium's in-flight requests.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SetupBrowserCollection : ICollectionFixture<SetupBrowserEnvironment> { public const string Name = "Setup browser"; }

/// <summary>
/// A multi-tenant installation that is not set up: Keycloak with the developer, configured as the installation's bundled account service,
/// one web replica and the issuer behind the nginx front, one gateway and Chromium. <see cref="Workspace"/> names the workspace the test sets up; its ID is
/// unknown to the environment.
/// </summary>
public sealed class SetupBrowserEnvironment : IBrowserInstallation, IAsyncLifetime
{
    private static readonly int Port = BrowserEnvironment.FreePort();
    private readonly Guid _developerId = Guid.NewGuid();
    private PlatformEnvironment? _platform;
    private IPlaywright? _playwright;

    public PlatformEnvironment Platform => _platform!;
    public IBrowser Browser { get; private set; } = null!;
    public BrowserTenant Workspace { get; } = new(Guid.Empty, "Setup Browser", "setup-browser");
    public string Origin => WorkspaceOrigin(Workspace.Slug);
    public string FinderOrigin { get; } = $"https://app.{BrowserEnvironment.BaseDomain}:{Port}";
    public string Issuer { get; private set; } = "";
    public string ClientSecret { get; } = BrowserEnvironment.Secret();
    public (string Username, string Password) Developer { get; } = ("developer", BrowserEnvironment.Secret());
    public string Logs { get; } = Path.Combine(PlatformEnvironment.RepositoryRoot, ".local", "logs");

    public static string WorkspaceOrigin(string slug) => $"https://{slug}.{BrowserEnvironment.BaseDomain}:{Port}";

    public async ValueTask InitializeAsync()
    {
        _platform = await PlatformEnvironment.StartAsync(new Dictionary<string, string>
        {
            ["CORFEDO_Hosting__Mode"] = "MultiTenant", ["CORFEDO_Hosting__BaseDomain"] = BrowserEnvironment.BaseDomain,
            ["CORFEDO_Hosting__Port"] = Port.ToString(System.Globalization.CultureInfo.InvariantCulture), ["CORFEDO_Hosting__FinderOrigin"] = FinderOrigin + "/",
            ["CORFEDO_Hosting__ReservedSlugs__0"] = "keycloak",
        });
        Issuer = await BrowserEnvironment.StartKeycloakAsync(Platform, [Origin], ClientSecret, ["corfedo-web"],
            [new(_developerId.ToString(), Developer.Username, Developer.Password, "Local", "Developer")]);
        await Platform.StartRoleAsync("gateway", 1);
        await Platform.StartRoleAsync("ai-api", 1);
        await File.WriteAllTextAsync(Platform.Local(PlatformEnvironment.BundledClientSecret), ClientSecret);
        ContainerWorkspace.ShareReadOnly(Platform.Local(PlatformEnvironment.BundledClientSecret));
        await Platform.StartRoleAsync("web", 1, new Dictionary<string, string>
        {
            ["CORFEDO_Access__Setup__BundledProvider__Issuer"] = Issuer, ["CORFEDO_Access__Setup__BundledProvider__ClientId"] = "corfedo-web",
            ["CORFEDO_Access__Setup__BundledProvider__ClientSecretFile"] = "/secrets/" + PlatformEnvironment.BundledClientSecret,
        });
        await Platform.StartRoleAsync("issuer", 1);
        await BrowserEnvironment.StartFrontAsync(Platform, Port);
        (_playwright, Browser) = await BrowserEnvironment.LaunchChromiumAsync(Logs);
    }

    public Task<IBrowserContext> NewContextAsync() => Browser.NewContextAsync(new() { BaseURL = FinderOrigin, IgnoreHTTPSErrors = true });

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

/// <summary>
/// The <c>/setup</c> page through Keycloak: the secret on the finder host, the workspace, the hand-off to its host, the connection from the
/// bundled account service template, the test sign-in and the confirmation, the first ordinary sign-in, then recovery with a link from the
/// deployment command.
/// </summary>
[Collection(SetupBrowserCollection.Name)]
[Trait("Category", "Browser")]
public sealed class SetupTests(SetupBrowserEnvironment environment) : BrowserTest<SetupBrowserEnvironment>(environment)
{
    [Fact(Explicit = true)]
    public async Task An_installer_sets_up_the_installation_and_an_operator_recovers_its_workspace()
    {
        List<string> errors = [];
        Page.PageError += (_, error) => errors.Add(error);
        await Page.GotoAsync("/");
        await Expect(Page).ToHaveURLAsync(Environment.FinderOrigin + "/setup");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Set up Corfedo", Exact = true })).ToBeVisibleAsync();
        await Page.GetByLabel("Setup secret", new() { Exact = true }).FillAsync("not the secret");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Continue", Exact = true }).ClickAsync();
        await Expect(Page.GetByText("The setup secret is not valid.")).ToBeVisibleAsync();
        await Page.GetByLabel("Setup secret", new() { Exact = true }).FillAsync(Environment.Platform.SetupSecret);
        await Page.GetByRole(AriaRole.Button, new() { Name = "Continue", Exact = true }).ClickAsync();

        await Page.GetByLabel("Workspace name", new() { Exact = true }).FillAsync(Workspace.Name);
        await Expect(Page.GetByLabel("Address", new() { Exact = true })).ToHaveValueAsync(Workspace.Slug);
        await Expect(Page.GetByText(new Uri(Environment.Origin).Authority)).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "Create workspace", Exact = true }).ClickAsync();
        var handOff = Page.GetByRole(AriaRole.Button, new() { Name = "Continue on " + new Uri(Environment.Origin).Authority, Exact = true });
        await Expect(handOff).ToBeVisibleAsync();
        using (var setup = new InstallationSetup()) await setup.WaitForWorkspaceAsync(new(Environment.Origin), TestContext.Current.CancellationToken);
        await handOff.ClickAsync();
        await Expect(Page).ToHaveURLAsync(Environment.Origin + "/setup");

        // The bundled account service is offered first, with the deployment's issuer and client; its secret stays on the server.
        await Expect(Page.GetByLabel("Provider", new() { Exact = true })).ToHaveValueAsync("Bundled");
        await Expect(Page.GetByLabel("Issuer URL", new() { Exact = true })).ToHaveValueAsync(Environment.Issuer);
        await Expect(Page.GetByLabel("Issuer URL", new() { Exact = true })).Not.ToBeEditableAsync();
        await Expect(Page.GetByLabel("Client ID", new() { Exact = true })).ToHaveValueAsync("corfedo-web");
        await Expect(Page.GetByLabel("Client ID", new() { Exact = true })).Not.ToBeEditableAsync();
        await Expect(Page.GetByText("Provided by this installation.")).ToBeVisibleAsync();
        await Page.ScreenshotAsync(new() { Path = Screenshot("setup-bundled-template"), FullPage = true });
        await Page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
        await Page.ScreenshotAsync(new() { Path = Screenshot("setup-bundled-template-dark"), FullPage = true, Animations = ScreenshotAnimations.Disabled });
        await Page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Light });
        // Another template clears the bundled values; choosing the bundled template again restores them.
        await Page.GetByLabel("Provider", new() { Exact = true }).SelectOptionAsync("Generic");
        await Expect(Page.GetByLabel("Issuer URL", new() { Exact = true })).ToHaveValueAsync("");
        await Expect(Page.GetByLabel("Client secret", new() { Exact = true })).ToBeEditableAsync();
        await Page.GetByLabel("Provider", new() { Exact = true }).SelectOptionAsync("Bundled");
        await Page.GetByLabel("Name", new() { Exact = true }).FillAsync(BrowserEnvironment.ConnectionName);
        await Page.GetByRole(AriaRole.Button, new() { Name = "Save connection", Exact = true }).ClickAsync();
        await Expect(Page.GetByText(new Regex("^" + Regex.Escape(Environment.Origin) + "/oauth/callback/[0-9a-f]{32}$"))).ToBeVisibleAsync();
        await Expect(Page.GetByText("The bundled account service already accepts this callback URL.")).ToBeVisibleAsync();
        await Page.ScreenshotAsync(new() { Path = Screenshot("setup-connection"), FullPage = true });

        await Page.GetByRole(AriaRole.Button, new() { Name = "Test sign-in", Exact = true }).ClickAsync();
        await SignInAtKeycloakAsync(Page);
        await Expect(Page).ToHaveURLAsync(Environment.Origin + "/setup");
        await Expect(Page.GetByText($"This identity becomes the administrator of {Workspace.Name}.")).ToBeVisibleAsync();
        await Expect(Page.GetByText(Environment.Developer.Username + "@example.test")).ToBeVisibleAsync();
        await Page.ScreenshotAsync(new() { Path = Screenshot("setup-confirm"), FullPage = true });
        await Page.GetByRole(AriaRole.Button, new() { Name = "Confirm administrator", Exact = true }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Setup is complete", Exact = true })).ToBeVisibleAsync();

        // The first sign-in is ordinary; Keycloak's session returns without its form.
        await Page.GetByRole(AriaRole.Link, new() { Name = "Sign in to " + Workspace.Name, Exact = true }).ClickAsync();
        await ContinueAsync(Page, Workspace.Name, Environment.Origin + "/");
        await Expect(Page.GetByRole(AriaRole.Textbox, new() { Name = "Message", Exact = true })).ToBeVisibleAsync();
        // A completed installation no longer leads to setup.
        await Page.GotoAsync(Environment.FinderOrigin + "/setup");
        await Expect(Page.GetByText("This installation is set up.", new() { Exact = false })).ToBeVisibleAsync();

        var recovery = await Environment.Platform.IssueRecoveryAsync(Workspace.Slug);
        Assert.StartsWith(Environment.Origin + "/setup#recovery=", recovery);
        var operatorContext = await NewContextAsync();
        var recoveryPage = await operatorContext.NewPageAsync();
        await recoveryPage.GotoAsync(recovery);
        await Expect(recoveryPage.GetByRole(AriaRole.Heading, new() { Name = "Recover " + Workspace.Name, Exact = true })).ToBeVisibleAsync();
        await Expect(recoveryPage).ToHaveURLAsync(Environment.Origin + "/setup");
        await Expect(recoveryPage.GetByRole(AriaRole.Article, new() { Name = BrowserEnvironment.ConnectionName })).ToBeVisibleAsync();
        await recoveryPage.ScreenshotAsync(new() { Path = Screenshot("recovery"), FullPage = true });
        await recoveryPage.GetByRole(AriaRole.Button, new() { Name = "Verify sign-in", Exact = true }).ClickAsync();
        await SignInAtKeycloakAsync(recoveryPage);
        await Expect(recoveryPage.GetByText($"Local Developer becomes an administrator of {Workspace.Name}.")).ToBeVisibleAsync();
        await recoveryPage.GetByRole(AriaRole.Button, new() { Name = "Appoint administrator", Exact = true }).ClickAsync();
        await Expect(recoveryPage.GetByRole(AriaRole.Heading, new() { Name = "Administrator appointed", Exact = true })).ToBeVisibleAsync();
        // The link works once.
        await recoveryPage.GotoAsync(Environment.FinderOrigin);
        await recoveryPage.GotoAsync(recovery);
        await Expect(recoveryPage.GetByText("This recovery link was used or has expired.", new() { Exact = false })).ToBeVisibleAsync();
        Assert.Empty(errors);
    }

    private async Task SignInAtKeycloakAsync(IPage page)
    {
        await page.GetByRole(AriaRole.Textbox, new() { NameRegex = new Regex("username", RegexOptions.IgnoreCase) }).FillAsync(Environment.Developer.Username);
        await page.GetByLabel("Password", new() { Exact = true }).FillAsync(Environment.Developer.Password);
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign In", Exact = true }).ClickAsync();
    }
}
