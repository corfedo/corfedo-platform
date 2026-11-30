using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Corfedo.Channel.Web.Tests.Browser;

[Collection(BrowserCollection.Name)]
[Trait("Category", "Browser")]
public sealed class SourcesTests(BrowserEnvironment environment) : BrowserTest<BrowserEnvironment>(environment)
{
    private PageScreenshotOptions Shot(string name) => new() { Path = Screenshot("sources-" + name), FullPage = true };

    [Fact(Explicit = true)]
    public async Task Source_picker_and_setup_page_instructions()
    {
        List<string> errors = [];
        Page.PageError += (_, error) => errors.Add(error);
        await LoginAsync(Page);
        await Page.GotoAsync("/settings/sources/new");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 1, Name = "Add connection" })).ToBeVisibleAsync();
        var options = Page.GetByRole(AriaRole.Navigation, new() { Name = "Setup options" });
        await Expect(options.GetByRole(AriaRole.Link)).ToHaveTextAsync([new Regex("^GitHub App"), new Regex("^GitHub token"), new Regex("^GitLab"),
            new Regex("^Gitea"), new Regex("^Forgejo"), new Regex("^Bitbucket Cloud"), new Regex("^Azure DevOps")]);
        await Page.ScreenshotAsync(Shot("picker"));

        await options.GetByRole(AriaRole.Link, new() { NameRegex = new Regex("^GitLab") }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex("/settings/sources/new/gitlab$"));
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 1, Name = "GitLab" })).ToBeVisibleAsync();
        var tokenLink = Page.GetByRole(AriaRole.Link, new() { Name = "New personal access token" });
        await Expect(tokenLink).ToHaveAttributeAsync("href", new Regex(@"^https://gitlab\.com/-/user_settings/personal_access_tokens\?"));
        await Expect(tokenLink).ToHaveAttributeAsync("target", "_blank");

        // A valid server URL moves the links to that server.
        await Page.GetByRole(AriaRole.Checkbox, new() { Name = "GitLab self-managed" }).ClickAsync();
        await Page.GetByLabel("Server URL").FillAsync("https://gitlab.example.com");
        await Expect(tokenLink).ToHaveAttributeAsync("href", new Regex(@"^https://gitlab\.example\.com/-/user_settings/personal_access_tokens\?"));
        await Page.ScreenshotAsync(Shot("gitlab"));

        await Page.GetByRole(AriaRole.Navigation, new() { Name = "Breadcrumb" }).GetByRole(AriaRole.Link, new() { Name = "Add connection" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex("/settings/sources/new$"));

        await Page.GotoAsync("/settings/sources/new/bogus");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 1, Name = "Page not found" })).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Link, new() { Name = "Add connection" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex("/settings/sources/new$"));

        await Page.SetViewportSizeAsync(360, 800);
        await Page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
        await Page.ScreenshotAsync(Shot("picker-mobile-dark"));
        Assert.True(await Page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= window.innerWidth"));
        Assert.Empty(errors);
    }
}
