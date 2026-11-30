using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Corfedo.Testing.Hosting.EndToEnd;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Corfedo.Channel.Web.Tests.Browser;

/// <summary>
/// SCIM provisioning in the browser: the Provisioning tab of the provisioning workspace's connection, with SCIM requests sent the way an
/// identity provider sends them, through the front to the scim role. It covers setup, the identity proof, syncing, requiring and no longer
/// requiring provisioning, a refused change in the problem list, the members' directory states, Suspend and Restore in Corfedo, the Status
/// filter and welcome pages, a directory group, a group offer, detachment and setting provisioning up again.
/// </summary>
[Collection(BrowserCollection.Name)]
[Trait("Category", "Browser")]
public sealed class ProvisioningTests(BrowserEnvironment environment) : BrowserTest<BrowserEnvironment>(environment)
{
    private const string Connection = BrowserEnvironment.ConnectionName;

    [Fact(Explicit = true)]
    public async Task An_administrator_sets_up_provisioning_requires_it_offers_a_group_and_detaches_while_members_see_their_directory_state()
    {
        List<string> errors = [];
        Page.PageError += (_, error) => errors.Add(error);
        var workspace = Environment.Provisioning;
        var origin = BrowserEnvironment.WorkspaceOrigin(workspace.Slug);
        var developerEmail = Environment.Developer.Username + "@example.test";
        var recipientEmail = Environment.Recipient.Username + "@example.test";

        // The recipient joins before the workspace has provisioning.
        var recipientContext = await NewContextAsync();
        var recipient = await recipientContext.NewPageAsync();
        await LoginAsync(recipient, Environment.Recipient);
        await recipient.GotoAsync(origin + "/");
        await ContinueAsync(recipient, workspace.Name, origin + "/");

        await LoginAsync(Page);
        await Page.GotoAsync(origin + "/settings/sign-in");
        await ContinueAsync(Page, workspace.Name, origin + "/settings/sign-in");
        await OpenProvisioningAsync(origin);
        await Expect(Page.GetByText($"{Connection} can add members, keep their names up to date and deactivate them through SCIM", new() { Exact = false }))
            .ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "Set up provisioning", Exact = true }).ClickAsync();
        await Expect(Page.GetByText("Provisioning is a draft.", new() { Exact = false })).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "Create credential", Exact = true }).ClickAsync();
        await Expect(Page.GetByText("Copy the new credential now.")).ToBeVisibleAsync();
        var scim = new Scim(new Uri((await Page.Locator("code").First.InnerTextAsync()).Trim()),
            (await Page.GetByRole(AriaRole.Status).Locator("code").InnerTextAsync()).Trim());
        Assert.Equal(origin, scim.Address.GetLeftPart(UriPartial.Authority));
        await Page.GetByRole(AriaRole.Button, new() { Name = "Done", Exact = true }).ClickAsync();
        await Page.ScreenshotAsync(new() { Path = Screenshot("provisioning-draft"), FullPage = true });

        // The provider sends the administrator; their sign-in through the connection reaches that user and proves the mapping.
        var developerUser = await scim.CreateUserAsync(Environment.DeveloperSubject, developerEmail, "Local Developer");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Sign in to prove", Exact = true }).ClickAsync();
        await Expect(Page.GetByText("Your sign-in reached your provisioned user. The identity mapping is proven.")).ToBeVisibleAsync();
        await Expect(Page.GetByText("1 staged user is waiting.")).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "Start syncing", Exact = true }).ClickAsync();
        var requireSwitch = Page.GetByRole(AriaRole.Switch, new() { Name = "Require provisioning", Exact = true });
        await ReloadUntilAsync(Page, Page.GetByRole(AriaRole.Link, new() { Name = "View members who are not provisioned", Exact = true }));
        await Expect(Page.GetByText("1 member", new() { Exact = true })).ToHaveCountAsync(2);
        await Expect(requireSwitch).Not.ToBeCheckedAsync();

        // A change Corfedo refuses shows as a problem with what to change, and the request under Details.
        var unknownUser = Guid.NewGuid();
        await scim.SendAsync(HttpMethod.Patch, $"Users/{unknownUser}", Patch("active", false), 404);
        var problems = Page.GetByRole(AriaRole.List, new() { Name = "Problems" });
        await ReloadUntilAsync(Page, problems.GetByText("Corfedo has no such user.", new() { Exact = true }));
        await problems.GetByRole(AriaRole.Button, new() { Name = $"Details of {unknownUser}", Exact = true }).ClickAsync();
        await Expect(problems.GetByText($"PATCH Users/{unknownUser}", new() { Exact = true })).ToBeVisibleAsync();

        // Requiring provisioning lists the recipient, who keeps out until the provider provisions them.
        await requireSwitch.ClickAsync();
        var confirm = Page.GetByRole(AriaRole.Alertdialog);
        await Expect(confirm.GetByText("1 member loses access until the provider provisions them.", new() { Exact = false })).ToBeVisibleAsync();
        await Expect(confirm.GetByRole(AriaRole.List, new() { Name = "Members who are not provisioned" }).GetByText("Browser Recipient")).ToBeVisibleAsync();
        await confirm.GetByRole(AriaRole.Button, new() { Name = "Require provisioning", Exact = true }).ClickAsync();
        await Expect(confirm).ToHaveCountAsync(0);
        await Expect(requireSwitch).ToBeCheckedAsync();
        await Page.ScreenshotAsync(new() { Path = Screenshot("provisioning-required"), FullPage = true });
        await ExpectWelcomeAsync(recipient, origin, "No access to this workspace");
        await Page.GotoAsync(origin + "/settings/members");
        var recipientRow = Page.GetByRole(AriaRole.Row).Filter(new() { HasText = recipientEmail });
        await Expect(recipientRow.GetByText("Not provisioned", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Row).Filter(new() { HasText = developerEmail }).GetByText($"Managed by {Connection}", new() { Exact = true }))
            .ToBeVisibleAsync();

        // Provisioned, the recipient is let in; deactivated, they are kept out with the directory's welcome page.
        var recipientUser = await scim.CreateUserAsync(Environment.RecipientSubject, recipientEmail, "Browser Recipient");
        await ReloadUntilAsync(Page, recipientRow.GetByText($"Managed by {Connection}", new() { Exact = true }));
        await scim.SendAsync(HttpMethod.Patch, "Users/" + recipientUser, Patch("active", false), 200);
        await ExpectWelcomeAsync(recipient, origin, "Access turned off");
        await ReloadUntilAsync(Page, recipientRow.GetByText("Deactivated in the identity provider", new() { Exact = true }));
        await Page.ScreenshotAsync(new() { Path = Screenshot("provisioning-members"), FullPage = true });
        // The Status filter finds members by the status their badges show.
        await Page.GotoAsync(origin + "/settings/members?status=deactivated");
        await Expect(recipientRow).ToHaveCountAsync(1);
        await Expect(Page.GetByRole(AriaRole.Row).Filter(new() { HasText = developerEmail })).ToHaveCountAsync(0);
        await Page.GotoAsync(origin + "/settings/members?status=active");
        await Expect(Page.GetByRole(AriaRole.Row).Filter(new() { HasText = developerEmail })).ToHaveCountAsync(1);
        await Expect(recipientRow).ToHaveCountAsync(0);
        await Page.GotoAsync(origin + "/settings/members");
        await recipientRow.GetByRole(AriaRole.Link).First.ClickAsync();
        await Expect(Page.GetByText("the identity provider deactivated them", new() { Exact = false })).ToBeVisibleAsync();

        // Reactivated, suspended in Corfedo, restored and suspended again, and then deleted by the provider, the recipient sees the suspended
        // page, and the switcher leaves the workspace out.
        await scim.SendAsync(HttpMethod.Patch, "Users/" + recipientUser, Patch("active", true), 200);
        await Page.ReloadAsync();
        await Page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^More actions for") }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Menuitem, new() { NameRegex = new Regex("^Remove from workspace") })).ToBeDisabledAsync();
        await ChangeStateAsync("Suspend in Corfedo");
        await Expect(Page.GetByText("Suspended in Corfedo", new() { Exact = true }).First).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^More actions for") }).ClickAsync();
        await ChangeStateAsync("Restore in Corfedo");
        await Expect(Page.GetByText("Suspended in Corfedo", new() { Exact = true })).ToHaveCountAsync(0);
        await Page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^More actions for") }).ClickAsync();
        await ChangeStateAsync("Suspend in Corfedo");
        await Expect(Page.GetByText("Suspended in Corfedo", new() { Exact = true }).First).ToBeVisibleAsync();
        await scim.SendAsync(HttpMethod.Delete, "Users/" + recipientUser, null, 204);
        await ExpectWelcomeAsync(recipient, origin, "Membership suspended");
        await Expect(recipient.GetByText(workspace.Name, new() { Exact = true })).ToHaveCountAsync(0);

        // A directory group is read-only here: its name and members change in the provider.
        await scim.SendAsync(HttpMethod.Post, "Groups", new JsonObject
        {
            ["schemas"] = new JsonArray("urn:ietf:params:scim:schemas:core:2.0:Group"), ["displayName"] = "Platform team", ["externalId"] = "platform-team",
            ["members"] = new JsonArray(new JsonObject { ["value"] = developerUser })
        }, 201);
        await Page.GotoAsync(origin + "/settings/groups");
        await Expect(Page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Platform team" }).GetByText($"Provisioned by {Connection}", new() { Exact = true }))
            .ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Link, new() { Name = "Platform team", Exact = true }).ClickAsync();
        await Expect(Page.GetByText("Change its name and members in the identity provider.", new() { Exact = false })).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Link, new() { Name = "Add members", Exact = true })).ToHaveCountAsync(0);

        // A manual group offered to the directory shows the offer until it is withdrawn.
        await Page.GotoAsync(origin + "/settings/groups");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Create group", Exact = true }).ClickAsync();
        var dialog = Page.GetByRole(AriaRole.Dialog);
        await dialog.GetByLabel("Name", new() { Exact = true }).FillAsync("Release managers");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Create group", Exact = true }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Release managers", Exact = true })).ToBeVisibleAsync();
        var group = Page.Url;
        await OpenProvisioningAsync(origin);
        await Page.GetByRole(AriaRole.Button, new() { Name = "Offer a group", Exact = true }).ClickAsync();
        dialog = Page.GetByRole(AriaRole.Dialog);
        await dialog.GetByText("Release managers", new() { Exact = true }).ClickAsync();
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Offer group", Exact = true }).ClickAsync();
        await Expect(dialog).ToHaveCountAsync(0);
        await Expect(Page.GetByText("Release managers", new() { Exact = true })).ToBeVisibleAsync();
        await Page.GotoAsync(group);
        await Expect(Page.GetByText($"Offered to {Connection} provisioning.", new() { Exact = true })).ToBeVisibleAsync();
        await Page.ScreenshotAsync(new() { Path = Screenshot("provisioning-offered-group"), FullPage = true });
        await OpenProvisioningAsync(origin);
        await Page.GetByRole(AriaRole.Button, new() { Name = "Withdraw", Exact = true }).ClickAsync();
        confirm = Page.GetByRole(AriaRole.Alertdialog);
        await confirm.GetByRole(AriaRole.Button, new() { Name = "Withdraw", Exact = true }).ClickAsync();
        await Expect(Page.GetByText("No group is offered.", new() { Exact = true })).ToBeVisibleAsync();

        // A member the provider deactivated becomes suspended in Corfedo at detach.
        var leaver = await scim.CreateUserAsync(Guid.NewGuid(), "lee.leaver@example.test", "Lee Leaver");
        await scim.SendAsync(HttpMethod.Patch, "Users/" + leaver, Patch("active", false), 200);
        await Page.GotoAsync(origin + "/settings/members");
        await ReloadUntilAsync(Page, Page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Lee Leaver" })
            .GetByText("Deactivated in the identity provider", new() { Exact = true }));
        await OpenProvisioningAsync(origin);

        // No longer requiring provisioning, then detaching: administrators take over and the credential stops working.
        await requireSwitch.ClickAsync();
        confirm = Page.GetByRole(AriaRole.Alertdialog);
        await confirm.GetByRole(AriaRole.Button, new() { Name = "Stop requiring", Exact = true }).ClickAsync();
        await Expect(requireSwitch).Not.ToBeCheckedAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "Detach", Exact = true }).ClickAsync();
        confirm = Page.GetByRole(AriaRole.Alertdialog);
        await Expect(confirm.GetByText($"Administrators will manage the 2 members that {Connection} manages now.", new() { Exact = false })).ToBeVisibleAsync();
        await Expect(confirm.GetByText("Turn off provisioning in", new() { Exact = false })).ToBeVisibleAsync();
        await Expect(confirm.GetByRole(AriaRole.List, new() { Name = "Become suspended" }).GetByText("Lee Leaver")).ToBeVisibleAsync();
        await Expect(confirm.GetByRole(AriaRole.List, new() { Name = "Stay removed" }).GetByText("Browser Recipient")).ToBeVisibleAsync();
        await Expect(confirm.GetByRole(AriaRole.List, new() { Name = "Become manual groups" }).GetByText("Platform team")).ToBeVisibleAsync();
        await Page.ScreenshotAsync(new() { Path = Screenshot("provisioning-detach"), FullPage = true });
        await confirm.GetByRole(AriaRole.Button, new() { Name = "Detach", Exact = true }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Set up provisioning", Exact = true })).ToBeVisibleAsync();
        await scim.SendAsync(HttpMethod.Get, "Users", null, 401);
        await Page.GotoAsync(origin + "/settings/groups");
        await Expect(Page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Platform team" }).GetByText("Manual", new() { Exact = true })).ToBeVisibleAsync();
        await Page.GotoAsync(origin + "/settings/members");
        await Expect(Page.GetByRole(AriaRole.Row).Filter(new() { HasText = "Lee Leaver" }).GetByText("Suspended", new() { Exact = true })).ToBeVisibleAsync();

        // Setting up provisioning again adopts the administrator the detached directory provisioned.
        await OpenProvisioningAsync(origin);
        await Page.GetByRole(AriaRole.Button, new() { Name = "Set up provisioning", Exact = true }).ClickAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "Create credential", Exact = true }).ClickAsync();
        await Expect(Page.GetByText("Copy the new credential now.")).ToBeVisibleAsync();
        var again = new Scim(new Uri((await Page.Locator("code").First.InnerTextAsync()).Trim()),
            (await Page.GetByRole(AriaRole.Status).Locator("code").InnerTextAsync()).Trim());
        await Page.GetByRole(AriaRole.Button, new() { Name = "Done", Exact = true }).ClickAsync();
        await again.CreateUserAsync(Environment.DeveloperSubject, developerEmail, "Local Developer");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Sign in to prove", Exact = true }).ClickAsync();
        await Expect(Page.GetByText("Your sign-in reached your provisioned user. The identity mapping is proven.")).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "Start syncing", Exact = true }).ClickAsync();
        await Expect(requireSwitch).Not.ToBeCheckedAsync();
        await Page.GotoAsync(origin + "/settings/members");
        await ReloadUntilAsync(Page, Page.GetByRole(AriaRole.Row).Filter(new() { HasText = developerEmail })
            .GetByText($"Managed by {Connection}", new() { Exact = true }));
        await Page.SetViewportSizeAsync(390, 844);
        Assert.True(await Page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= window.innerWidth"));
        Assert.Empty(errors);
    }

    // Confirms the member page's suspension change named <paramref name="action"/> from its open menu and waits for the result.
    private async Task ChangeStateAsync(string action)
    {
        await Page.GetByRole(AriaRole.Menuitem, new() { Name = action, Exact = true }).ClickAsync();
        var confirm = Page.GetByRole(AriaRole.Alertdialog);
        await confirm.GetByRole(AriaRole.Button, new() { Name = action, Exact = true }).ClickAsync();
        await Expect(confirm).ToHaveCountAsync(0);
    }

    private async Task OpenProvisioningAsync(string origin)
    {
        await Page.GotoAsync(origin + "/settings/sign-in");
        await Page.GetByRole(AriaRole.Link, new() { Name = Connection, Exact = true }).ClickAsync();
        await Page.GetByRole(AriaRole.Navigation, new() { Name = "Connection" }).GetByRole(AriaRole.Link, new() { Name = "Provisioning", Exact = true }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Heading, new() { NameRegex = new Regex("^(Provisioning|Syncing with .+|Connect the identity provider)$") }).First).ToBeVisibleAsync();
    }

    /// <summary>Reloads until <paramref name="expected"/> shows: directory changes reach the pages once the scim role has applied them.</summary>
    private static async Task ReloadUntilAsync(IPage page, ILocator expected)
    {
        for (var attempt = 0; !await expected.IsVisibleAsync(); attempt++)
        {
            if (attempt == 30) { await Expect(expected).ToBeVisibleAsync(); return; }
            await page.WaitForTimeoutAsync(1000);
            await page.ReloadAsync();
            await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        }
    }

    /// <summary>
    /// Opens the workspace until its welcome page has <paramref name="heading"/>. A directory change that keeps the member out revokes their
    /// credentials, so the member signs in again through Keycloak's live session first.
    /// </summary>
    private static async Task ExpectWelcomeAsync(IPage page, string origin, string heading)
    {
        var expected = page.GetByRole(AriaRole.Heading, new() { Name = heading, Exact = true });
        for (var attempt = 0; ; attempt++)
        {
            await page.GotoAsync(origin + "/");
            await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
            var signIn = page.GetByRole(AriaRole.Link, new() { Name = "Continue with " + Connection, Exact = true });
            if (await signIn.IsVisibleAsync()) { await signIn.ClickAsync(); await page.WaitForLoadStateAsync(LoadState.NetworkIdle); }
            if (await expected.IsVisibleAsync()) return;
            if (attempt == 20) { await Expect(expected).ToBeVisibleAsync(); return; }
            await page.WaitForTimeoutAsync(1000);
        }
    }

    private static JsonObject Patch(string path, JsonNode value) => new()
    {
        ["schemas"] = new JsonArray("urn:ietf:params:scim:api:messages:2.0:PatchOp"),
        ["Operations"] = new JsonArray(new JsonObject { ["op"] = "replace", ["path"] = path, ["value"] = value })
    };

    /// <summary>The identity provider's side: SCIM requests to the directory's address with its credential, through the front.</summary>
    private sealed class Scim(Uri address, string token)
    {
        private readonly HttpClient _client = new(LoopbackHttp.Handler()) { Timeout = TimeSpan.FromSeconds(30) };
        public Uri Address { get; } = address;

        public async Task<string> CreateUserAsync(Guid subject, string email, string name) =>
            (await SendAsync(HttpMethod.Post, "Users", new JsonObject
            {
                ["schemas"] = new JsonArray("urn:ietf:params:scim:schemas:core:2.0:User"), ["externalId"] = subject.ToString(), ["userName"] = email,
                ["displayName"] = name, ["active"] = true, ["emails"] = new JsonArray(new JsonObject { ["value"] = email, ["primary"] = true })
            }, 201))!["id"]!.GetValue<string>();

        public async Task<JsonNode?> SendAsync(HttpMethod method, string relative, JsonNode? body, int expected)
        {
            using var request = new HttpRequestMessage(method, new Uri(Address, relative));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/scim+json");
            using var response = await _client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True((int)response.StatusCode == expected, $"{method} {relative}: {(int)response.StatusCode} {text}");
            return text.Length == 0 ? null : JsonNode.Parse(text);
        }
    }
}
