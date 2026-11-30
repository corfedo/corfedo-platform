using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Corfedo.Channel.Web.Tests.Browser;

/// <summary>A single-tenant installation in the browser: one workspace on the installation's origin, without workspace selection.</summary>
[Collection(SingleTenantBrowserCollection.Name)]
[Trait("Category", "Browser")]
public sealed class SingleTenantTests(SingleTenantBrowserEnvironment environment) : BrowserTest<SingleTenantBrowserEnvironment>(environment)
{
    [Fact(Explicit = true)]
    public async Task Every_route_is_served_on_the_installation_origin_without_a_workspace_selector()
    {
        List<string> errors = [], hosts = [];
        Page.PageError += (_, error) => errors.Add(error);
        Page.Request += (_, request) =>
        {
            var url = new Uri(request.Url);
            if (url.Scheme == "https" && !url.Host.StartsWith("keycloak.", StringComparison.Ordinal)) lock (hosts) hosts.Add(url.GetLeftPart(UriPartial.Authority));
        };
        await LoginAsync(Page);
        var session = (await (await Context.APIRequest.GetAsync("/web-api/session")).JsonAsync())!.Value;
        Assert.True(session.GetProperty("singleTenant").GetBoolean());
        Assert.Equal(Workspace.TenantId, session.GetProperty("tenantId").GetGuid());
        await Expect(Page.GetByRole(AriaRole.Textbox, new() { Name = "Message", Exact = true })).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Switch workspace" })).ToHaveCountAsync(0);
        foreach (var (path, heading) in new[] { ("/threads", "Conversations"), ("/search", "Code search"), ("/settings", "Settings") })
        {
            await Page.GotoAsync(path);
            await Expect(Page).ToHaveURLAsync(new Regex("^" + Regex.Escape(Url(path)) + "([/?].*)?$"));
            await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = heading, Exact = true })).ToBeVisibleAsync();
            await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Switch workspace" })).ToHaveCountAsync(0);
        }
        await Page.GotoAsync("/");
        await Expect(Page.GetByRole(AriaRole.Textbox, new() { Name = "Message", Exact = true })).ToBeVisibleAsync();
        await Page.ScreenshotAsync(new() { Path = Screenshot("single-tenant-landing"), FullPage = true });
        Assert.Empty(errors);
        lock (hosts) Assert.Equal([Environment.Origin], hosts.Distinct());
    }
}
