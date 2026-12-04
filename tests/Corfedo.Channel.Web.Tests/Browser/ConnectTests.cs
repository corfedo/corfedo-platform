using System.Text.Json;
using System.Text.RegularExpressions;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Corfedo.Channel.Web.Tests.Browser;

[Collection(BrowserCollection.Name)]
[Trait("Category", "Browser")]
public sealed class ConnectTests(BrowserEnvironment environment) : BrowserTest<BrowserEnvironment>(environment)
{
    private PageScreenshotOptions Shot(string name) => new() { Path = Screenshot("connect-" + name), FullPage = true };

    private static async Task<(string Name, JsonElement File)> DownloadKeyFileAsync(IPage page)
    {
        var download = await page.RunAndWaitForDownloadAsync(() => page.GetByRole(AriaRole.Button, new() { Name = "Download key file" }).ClickAsync());
        using var file = JsonDocument.Parse(await File.ReadAllTextAsync(await download.PathAsync()));
        return (download.SuggestedFilename, file.RootElement.Clone());
    }

    [Fact(Explicit = true)]
    public async Task Connect_directory_and_MCP_client_selection()
    {
        List<string> errors = [];
        Page.PageError += (_, error) => errors.Add(error);
        await LoginAsync(Page);
        await Page.GotoAsync("/connect");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 1, Name = "Connect" })).ToBeVisibleAsync();
        var channels = Page.GetByRole(AriaRole.Navigation, new() { Name = "Other ways to connect" });
        await Expect(channels.GetByRole(AriaRole.Link)).ToHaveTextAsync([new Regex("^CLI"), new Regex("^SDK"), new Regex("^HTTP API"),
            new Regex("^Slack and Microsoft Teams.*Ask from chat"), new Regex("^Manage connections")]);
        await Page.ScreenshotAsync(Shot("directory"));

        // Snippets name this workspace host's MCP endpoint.
        await Expect(Page.GetByText(Environment.Origin + "/mcp").First).ToBeVisibleAsync();
        var clients = Page.GetByRole(AriaRole.Radiogroup, new() { Name = "Client" });
        await Expect(clients.GetByRole(AriaRole.Radio, new() { Name = "Claude Code" })).ToHaveAttributeAsync("aria-checked", "true");
        await clients.GetByRole(AriaRole.Radio, new() { Name = "Claude Code" }).FocusAsync();
        // Arrow keys move focus without selecting; the toggle group moves it after the key event, so Space waits for it.
        await Page.Keyboard.PressAsync("ArrowRight");
        await Expect(clients.GetByRole(AriaRole.Radio, new() { Name = "Claude", Exact = true })).ToBeFocusedAsync();
        await Page.Keyboard.PressAsync("ArrowRight");
        await Expect(clients.GetByRole(AriaRole.Radio, new() { Name = "Cursor" })).ToBeFocusedAsync();
        await Page.Keyboard.PressAsync("Space");
        await Expect(Page).ToHaveURLAsync(new Regex(@"/connect\?client=cursor$"));
        await Expect(clients.GetByRole(AriaRole.Radio, new() { Name = "Cursor" })).ToBeFocusedAsync();
        foreach (var heading in new[] { "1. Add Corfedo", "2. Sign in", "3. Try it", "4. Add the Corfedo skill (optional)" })
            await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 2, Name = heading })).ToBeVisibleAsync();
        await Expect(Page.GetByText("Select Add to Cursor for every project, or add this to the project or to ~/.cursor/mcp.json.", new() { Exact = false })).ToBeVisibleAsync();
        // The install link opens Cursor with the configuration filled in; the CLI setup signs in with its own command.
        await Expect(Page.GetByRole(AriaRole.Link, new() { Name = "Add to Cursor" })).ToHaveAttributeAsync("href", new Regex("^cursor://anysphere\\.cursor-deeplink/mcp/install\\?name=corfedo&config="));
        await Page.ScreenshotAsync(Shot("install-link"));
        var setup = Page.GetByRole(AriaRole.Radiogroup, new() { Name = "Setup" });
        await setup.GetByRole(AriaRole.Radio, new() { Name = "Cursor CLI" }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Link, new() { Name = "Add to Cursor" })).ToHaveCountAsync(0);
        await Expect(Page.GetByText("cursor-agent mcp login corfedo")).ToBeVisibleAsync();

        // The last local choice applies when the URL has none; an unknown value falls back to it. /connect/mcp opens Connect with its client.
        await Page.GotoAsync("/connect?client=bogus");
        await Expect(clients.GetByRole(AriaRole.Radio, new() { Name = "Cursor", Exact = true })).ToHaveAttributeAsync("aria-checked", "true");
        await Page.GotoAsync("/connect/mcp?client=codex");
        await Expect(clients.GetByRole(AriaRole.Radio, new() { Name = "Codex" })).ToHaveAttributeAsync("aria-checked", "true");

        await Page.GotoAsync("/connect/cli");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 2, Name = "CI and automation" })).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Link, new() { Name = "Install the CLI and sign in" })).ToHaveAttributeAsync("href", new Regex("/connect/cli/$"));
        // The agent skill section gives the command that adds the skill and its guide.
        await Expect(Page.GetByText("npx skills add corfedo/corfedo-agents --skill corfedo")).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Link, new() { Name = "Add the skill without Node.js" })).ToHaveAttributeAsync("href", new Regex("/connect/mcp/skill/$"));
        await Page.ScreenshotAsync(Shot("cli"));
        Assert.Empty(errors);
    }

    [Fact(Explicit = true)]
    public async Task API_keys_inline_creation_one_time_download_rotation_and_revocation()
    {
        List<string> errors = [];
        Page.PageError += (_, error) => errors.Add(error);
        List<string> requests = [];
        Page.Request += (_, request) => requests.Add(request.Url + "\n" + request.PostData);
        await LoginAsync(Page);
        await Page.GotoAsync("/connect/sdk");
        var action = Page.GetByRole(AriaRole.Button, new() { Name = "Create API key" });
        await Expect(action).ToHaveAttributeAsync("aria-expanded", "false");
        await Expect(Page.GetByRole(AriaRole.Region, new() { Name = "Create API key" })).ToHaveCountAsync(0);

        // Reveal moves focus into the form; Cancel collapses it and returns focus to the action.
        await action.ClickAsync();
        await Expect(action).ToHaveAttributeAsync("aria-expanded", "true");
        await Expect(Page.GetByLabel("Label", new() { Exact = true })).ToBeFocusedAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "Cancel" }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Region, new() { Name = "Create API key" })).ToHaveCountAsync(0);
        await Expect(action).ToBeFocusedAsync();

        // Code read and dependencies are on and security findings off; Corfedo AI stays off for keys until an AI administrator turns it on.
        await action.ClickAsync();
        var access = Page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^Access") });
        await Expect(access).ToContainTextAsync("Search and read code, Dependencies · all repositories");
        await access.ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Checkbox, new() { NameRegex = new Regex("^Search and read code") })).ToBeCheckedAsync();
        await Expect(Page.GetByRole(AriaRole.Checkbox, new() { NameRegex = new Regex("^Dependencies") })).ToBeCheckedAsync();
        await Expect(Page.GetByRole(AriaRole.Checkbox, new() { NameRegex = new Regex("^Security findings") })).Not.ToBeCheckedAsync();
        await Expect(Page.GetByText("Corfedo AI is turned off for API keys in this workspace.")).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Checkbox, new() { NameRegex = new Regex("Ask Corfedo AI") })).ToHaveCountAsync(0);
        await Page.GetByRole(AriaRole.Button, new() { Name = "Cancel" }).ClickAsync();

        // An AI administrator turns the agent on for the API on Client access with the workspace's profile.
        var profile = await SeedProfileAsync();
        try
        {
            await Page.GotoAsync("/settings/client-access");
            await Page.GetByRole(AriaRole.Switch, new() { Name = "Corfedo AI for SDK and API access" }).ClickAsync();
            await Expect(Page.GetByLabel("Agent profile", new() { Exact = true })).ToHaveValueAsync(profile.ToString());
            await Page.GetByRole(AriaRole.Button, new() { Name = "Turn on" }).ClickAsync();
            await Expect(Page.GetByRole(AriaRole.Switch, new() { Name = "Corfedo AI for SDK and API access" })).ToBeCheckedAsync();
            await Expect(Page.GetByText("The CLI, the SDKs and API keys can use Corfedo AI.")).ToBeVisibleAsync();
            await Expect(Page.GetByLabel("Profile for Corfedo AI for SDK and API access")).ToHaveValueAsync(profile.ToString());
            await Page.ScreenshotAsync(Shot("client-access"));
            await Page.GotoAsync("/connect/sdk");
            await KeyWithAgentAsync(errors, requests, action);
        }
        finally { await RemoveProfileAsync(profile); }
    }

    private async Task KeyWithAgentAsync(List<string> errors, List<string> requests, ILocator action)
    {
        await action.ClickAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "Create key" }).ClickAsync();
        await Expect(Page.GetByText("Enter a label so you can recognise this key later.")).ToBeVisibleAsync();
        var label = "Browser key " + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await Page.GetByLabel("Label", new() { Exact = true }).FillAsync(label);
        await Page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^Access") }).ClickAsync();
        var ai = Page.GetByRole(AriaRole.Checkbox, new() { NameRegex = new Regex("Ask Corfedo AI") });
        await Expect(ai).Not.ToBeCheckedAsync();
        await ai.ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^Access") }))
            .ToContainTextAsync("Search and read code, Dependencies, Ask Corfedo AI · all repositories");
        await Page.ScreenshotAsync(Shot("sdk-form"));
        await Page.GetByRole(AriaRole.Button, new() { Name = "Create key" }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Key created. Download the key file now." })).ToBeFocusedAsync();
        await Page.ScreenshotAsync(Shot("sdk-created"));

        var created = await DownloadKeyFileAsync(Page);
        Assert.Matches(@"^corfedo-browser-key-\d+-ck_[A-Za-z0-9_-]+\.json$", created.Name);
        Assert.Equal(["type", "apiBaseUri", "clientId", "clientConnectionId", "tenantId", "actorId", "key"], created.File.EnumerateObject().Select(x => x.Name));
        Assert.Equal(Workspace.TenantId.ToString(), created.File.GetProperty("tenantId").GetString());
        Assert.Equal(Environment.Origin + "/", created.File.GetProperty("apiBaseUri").GetString());
        var privateKey = created.File.GetProperty("key").GetProperty("d").GetString()!;
        Assert.Matches("^[A-Za-z0-9_-]{43}$", privateKey);
        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Download again" })).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "Done" }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Region, new() { Name = "Create API key" })).ToHaveCountAsync(0);
        await Expect(action).ToBeFocusedAsync();

        // The private key never reaches storage, URLs or requests.
        var storage = await Page.EvaluateAsync<string>("() => [...Object.values(localStorage), ...Object.values(sessionStorage)].join('\\n')");
        Assert.DoesNotContain(privateKey, storage, StringComparison.Ordinal);
        Assert.DoesNotContain(privateKey, Page.Url, StringComparison.Ordinal);
        Assert.DoesNotContain(requests, request => request.Contains(privateKey, StringComparison.Ordinal));

        await Page.GetByRole(AriaRole.Link, new() { Name = "Manage connections" }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 1, Name = "Connections" })).ToBeVisibleAsync();
        var row = Page.GetByRole(AriaRole.Table, new() { Name = "API keys" }).GetByRole(AriaRole.Row).Filter(new() { HasText = label });
        await Expect(row).ToContainTextAsync(created.File.GetProperty("clientId").GetString()!);
        await Expect(row).ToContainTextAsync("Active");
        await Expect(row).ToContainTextAsync("Search and read code, Dependencies, Ask Corfedo AI");
        await Page.ScreenshotAsync(Shot("keys"));

        await row.GetByRole(AriaRole.Button, new() { Name = $"Actions for {label}" }).ClickAsync();
        await Page.GetByRole(AriaRole.Menuitem, new() { Name = "Rotate" }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = $"Rotate {label}" })).ToBeFocusedAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "Generate new key" }).ClickAsync();
        var rotated = await DownloadKeyFileAsync(Page);
        Assert.Equal(created.File.GetProperty("clientConnectionId").GetString(), rotated.File.GetProperty("clientConnectionId").GetString());
        Assert.Equal(created.File.GetProperty("apiBaseUri").GetString(), rotated.File.GetProperty("apiBaseUri").GetString());
        Assert.NotEqual(created.File.GetProperty("key").GetProperty("kid").GetString(), rotated.File.GetProperty("key").GetProperty("kid").GetString());
        await Page.GetByRole(AriaRole.Button, new() { Name = "Done" }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = $"Retire the old key of {label}" })).ToBeFocusedAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "Retire old key" }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = $"Retire the old key of {label}" })).ToHaveCountAsync(0);
        await Expect(row).ToContainTextAsync("Active");

        await row.GetByRole(AriaRole.Button, new() { Name = $"Actions for {label}" }).ClickAsync();
        await Page.GetByRole(AriaRole.Menuitem, new() { Name = "Revoke" }).ClickAsync();
        var dialog = Page.GetByRole(AriaRole.Alertdialog, new() { Name = $"Revoke {label}?" });
        await Expect(dialog).ToContainTextAsync("Revoking cannot be undone.");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Revoke key" }).ClickAsync();
        await Expect(row).ToContainTextAsync("Revoked");
        await Expect(row.GetByRole(AriaRole.Button, new() { Name = $"Actions for {label}" })).ToHaveCountAsync(0);

        await Page.SetViewportSizeAsync(390, 844);
        await Page.ScreenshotAsync(Shot("keys-mobile"));
        Assert.True(await Page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= window.innerWidth"));
        await Page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
        await Page.GotoAsync("/connect/api");
        await Page.ScreenshotAsync(Shot("api-mobile-dark"));
        await Context.ClearCookiesAsync();
        Assert.Empty(errors);
    }

    [Fact(Explicit = true)]
    public async Task Network_access_key_networks_and_the_page_of_a_refused_network()
    {
        List<string> errors = [];
        Page.PageError += (_, error) => errors.Add(error);
        await LoginAsync(Page);
        await Page.GotoAsync("/settings/network-access");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 1, Name = "Network access" })).ToBeVisibleAsync();
        await Expect(Page.GetByText("Corfedo sees your address as")).ToBeVisibleAsync();
        await Expect(Page.GetByText("Any network.")).ToBeVisibleAsync();
        // A list that leaves out the administrator's own address is refused before saving.
        await Page.GetByRole(AriaRole.Button, new() { Name = "Change allowed networks" }).ClickAsync();
        await Page.GetByRole(AriaRole.Radio, new() { Name = "Only these networks" }).ClickAsync();
        await Page.GetByLabel("Addresses and networks").FillAsync("192.0.2.0/24");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();
        await Expect(Page.GetByText("The list leaves out your address")).ToBeVisibleAsync();
        await Expect(Page.GetByText("this browser stop working from other networks")).ToBeVisibleAsync();
        await Page.ScreenshotAsync(Shot("network-access"));
        await Page.GetByRole(AriaRole.Button, new() { Name = "Cancel" }).ClickAsync();
        await Page.GotoAsync("/settings/client-access");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 2, Name = "SDK and API" })).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 2, Name = "MCP clients" })).ToBeVisibleAsync();
        await Page.ScreenshotAsync(Shot("client-access-sections"));

        // A key with its own list shows it, and the list is changed from the key's menu.
        await Page.GotoAsync("/connect/sdk");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Create API key" }).ClickAsync();
        var label = "Network key " + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await Page.GetByLabel("Label", new() { Exact = true }).FillAsync(label);
        await Page.GetByRole(AriaRole.Button, new() { NameRegex = new Regex("^Access") }).ClickAsync();
        await Page.GetByRole(AriaRole.Radio, new() { Name = "Only these networks" }).ClickAsync();
        await Page.GetByLabel("Addresses and networks").FillAsync("10.0.0.1/8");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Create key" }).ClickAsync();
        await Expect(Page.GetByText("10.0.0.1/8 is not an address or a network")).ToBeVisibleAsync();
        await Page.GetByLabel("Addresses and networks").FillAsync("198.51.100.0/24");
        await Page.ScreenshotAsync(Shot("key-networks-form"));
        await Page.GetByRole(AriaRole.Button, new() { Name = "Create key" }).ClickAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "Done" }).ClickAsync();
        await Page.GotoAsync("/account/connections");
        var row = Page.GetByRole(AriaRole.Table, new() { Name = "API keys" }).GetByRole(AriaRole.Row).Filter(new() { HasText = label });
        await Expect(row).ToContainTextAsync("From 198.51.100.0/24");
        await row.GetByRole(AriaRole.Button, new() { Name = $"Actions for {label}" }).ClickAsync();
        await Page.GetByRole(AriaRole.Menuitem, new() { Name = "Allowed networks" }).ClickAsync();
        var dialog = Page.GetByRole(AriaRole.Dialog, new() { Name = $"Allowed networks of {label}" });
        await Expect(dialog.GetByLabel("Addresses and networks")).ToHaveValueAsync("198.51.100.0/24");
        await Page.ScreenshotAsync(Shot("key-networks-dialog"));
        await dialog.GetByRole(AriaRole.Radio, new() { Name = "Any network the workspace allows" }).ClickAsync();
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();
        await Expect(dialog).ToHaveCountAsync(0);
        await Expect(row).Not.ToContainTextAsync("From 198.51.100.0/24");
        await row.GetByRole(AriaRole.Button, new() { Name = $"Actions for {label}" }).ClickAsync();
        await Page.GetByRole(AriaRole.Menuitem, new() { Name = "Revoke" }).ClickAsync();
        await Page.GetByRole(AriaRole.Alertdialog).GetByRole(AriaRole.Button, new() { Name = "Revoke key" }).ClickAsync();
        await Expect(row).ToContainTextAsync("Revoked");

        // A workspace list without the browser's address replaces the application with its own page instead of returning to sign-in.
        var blocked = Page.GetByRole(AriaRole.Heading, new() { Name = "This network isn’t allowed for this workspace" });
        await SetWorkspaceNetworksAsync(["192.0.2.0/24"]);
        try
        {
            await Corfedo.Testing.Processes.Eventual.UntilAsync(async () =>
            {
                await Page.GotoAsync("/search");
                try { await blocked.WaitForAsync(new() { Timeout = 3_000 }); return true; } catch (TimeoutException) { return false; }
            }, "the network allowlist at the web replicas");
            await Expect(Page.GetByText("Corfedo sees your address as")).ToBeVisibleAsync();
            await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Sign out" })).ToBeVisibleAsync();
            await Page.ScreenshotAsync(Shot("network-refused"));
        }
        finally { await SetWorkspaceNetworksAsync(null); }
        await Corfedo.Testing.Processes.Eventual.UntilAsync(async () =>
        {
            await Page.GetByRole(AriaRole.Button, new() { Name = "Try again" }).ClickAsync();
            // The application shell is back.
            try { await Page.Locator("#main").WaitForAsync(new() { Timeout = 3_000 }); return true; }
            catch (TimeoutException) { return false; }
        }, "the workspace without an allowlist");
        Assert.Empty(errors);
    }

    // Replaces the workspace's network list as the policy operation does, without its self-exclusion check; null removes it.
    private async Task SetWorkspaceNetworksAsync(string[]? networks)
    {
        await using var db = Db();
        var tenant = Workspace.TenantId;
        await db.NetworkPolicies.IgnoreQueryFilters().Where(x => x.TenantId == tenant).ExecuteDeleteAsync();
        if (networks is not null)
            db.NetworkPolicies.Add(new() { TenantId = tenant, AllowedNetworks = networks.Select(System.Net.IPNetwork.Parse).ToArray() });
        var access = await db.TenantAccessStates.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.TenantId == tenant);
        Corfedo.Runtime.Changes.ChangeFeed.Record(db, Corfedo.Data.Entities.System.ChangeKind.TenantAccess, tenant, (string?)null, access.Revision);
        await db.SaveChangesAsync();
    }

    private CorfedoDbContext Db() =>
        new(ProductDatabaseOptions.Create(Environment.Platform.MigratorConnection), new() { Kind = DatabaseAccessKind.System });

    // A provider connection and a profile; the key is never used, because no run starts.
    private async Task<Guid> SeedProfileAsync()
    {
        var tenant = Workspace.TenantId;
        using var encryption = SecretKeyDirectory.Load(Environment.Platform.Local("keys"));
        await using var db = Db();
        var actor = await db.Memberships.IgnoreQueryFilters().Where(x => x.TenantId == tenant && x.Role == MembershipRole.Administrator).Select(x => x.ActorId).FirstAsync();
        var now = DateTimeOffset.UtcNow;
        var connection = new AiProviderConnection
        {
            ProviderConnectionId = Guid.NewGuid(), TenantId = tenant, Name = "Keys " + now.ToUnixTimeMilliseconds(), Settings = new AnthropicProviderSettings(),
            CredentialRef = new SecretStorage(db, encryption).AddTenant(tenant,
                AiProviderCredential.SecretPurpose(AiProviderCredentialKind.ApiKey), AiProviderCredential.Serialize(new AiProviderApiKey { Key = "key" })), CreatedAt = now
        };
        var profile = new AgentProfile { ProfileId = Guid.NewGuid(), TenantId = tenant, Name = "API answers", Availability = AgentProfileAvailability.AllMembers, CreatedAt = now };
        db.AddRange(connection, profile, new AgentProfileVersion
        {
            TenantId = tenant, ProfileId = profile.ProfileId, Version = 1, ProviderConnectionId = connection.ProviderConnectionId, Model = "claude-haiku-5-5",
            CreatedByActorId = actor, CreatedAt = now,
            Settings = new()
            {
                Tools = [], ModelCallBudget = 10, ToolCallsPerResponse = 4, OutputTokensPerCall = 1024, RunDeadlineSeconds = 900, MaximumDepth = 0,
                MaximumFanOut = 0, ContextThresholdPercent = 50
            }
        });
        await db.SaveChangesAsync();
        return profile.ProfileId;
    }

    // Other tests of the shared workspace see no profile and the agent off for the API.
    private async Task RemoveProfileAsync(Guid profile)
    {
        await using var db = Db();
        await db.AiTenantSettings.IgnoreQueryFilters().Where(x => x.TenantId == Workspace.TenantId)
            .ExecuteUpdateAsync(x => x.SetProperty(s => s.ApiAgentEnabled, false).SetProperty(s => s.ApiAgentProfileId, (Guid?)null).SetProperty(s => s.Revision, s => s.Revision + 1));
        await db.AgentProfiles.IgnoreQueryFilters().Where(x => x.ProfileId == profile).ExecuteUpdateAsync(x => x.SetProperty(p => p.IsDeleted, true));
    }
}
