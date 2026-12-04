using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Corfedo.Channel.Web.Tests.Browser;

[Collection(BrowserCollection.Name)]
[Trait("Category", "Browser")]
public sealed class NotFoundTests(BrowserEnvironment environment) : BrowserTest<BrowserEnvironment>(environment)
{
    private PageScreenshotOptions Shot(string name) => new() { Path = Screenshot("not-found-" + name), FullPage = true };

    [Fact(Explicit = true)]
    public async Task Missing_pages_show_the_not_found_page_inside_the_workspace_layout()
    {
        List<string> errors = [];
        Page.PageError += (_, error) => errors.Add(error);
        await LoginAsync(Page);

        // An address no route matches, a malformed ID and missing resources each keep the sidebar and offer one way on.
        var cases = new (string Path, string Heading, string Action, string Target)[]
        {
            ("/no-such-page", "Page not found", "Go home", "/"),
            ("/settings/no-such-page", "Page not found", "Go home", "/"),
            ("/threads/not-a-uuid", "Page not found", "Go home", "/"),
            ("/repositories/no-such-repository", "Repository not found", "All repositories", "/repositories"),
            ("/repositories/no-such-repository/nothing", "Repository not found", "All repositories", "/repositories"),
            ("/threads/" + Guid.NewGuid(), "Conversation not found", "New conversation", "/"),
            ("/security/packages/bogus", "Package not found", "All packages", "/security/packages"),
            ("/security/advisories/GHSA-zzzz-zzzz-zzzz", "Advisory not found", "All advisories", "/security/advisories"),
            ("/traces/" + Guid.NewGuid(), "Trace not found", "AI traces", "/traces"),
            ("/settings/integrations/" + Guid.NewGuid(), "Integration not found", "All integrations", "/settings/integrations"),
        };
        foreach (var (path, heading, action, target) in cases)
        {
            await Page.GotoAsync(path);
            await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 1, Name = heading })).ToBeVisibleAsync();
            await Expect(Page).ToHaveTitleAsync(new Regex("^" + Regex.Escape(heading) + " · "));
            await Expect(Page.GetByRole(AriaRole.Main).GetByRole(AriaRole.Link, new() { Name = action, Exact = true }))
                .ToHaveAttributeAsync("href", new Regex("^" + Regex.Escape(target) + "$"));
            await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Search or jump to" })).ToBeVisibleAsync();
        }
        await Page.GotoAsync("/no-such-page");
        await Page.ScreenshotAsync(Shot("page"));
        await Page.GetByRole(AriaRole.Link, new() { Name = "Go home" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex("/$"));

        await Page.SetViewportSizeAsync(360, 800);
        await Page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
        await Page.GotoAsync("/repositories/no-such-repository");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 1, Name = "Repository not found" })).ToBeVisibleAsync();
        await Page.ScreenshotAsync(Shot("repository-mobile-dark"));
        Assert.True(await Page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= window.innerWidth"));
        Assert.Empty(errors);
    }
}
