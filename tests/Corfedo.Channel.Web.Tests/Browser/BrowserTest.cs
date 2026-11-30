using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Corfedo.Channel.Web.Tests.Browser;

/// <summary>
/// A browser check against the built client: every browser context it opens fails the test on a Content Security Policy
/// violation, which the Vite dev server cannot show because it sends no CSP.
/// </summary>
/// <remarks>
/// Traces and automatic DOM snapshots stay off around password forms; only explicit screenshots of
/// nonsensitive views are written, to <see cref="IBrowserInstallation.Logs"/>.
/// </remarks>
public abstract class BrowserTest<TInstallation>(TInstallation environment) : IAsyncLifetime where TInstallation : IBrowserInstallation
{
    private readonly List<string> _violations = [];
    private readonly List<IBrowserContext> _contexts = [];
    protected TInstallation Environment { get; } = environment;
    protected BrowserTenant Workspace => Environment.Workspace;
    protected IBrowserContext Context { get; private set; } = null!;
    protected IPage Page { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Context = await NewContextAsync();
        Page = await Context.NewPageAsync();
    }

    protected async Task<IBrowserContext> NewContextAsync()
    {
        var context = await Environment.NewContextAsync();
        context.Console += (_, message) =>
        {
            if (message.Type == "error" && message.Text.Contains("Content Security Policy", StringComparison.Ordinal))
                lock (_violations) _violations.Add(message.Text);
        };
        _contexts.Add(context);
        return context;
    }

    /// <summary>Signs in on the setup workspace host through the Keycloak form; the page lands on the workspace or its no-access page.</summary>
    protected async Task LoginAsync(IPage page, (string Username, string Password)? user = null)
    {
        var (username, password) = user ?? Environment.Developer;
        await page.GotoAsync("/");
        await page.GetByRole(AriaRole.Link, new() { Name = "Continue with " + BrowserEnvironment.ConnectionName, Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Textbox, new() { NameRegex = new Regex("username", RegexOptions.IgnoreCase) }).FillAsync(username);
        await page.GetByLabel("Password", new() { Exact = true }).FillAsync(password);
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign In", Exact = true }).ClickAsync();
        await Expect(page).ToHaveURLAsync(new Regex("^" + Regex.Escape(Environment.Origin) + "/(welcome)?$"));
    }

    /// <summary>
    /// Signs in on the sign-in page of another workspace host while the Keycloak session is live, so Keycloak returns without
    /// its form; the page returns to <paramref name="target"/>.
    /// </summary>
    protected static async Task ContinueAsync(IPage page, string workspace, string target, string connection = BrowserEnvironment.ConnectionName)
    {
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Sign in to " + workspace, Exact = true })).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Link, new() { Name = "Continue with " + connection, Exact = true }).ClickAsync();
        await Expect(page).ToHaveURLAsync(target);
    }

    protected string Url(string path) => Environment.Origin + path;

    /// <summary>Opens the workspace settings from the sidebar.</summary>
    protected static Task OpenSettingsAsync(IPage page) =>
        page.GetByRole(AriaRole.Link, new() { Name = "Settings", Exact = true }).ClickAsync();

    /// <summary>Waits for the General settings page of the named workspace.</summary>
    protected static async Task ExpectGeneralAsync(IPage page, string workspace)
    {
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "General", Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Definition).GetByText(workspace, new() { Exact = true })).ToBeVisibleAsync();
    }

    protected string Screenshot(string name) => Path.Combine(Environment.Logs, name + ".png");

    /// <summary>Gives <paramref name="target"/> the cookies <paramref name="source"/> holds for the browser origin.</summary>
    protected async Task CopyCookiesAsync(IBrowserContext source, IBrowserContext target) =>
        await target.AddCookiesAsync((await source.CookiesAsync([Environment.Origin])).Select(cookie => new Cookie
        {
            Name = cookie.Name, Value = cookie.Value, Domain = cookie.Domain, Path = cookie.Path, Expires = cookie.Expires,
            HttpOnly = cookie.HttpOnly, Secure = cookie.Secure, SameSite = cookie.SameSite,
        }));

    /// <summary>Waits until <paramref name="value"/> returns <paramref name="expected"/>, as Playwright's expect timeout bounds.</summary>
    protected static async Task PollAsync(Func<Task<int>> value, int expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        int actual;
        while ((actual = await value()) != expected)
        {
            if (timeout.IsCancellationRequested) Assert.Equal(expected, actual);
            await Task.Delay(250);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var context in _contexts) await context.CloseAsync();
        Assert.Empty(_violations);
    }
}
