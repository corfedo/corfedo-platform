using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Corfedo.Channel.Web.Tests.Browser;

/// <summary>
/// Real Keycloak login and the browser's workspace access: admission at sign-in, membership suspension and restoration, current server
/// authorization, cookie-only browser state, antiforgery rejection, logout and responsive views, and workspace hosts with
/// their own sessions, aliases, selector, finder and sign-in methods. Delayed-response checks hold actual Web API responses
/// to exercise client cancellation; they do not replace server authorization or relational tests.
/// </summary>
[Collection(BrowserCollection.Name)]
[Trait("Category", "Browser")]
public sealed class AccessTests(BrowserEnvironment environment) : BrowserTest<BrowserEnvironment>(environment)
{
    private static async Task SignOutAsync(IPage page)
    {
        var direct = page.GetByRole(AriaRole.Button, new() { Name = "Sign out", Exact = true });
        if (await direct.IsVisibleAsync()) { await direct.ClickAsync(); return; }
        // Below the md breakpoint the account menu is inside the sidebar drawer.
        var account = page.GetByRole(AriaRole.Button, new() { Name = "Account menu" });
        if (!await account.IsVisibleAsync()) await page.GetByRole(AriaRole.Button, new() { Name = "Toggle Sidebar" }).ClickAsync();
        await account.ClickAsync();
        await page.GetByRole(AriaRole.Menuitem, new() { Name = "Sign out", Exact = true }).ClickAsync();
    }

    [Fact(Explicit = true)]
    public async Task Real_Keycloak_login_protected_tenant_access_and_logout()
    {
        List<string> errors = [];
        Page.PageError += (_, error) => errors.Add(error);
        List<string> urls = [];
        Page.Request += (_, request) => urls.Add(request.Url);
        await LoginAsync(Page);
        // The page's own session request sets the antiforgery cookie the requests below reuse; a request without it would
        // replace the cookie and invalidate the page's token.
        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Switch workspace" })).ToBeVisibleAsync();
        HashSet<string> upstreams = [], sessions = [];
        for (var count = 0; count < BrowserEnvironment.WebReplicas * 4; count++)
        {
            var response = await Context.APIRequest.GetAsync("/web-api/session");
            Assert.Equal(200, response.Status);
            upstreams.Add(response.Headers["x-corfedo-test-upstream"]);
            sessions.Add((await response.JsonAsync())!.Value.GetProperty("sessionId").GetString()!);
        }
        Assert.Equal(BrowserEnvironment.WebReplicas, upstreams.Count);
        Assert.Single(sessions);
        await OpenSettingsAsync(Page);
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Settings", Exact = true })).ToBeVisibleAsync();
        await Page.ScreenshotAsync(new() { Path = Screenshot("access-overview-desktop"), FullPage = true });
        await Page.GetByRole(AriaRole.Link, new() { Name = "Members", Exact = true }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Members", Exact = true })).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Table)).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Navigation, new() { Name = "Settings" }).GetByRole(AriaRole.Link, new() { Name = "General", Exact = true }).ClickAsync();
        await ExpectGeneralAsync(Page, Workspace.Name);
        await Page.SetViewportSizeAsync(390, 844);
        await Page.ScreenshotAsync(new() { Path = Screenshot("access-overview-mobile"), FullPage = true });
        Assert.True(await Page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= window.innerWidth"));
        Assert.Empty(await Page.EvaluateAsync<string[]>("() => [...Object.keys(localStorage), ...Object.keys(sessionStorage)]"));
        Assert.Contains(await Context.CookiesAsync([Environment.Origin]), cookie => cookie is { Name: "__Host-corfedo", Secure: true, HttpOnly: true });
        Assert.DoesNotContain(urls, url => Regex.IsMatch(url, "[?&](access_token|refresh_token|id_token)=", RegexOptions.IgnoreCase));
        Assert.Equal(404, (await Context.APIRequest.GetAsync("/web-api/proxy?url=https://example.test")).Status);
        Assert.Equal(400, (await Context.APIRequest.PostAsync("/web-api/logout")).Status);
        var replay = await NewContextAsync();
        await CopyCookiesAsync(Context, replay);
        // A second tab on a protected page leaves it when the first signs out.
        var tab = await Context.NewPageAsync();
        await tab.GotoAsync("/settings/members");
        await Expect(tab.GetByRole(AriaRole.Heading, new() { Name = "Members", Exact = true })).ToBeVisibleAsync();
        await SignOutAsync(Page);
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Sign in to " + Workspace.Name, Exact = true })).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "General", Exact = true })).ToHaveCountAsync(0);
        await Expect(tab.GetByRole(AriaRole.Heading, new() { Name = "Sign in to " + Workspace.Name, Exact = true })).ToBeVisibleAsync();
        await Expect(tab.GetByRole(AriaRole.Heading, new() { Name = "Members", Exact = true })).ToHaveCountAsync(0);
        for (var count = 0; count < BrowserEnvironment.WebReplicas * 2; count++)
            Assert.Equal(401, (await replay.APIRequest.GetAsync("/web-api/session")).Status);
        Assert.Empty(errors);
    }

    [Fact(Explicit = true)]
    public async Task A_new_user_is_admitted_at_sign_in_and_an_administrator_suspends_and_restores_their_membership()
    {
        await LoginAsync(Page);
        await OpenSettingsAsync(Page);
        // The primary workspace's connection has no admission conditions, so a first sign-in makes the user an active Member.
        var other = await NewContextAsync();
        var invited = await other.NewPageAsync();
        await LoginAsync(invited, Environment.Recipient);
        await Expect(invited).ToHaveURLAsync(Url("/"));
        await Expect(invited.GetByText($"Current workspace: {Workspace.Name}")).ToBeAttachedAsync();
        // A member manages no settings: there is no Settings entry, and the overview says so.
        await invited.GotoAsync("/settings");
        await Expect(invited.GetByText("You don’t manage any settings in this workspace.", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(invited.GetByRole(AriaRole.Link, new() { Name = "Settings", Exact = true })).ToHaveCountAsync(0);
        var actor = (await (await other.APIRequest.GetAsync("/web-api/session")).JsonAsync())!.Value.GetProperty("actorId").GetString();
        await Page.GetByRole(AriaRole.Link, new() { Name = "Members", Exact = true }).ClickAsync();
        var row = Page.GetByRole(AriaRole.Row).Filter(new() { Has = Page.Locator($"a[href$=\"/settings/members/{actor}\"]") });
        // Admission records the sign-in; the row shows the email of the identity under this workspace's connection.
        await Expect(row.GetByText(Environment.Recipient.Username + "@example.test", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(row.GetByText(BrowserEnvironment.ConnectionName, new() { Exact = true })).ToBeVisibleAsync();
        await Expect(row.GetByText("Never", new() { Exact = true })).ToHaveCountAsync(0);
        // The row opens the member's page, where the membership is changed.
        await row.GetByRole(AriaRole.Link).ClickAsync();
        await Expect(Page).ToHaveURLAsync(Url($"/settings/members/{actor}"));
        var header = Page.Locator("header").Filter(new() { Has = Page.GetByRole(AriaRole.Heading, new() { Level = 1 }) });
        await Expect(header.GetByText(Environment.Recipient.Username + "@example.test", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(Page.GetByText($"Last signed in with {BrowserEnvironment.ConnectionName}")).ToBeVisibleAsync();
        const string tenant = "/web-api/workspace";
        foreach (var (action, status) in new[] { ("Suspend", 403), ("Restore", 200) })
        {
            await Page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^More actions for") }).ClickAsync();
            await Page.GetByRole(AriaRole.Menuitem, new() { Name = action, Exact = true }).ClickAsync();
            var dialog = Page.GetByRole(AriaRole.Alertdialog);
            await dialog.GetByRole(AriaRole.Button, new() { Name = action, Exact = true }).ClickAsync();
            await Expect(dialog).ToHaveCountAsync(0);
            await Expect(header.GetByText(action == "Suspend" ? "Suspended" : "Active", new() { Exact = true })).ToBeVisibleAsync();
            await PollAsync(async () => (await other.APIRequest.GetAsync(tenant)).Status, status);
            if (action == "Suspend")
            {
                await invited.GotoAsync("/");
                await Expect(invited).ToHaveURLAsync(Url("/welcome"));
                await Expect(invited.GetByRole(AriaRole.Heading, new() { Name = "Membership suspended", Exact = true })).ToBeVisibleAsync();
            }
        }
        // Role changes are confirmed in a dialog.
        foreach (var (action, next) in new[] { ("Make administrator", "Make member"), ("Make member", "Make administrator") })
        {
            await header.GetByRole(AriaRole.Button, new() { Name = action, Exact = true }).ClickAsync();
            var dialog = Page.GetByRole(AriaRole.Alertdialog);
            await dialog.GetByRole(AriaRole.Button, new() { Name = action, Exact = true }).ClickAsync();
            await Expect(dialog).ToHaveCountAsync(0);
            await Expect(header.GetByRole(AriaRole.Button, new() { Name = next, Exact = true })).ToBeVisibleAsync();
        }
        await Page.SetViewportSizeAsync(390, 844);
        Assert.True(await Page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= window.innerWidth"));
    }

    [Fact(Explicit = true)]
    public async Task Delayed_protected_responses_cannot_reappear_after_navigation_or_logout_and_keyboard_and_dark_theme_remain_usable()
    {
        await LoginAsync(Page);
        await OpenSettingsAsync(Page);
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Settings", Exact = true })).ToBeVisibleAsync();
        await Page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
        await Page.ScreenshotAsync(new() { Path = Screenshot("access-overview-dark"), FullPage = true });
        await Page.GetByRole(AriaRole.Link, new() { Name = "Skip to content", Exact = true }).FocusAsync();
        await Page.Keyboard.PressAsync("Enter");
        await Expect(Page.GetByRole(AriaRole.Main)).ToBeFocusedAsync();
        await Page.GetByRole(AriaRole.Navigation, new() { Name = "Settings" }).GetByRole(AriaRole.Link, new() { Name = "Sources", Exact = true }).FocusAsync();
        await Page.Keyboard.PressAsync("Enter");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Sources", Exact = true })).ToBeVisibleAsync();
        const string members = "**/web-api/members*";
        foreach (var target in new[] { "navigation", "logout" })
        {
            TaskCompletionSource arrived = new(), release = new(), delivered = new();
            await Page.RouteAsync(members, async route =>
            {
                var response = await route.FetchAsync();
                arrived.TrySetResult();
                await release.Task;
                try { await route.FulfillAsync(new() { Response = response }); }
                catch (PlaywrightException) { /* Browser cancellation is expected after context disposal. */ }
                finally { delivered.TrySetResult(); }
            });
            await Page.GetByRole(AriaRole.Link, new() { Name = "Members", Exact = true }).ClickAsync();
            await arrived.Task;
            if (target == "navigation")
            {
                await Page.GetByRole(AriaRole.Navigation, new() { Name = "Settings" }).GetByRole(AriaRole.Link, new() { Name = "General", Exact = true }).ClickAsync();
                await ExpectGeneralAsync(Page, Workspace.Name);
            }
            else
            {
                await SignOutAsync(Page);
                await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Sign in to " + Workspace.Name, Exact = true })).ToBeVisibleAsync();
            }
            release.SetResult();
            await delivered.Task;
            await Page.EvaluateAsync("() => new Promise(resolve => requestAnimationFrame(() => resolve()))");
            await Expect(Page.GetByRole(AriaRole.Table)).ToHaveCountAsync(0);
            await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Members", Exact = true })).ToHaveCountAsync(0);
            await Page.UnrouteAsync(members);
            if (target == "navigation")
            {
                await Page.GotoAsync("/settings/workspace");
                await ExpectGeneralAsync(Page, Workspace.Name);
            }
        }
    }

    [Fact(Explicit = true)]
    public async Task Each_workspace_host_has_its_own_session_aliases_redirect_and_the_selector_and_finder_open_workspace_hosts()
    {
        List<string> errors = [];
        Page.PageError += (_, error) => errors.Add(error);
        var second = Environment.Second;
        var secondOrigin = BrowserEnvironment.WorkspaceOrigin(second.Slug);
        await LoginAsync(Page);
        // Cookies are host-only: the workspace session does not reach another workspace host.
        Assert.DoesNotContain(await Context.CookiesAsync([secondOrigin]), cookie => cookie.Name == "__Host-corfedo");
        Assert.Equal(401, (await Context.APIRequest.GetAsync(secondOrigin + "/web-api/session")).Status);
        await Page.GotoAsync(secondOrigin + "/settings/members");
        await ContinueAsync(Page, second.Name, secondOrigin + "/settings/members");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Members", Exact = true })).ToBeVisibleAsync();
        await Expect(Page.GetByText($"Current workspace: {second.Name}")).ToBeAttachedAsync();
        await Expect(Page).ToHaveTitleAsync($"Members · {second.Name} · Corfedo");
        async Task<string> SessionIdAsync(string origin) =>
            (await (await Context.APIRequest.GetAsync(origin + "/web-api/session")).JsonAsync())!.Value.GetProperty("sessionId").GetString()!;
        Assert.NotEqual(await SessionIdAsync(Environment.Origin), await SessionIdAsync(secondOrigin));

        // A previous address redirects pages to the same path on the current one.
        await Page.GotoAsync(BrowserEnvironment.WorkspaceOrigin(second.Alias!) + "/settings/members?limit=50#list");
        await Expect(Page).ToHaveURLAsync(secondOrigin + "/settings/members?limit=50#list");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Members", Exact = true })).ToBeVisibleAsync();

        // The selector lists the actor's workspaces with their origins and opens the finder for others.
        await Page.GetByRole(AriaRole.Button, new() { Name = "Switch workspace" }).ClickAsync();
        var menu = Page.GetByRole(AriaRole.Menu);
        foreach (var (name, slug) in new[] { (Workspace.Name, Workspace.Slug), (second.Name, second.Slug), (Environment.Strict.Name, Environment.Strict.Slug) })
            await Expect(menu.GetByRole(AriaRole.Menuitem, new() { Name = name, Exact = true })).ToHaveAttributeAsync("href", BrowserEnvironment.WorkspaceOrigin(slug) + "/");
        await Expect(menu.GetByRole(AriaRole.Menuitem, new() { Name = Environment.Hidden.Name })).ToHaveCountAsync(0);
        await Expect(menu.GetByRole(AriaRole.Menuitem, new() { Name = "Other workspace…" })).ToHaveAttributeAsync("href", Environment.FinderOrigin + "/");
        await menu.GetByRole(AriaRole.Menuitem, new() { Name = Workspace.Name, Exact = true }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(Url("/"));
        await Expect(Page.GetByText($"Current workspace: {Workspace.Name}")).ToBeAttachedAsync();

        // The finder resolves a previous address to the workspace's current host.
        await Page.GotoAsync(Environment.FinderOrigin + "/");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Find your workspace", Exact = true })).ToBeVisibleAsync();
        await Page.GetByLabel("Workspace address", new() { Exact = true }).FillAsync("no-such-tenant");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Continue", Exact = true }).ClickAsync();
        await Expect(Page.GetByText("No workspace has this address.")).ToBeVisibleAsync();
        await Page.GetByLabel("Workspace address", new() { Exact = true }).FillAsync(second.Alias!);
        await Page.GetByRole(AriaRole.Button, new() { Name = "Continue", Exact = true }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(secondOrigin + "/");
        await Expect(Page.GetByText($"Current workspace: {second.Name}")).ToBeAttachedAsync();

        // A workspace the actor is not a member of signs in to its no-access page; an unknown host is not served.
        var hidden = BrowserEnvironment.WorkspaceOrigin(Environment.Hidden.Slug);
        await Page.GotoAsync(hidden + "/");
        await ContinueAsync(Page, Environment.Hidden.Name, hidden + "/welcome");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "No access to this workspace", Exact = true })).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Navigation, new() { Name = "Workspace" }).GetByRole(AriaRole.Link, new() { Name = second.Name, Exact = true }))
            .ToHaveAttributeAsync("href", secondOrigin + "/");
        Assert.Equal(404, (await Context.APIRequest.GetAsync(BrowserEnvironment.WorkspaceOrigin("no-such-tenant") + "/settings/workspace")).Status);
        Assert.Empty(errors);
    }

    [Fact(Explicit = true)]
    public async Task An_administrator_tests_and_activates_sign_in_changes_and_cannot_disable_the_only_way_to_sign_in()
    {
        List<string> errors = [];
        Page.PageError += (_, error) => errors.Add(error);
        var second = Environment.Second;
        var origin = BrowserEnvironment.WorkspaceOrigin(second.Slug);
        await LoginAsync(Page);
        await Page.GotoAsync(origin + "/settings/sign-in");
        await ContinueAsync(Page, second.Name, origin + "/settings/sign-in");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Sign-in", Exact = true })).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Link, new() { Name = BrowserEnvironment.ConnectionName, Exact = true }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = BrowserEnvironment.ConnectionName, Exact = true })).ToBeVisibleAsync();
        await Expect(Page.GetByText("/oauth/callback/")).ToBeVisibleAsync();

        // An edit becomes pending changes that a test sign-in through Keycloak's live session verifies before activation.
        await Page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^More actions") }).ClickAsync();
        await Page.GetByRole(AriaRole.Menuitem, new() { Name = "Edit", Exact = true }).ClickAsync();
        await Page.GetByLabel("Display name claim", new() { Exact = true }).FillAsync("given_name");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Save changes", Exact = true }).ClickAsync();
        await Expect(Page.GetByText("Pending", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Activate changes", Exact = true })).ToBeDisabledAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "Test sign-in", Exact = true }).ClickAsync();
        await Expect(Page.GetByText("It signs in to your existing account.")).ToBeVisibleAsync();
        await Expect(Page.GetByText("You keep administrator access after activation.")).ToBeVisibleAsync();
        await Page.ScreenshotAsync(new() { Path = Screenshot("sign-in-tested"), FullPage = true });
        await Page.GetByRole(AriaRole.Button, new() { Name = "Activate changes", Exact = true }).ClickAsync();
        await Expect(Page.GetByText("Pending", new() { Exact = true })).ToHaveCountAsync(0);
        await Expect(Page.GetByText("given_name", new() { Exact = true })).ToBeVisibleAsync();

        // The workspace's only connection cannot be disabled: no administrator could sign in afterwards.
        await Page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^More actions") }).ClickAsync();
        await Page.GetByRole(AriaRole.Menuitem, new() { Name = "Disable", Exact = true }).ClickAsync();
        var dialog = Page.GetByRole(AriaRole.Alertdialog);
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Disable", Exact = true }).ClickAsync();
        await Expect(dialog.GetByText("no active administrator could sign in")).ToBeVisibleAsync();
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Cancel", Exact = true }).ClickAsync();
        await Expect(Page.GetByText("Enabled", new() { Exact = true })).ToBeVisibleAsync();
        await Page.SetViewportSizeAsync(390, 844);
        Assert.True(await Page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= window.innerWidth"));
        Assert.Empty(errors);
    }

    [Fact(Explicit = true)]
    public async Task An_administrator_manages_a_group_with_members_workspace_permissions_and_repository_access_and_deletes_it()
    {
        // An earlier test may have switched the second workspace's display name claim to given_name, which names the developer "Local".
        List<string> errors = [];
        Page.PageError += (_, error) => errors.Add(error);
        var second = Environment.Second;
        var origin = BrowserEnvironment.WorkspaceOrigin(second.Slug);
        await LoginAsync(Page);
        await Page.GotoAsync(origin + "/settings/groups");
        await ContinueAsync(Page, second.Name, origin + "/settings/groups");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Groups", Exact = true })).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "Create group", Exact = true }).ClickAsync();
        var dialog = Page.GetByRole(AriaRole.Dialog);
        await dialog.GetByLabel("Name", new() { Exact = true }).FillAsync("Reviewers");
        await dialog.GetByLabel("Description (optional)", new() { Exact = true }).FillAsync("Review pull requests");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Create group", Exact = true }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Reviewers", Exact = true })).ToBeVisibleAsync();
        await Expect(Page.GetByText("Review pull requests", new() { Exact = true })).ToBeVisibleAsync();

        // Members and repositories are added on selection pages, workspace permissions in a dialog.
        await Page.GetByRole(AriaRole.Link, new() { Name = "Add members", Exact = true }).ClickAsync();
        await Page.GetByRole(AriaRole.Checkbox, new() { NameRegex = new Regex("^Local") }).ClickAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "Add 1 member", Exact = true }).ClickAsync();
        await Expect(Page.GetByText("Added 1 member.", new() { Exact = true })).ToBeVisibleAsync();
        var members = Page.GetByRole(AriaRole.Table, new() { Name = "Members of Reviewers" });
        await Expect(members.GetByText(new Regex("^Local( Developer)?$"))).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "Change", Exact = true }).ClickAsync();
        await dialog.GetByRole(AriaRole.Checkbox, new() { Name = "Repository reader" }).ClickAsync();
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Save permissions", Exact = true }).ClickAsync();
        await Expect(dialog).ToHaveCountAsync(0);
        await Expect(Page.GetByText("Repository reader", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(Page.GetByText("All repositories · Reader", new() { Exact = true })).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Link, new() { Name = "Add repositories", Exact = true }).ClickAsync();
        await Page.GetByLabel("Role", new() { Exact = true }).SelectOptionAsync("Maintainer");
        await Page.GetByRole(AriaRole.Checkbox, new() { Name = BrowserEnvironment.RepositoryName }).ClickAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "Give Maintainer on 1 repository", Exact = true }).ClickAsync();
        await Expect(Page.GetByText("Gave Maintainer on 1 repository.", new() { Exact = true })).ToBeVisibleAsync();
        var bindings = Page.GetByRole(AriaRole.Table, new() { Name = "Repository access of Reviewers" });
        await Expect(bindings.GetByRole(AriaRole.Link, new() { Name = BrowserEnvironment.RepositoryName, Exact = true })).ToBeVisibleAsync();
        await Expect(bindings.GetByText("Maintainer", new() { Exact = true })).ToBeVisibleAsync();
        await Page.ScreenshotAsync(new() { Path = Screenshot("group"), FullPage = true });
        await Page.SetViewportSizeAsync(390, 844);
        Assert.True(await Page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= window.innerWidth"));
        await Page.SetViewportSizeAsync(1280, 900);

        // The member list links the group from the member's row.
        await Page.GetByRole(AriaRole.Link, new() { Name = "Members", Exact = true }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Link, new() { Name = "Reviewers", Exact = true })).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Link, new() { Name = "Reviewers", Exact = true }).ClickAsync();

        await bindings.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^Remove Maintainer") }).ClickAsync();
        var confirm = Page.GetByRole(AriaRole.Alertdialog);
        await confirm.GetByRole(AriaRole.Button, new() { Name = "Remove", Exact = true }).ClickAsync();
        // Repository reader still gives Reader on every repository, so the section keeps that row.
        await Expect(bindings).ToHaveCountAsync(0);
        await Expect(Page.GetByText("All repositories · Reader", new() { Exact = true })).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^More actions") }).ClickAsync();
        await Page.GetByRole(AriaRole.Menuitem, new() { Name = "Edit", Exact = true }).ClickAsync();
        await dialog.GetByLabel("Name", new() { Exact = true }).FillAsync("Code reviewers");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Save", Exact = true }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Code reviewers", Exact = true })).ToBeVisibleAsync();

        // Deletion names what it removes and the list reports what was removed.
        await Page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^More actions") }).ClickAsync();
        await Page.GetByRole(AriaRole.Menuitem, new() { Name = "Delete group", Exact = true }).ClickAsync();
        await Expect(confirm.GetByText("Removes the group with its 1 membership, 1 workspace permission and 0 repository roles.")).ToBeVisibleAsync();
        await confirm.GetByRole(AriaRole.Button, new() { Name = "Delete group", Exact = true }).ClickAsync();
        await Expect(Page.GetByText("Deleted Code reviewers: 1 membership, 1 workspace permission and 0 repository roles removed.")).ToBeVisibleAsync();
        await Expect(Page.GetByText("This workspace has no groups.", new() { Exact = true })).ToBeVisibleAsync();
        // The report shows once: reloading the list does not repeat it.
        await Page.ReloadAsync();
        await Expect(Page.GetByText("This workspace has no groups.", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(Page.GetByText(new Regex("^Deleted Code reviewers"))).ToHaveCountAsync(0);
        Assert.Empty(errors);
    }

    [Fact(Explicit = true)]
    public async Task An_administrator_gives_a_member_access_on_a_repositorys_access_tab_and_sets_the_default_repository_role()
    {
        // An earlier test may have switched the second workspace's display name claim to given_name, which names the developer "Local".
        List<string> errors = [];
        Page.PageError += (_, error) => errors.Add(error);
        var second = Environment.Second;
        var origin = BrowserEnvironment.WorkspaceOrigin(second.Slug);
        await LoginAsync(Page);
        await Page.GotoAsync(origin + "/repositories");
        await ContinueAsync(Page, second.Name, origin + "/repositories");
        var choices = (await (await Page.APIRequest.GetAsync(origin + "/web-api/repository-choices?q=browser-access")).JsonAsync())!.Value;
        var repositoryId = choices.GetProperty("repositories")[0].GetProperty("repositoryId").GetString();
        // Workspace administrators manage the repository on its details page under Settings, which the shared page links to.
        await Page.GotoAsync($"{origin}/repositories/{repositoryId}");
        await Page.GetByRole(AriaRole.Link, new() { Name = "Manage repository", Exact = true }).ClickAsync();
        await Page.GetByRole(AriaRole.Navigation, new() { Name = "Repository" }).GetByRole(AriaRole.Link, new() { Name = "Access", Exact = true }).ClickAsync();
        await Expect(Page).ToHaveURLAsync($"{origin}/settings/repositories/{repositoryId}/access");
        await Expect(Page.GetByText("1 administrator has every repository permission.")).ToBeVisibleAsync();
        await Expect(Page.GetByText("None. People need access of their own or through a group.")).ToBeVisibleAsync();

        await Page.GetByRole(AriaRole.Button, new() { Name = "Add access", Exact = true }).ClickAsync();
        var dialog = Page.GetByRole(AriaRole.Dialog);
        await dialog.GetByRole(AriaRole.Option, new() { NameRegex = new Regex("^Local") }).ClickAsync();
        await dialog.GetByLabel("Role", new() { Exact = true }).SelectOptionAsync("Triage");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Add access", Exact = true }).ClickAsync();
        var bindings = Page.GetByRole(AriaRole.Table, new() { Name = "Direct access to " + BrowserEnvironment.RepositoryName });
        await Expect(bindings.GetByText("Triage", new() { Exact = true })).ToBeVisibleAsync();
        // Change role replaces the role in place.
        await bindings.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^Change the role of Local") }).ClickAsync();
        await dialog.GetByLabel("Role", new() { Exact = true }).SelectOptionAsync("Maintainer");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Change role", Exact = true }).ClickAsync();
        await Expect(bindings.GetByText("Maintainer", new() { Exact = true })).ToBeVisibleAsync();
        await Page.ScreenshotAsync(new() { Path = Screenshot("repository-access"), FullPage = true });
        await Page.SetViewportSizeAsync(390, 844);
        Assert.True(await Page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= window.innerWidth"));
        await Page.SetViewportSizeAsync(1280, 900);
        await bindings.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^Remove Maintainer of Local") }).ClickAsync();
        // The removal names the removed role and what remains.
        await Expect(Page.GetByRole(AriaRole.Alertdialog).GetByText(new Regex("^Removes the direct Maintainer role\\. "))).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Alertdialog).GetByRole(AriaRole.Button, new() { Name = "Remove", Exact = true }).ClickAsync();
        await Expect(Page.GetByText("No member or group has a role on this repository.", new() { Exact = true })).ToBeVisibleAsync();

        // The base role is a workspace setting; the repository's access shows it.
        foreach (var (role, text) in new[] { ("Reader on every repository", "Every person in the workspace is a Reader of every repository."),
                     ("None", "None. People need access of their own or through a group.") })
        {
            await Page.GetByRole(AriaRole.Link, new() { Name = "General settings", Exact = true }).ClickAsync();
            await Page.GetByLabel("Default repository role", new() { Exact = true }).SelectOptionAsync(role);
            await Expect(Page.GetByRole(AriaRole.Status).GetByText("Saved")).ToBeVisibleAsync();
            await Page.GoBackAsync();
            await Expect(Page.GetByText(text)).ToBeVisibleAsync();
        }
        Assert.Empty(errors);
    }

    [Fact(Explicit = true)]
    public async Task A_workspace_allowing_only_another_connection_offers_it_returns_to_the_link_and_keeps_the_other_session()
    {
        var strict = Environment.Strict;
        var origin = BrowserEnvironment.WorkspaceOrigin(strict.Slug);
        await LoginAsync(Page);
        var replay = await NewContextAsync();
        await CopyCookiesAsync(Context, replay);
        var link = origin + "/settings/workspace?from=link";
        await Page.GotoAsync(link);
        await Expect(Page.GetByRole(AriaRole.Link, new() { NameRegex = new Regex("^Continue with ") })).ToHaveCountAsync(1);
        await ContinueAsync(Page, strict.Name, link, "Test OIDC (alternate)");
        await ExpectGeneralAsync(Page, strict.Name);
        Assert.Equal(200, (await replay.APIRequest.GetAsync("/web-api/session")).Status);
        Assert.Equal(200, (await replay.APIRequest.GetAsync("/web-api/workspace")).Status);
    }
}
