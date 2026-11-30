using System.Text.RegularExpressions;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Execution;
using Corfedo.Features.Integrations.Slack;
using Corfedo.Features.Integrations.Teams;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using Group = Corfedo.Data.Entities.Identity.Group;
using static Microsoft.Playwright.Assertions;
using Corfedo.Testing.Integrations;

namespace Corfedo.Channel.Web.Tests.Browser;

/// <summary>The integration settings pages against seeded Slack and Teams apps, their installations, a link, questions and an approval request.</summary>
[Collection(BrowserCollection.Name)]
[Trait("Category", "Browser")]
public sealed class IntegrationsTests(BrowserEnvironment environment) : BrowserTest<BrowserEnvironment>(environment)
{
    private PageScreenshotOptions Shot(string name) => new() { Path = Screenshot("integrations-" + name), FullPage = true };

    [Fact(Explicit = true)]
    public async Task Integration_and_app_pages_show_their_state_and_confirm_what_stops_answers()
    {
        List<string> errors = [];
        Page.PageError += (_, error) => errors.Add(error);
        var seed = await SeedAsync();
        await LoginAsync(Page);

        await Page.GotoAsync("/settings/integrations");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 1, Name = "Integrations" })).ToBeVisibleAsync();
        // Each integration names the provider, then its workspace; an own app no integration uses waits under Not connected yet.
        var integrations = Page.GetByRole(AriaRole.Table, new() { Name = "Integrations", Exact = true });
        await Expect(integrations.GetByRole(AriaRole.Link, new() { Name = "Slack " + seed.Workspace, Exact = true })).ToBeVisibleAsync();
        // An installation granted fewer scopes than the app needs shows that as its state.
        await Expect(integrations.GetByText("Permissions out of date")).ToBeVisibleAsync();
        var unconnected = Page.GetByRole(AriaRole.Table, new() { Name = "Not connected yet" });
        await Expect(unconnected.GetByRole(AriaRole.Row, new() { Name = "Behind the firewall" }).GetByText("Setup not finished")).ToBeVisibleAsync();
        // The row of an app no integration used names its next step, and its menu removes the app.
        await Expect(unconnected.GetByRole(AriaRole.Link, new() { Name = "Continue setup: Behind the firewall", Exact = true })).ToBeVisibleAsync();
        await unconnected.GetByRole(AriaRole.Button, new() { Name = "More actions for Behind the firewall", Exact = true }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Menuitem, new() { Name = "Remove app", Exact = true })).ToBeVisibleAsync();
        await Page.Keyboard.PressAsync("Escape");
        // With integrations listed, the ones to set up are behind Add integration.
        await Expect(Page.GetByRole(AriaRole.Navigation, new() { Name = "Available integrations" })).ToHaveCountAsync(0);
        await Page.ScreenshotAsync(Shot("list"));

        // Slack's tile continues at the ready app: adding it to a Slack workspace.
        await Page.GetByRole(AriaRole.Link, new() { Name = "Add integration" }).ClickAsync();
        await Page.GetByRole(AriaRole.Navigation, new() { Name = "Available integrations" }).GetByRole(AriaRole.Link, new() { Name = "Slack" }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 1, Name = "Add to a Slack workspace" })).ToBeVisibleAsync();
        // The page names the app it adds, also when it is the only ready app; the paragraph under the app ends in the link to setting up another.
        var add = Page.GetByRole(AriaRole.Form, new() { Name = "Add to a Slack workspace" });
        await Expect(add.GetByText("Corfedo", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(add.GetByRole(AriaRole.Link, new() { Name = "set up another app", Exact = true })).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Continue in Slack" })).ToBeVisibleAsync();
        await Page.ScreenshotAsync(Shot("add"));

        // The integration page names who gets answers under the group-restricted profile.
        await Page.GotoAsync($"/settings/integrations/{seed.Installation}");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 1, Name = seed.Workspace })).ToBeVisibleAsync();
        // How people ask names the app, without the mention while no channel is answered; Details labels Slack's ID for the workspace.
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 2, Name = "How people ask", Exact = true })).ToBeVisibleAsync();
        await Expect(Page.GetByText("People message Corfedo in Slack. The first time they ask, they link their Slack account.")).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Term).Filter(new() { HasText = "Workspace ID" })).ToBeVisibleAsync();
        await Expect(Page.GetByText("Only members of Support get answers.")).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 2, Name = "Answers", Exact = true })).ToBeVisibleAsync();
        await Expect(Page.GetByText("Direct messages only")).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Link, new() { Name = "App settings" })).ToBeVisibleAsync();
        // The questions of the last 30 days list questions only, a reply sent with its reason.
        var questions = Page.GetByRole(AriaRole.Table, new() { Name = "Questions in the last 30 days" });
        await Expect(questions.GetByRole(AriaRole.Row)).ToHaveCountAsync(3);
        // Every status is a badge, an expected outcome too.
        await Expect(questions.Locator("[data-slot=badge]", new() { HasText = "Reply sent" })).ToBeVisibleAsync();
        await Expect(questions.GetByText("Asked to link their account")).ToBeVisibleAsync();
        await Expect(questions.GetByRole(AriaRole.Cell, new() { Name = "Received", Exact = true })).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Table, new() { Name = "Linked accounts" }).GetByText("ada")).ToBeVisibleAsync();
        // The installation was granted fewer scopes than the app needs; reconnecting grants them, for the tenant's own app too.
        await Expect(Page.GetByText("Slack permissions are out of date.")).ToBeVisibleAsync();
        await Expect(Page.GetByText("Reconnect to grant what Corfedo now needs.", new() { Exact = false })).ToBeVisibleAsync();
        await Page.ScreenshotAsync(Shot("integration"));
        await Page.GetByRole(AriaRole.Button, new() { Name = "More actions for " + seed.Workspace }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Menuitem, new() { Name = "Reconnect" })).ToBeVisibleAsync();
        await Page.Keyboard.PressAsync("Escape");

        // Channels are chosen from Slack's list, which needs the bot token this installation lacks; every channel the app is in needs no list.
        await Page.GetByRole(AriaRole.Button, new() { Name = "Change where it answers" }).ClickAsync();
        var channels = Page.GetByRole(AriaRole.Dialog);
        await Expect(channels.GetByRole(AriaRole.Radio, new() { Name = "No channels", Exact = true })).ToBeCheckedAsync();
        await channels.GetByRole(AriaRole.Radio, new() { Name = "Only the channels you choose", Exact = true }).ClickAsync();
        await Expect(channels.GetByText("Channels can be listed only while the integration is active", new() { Exact = false })).ToBeVisibleAsync();
        await Page.ScreenshotAsync(Shot("channels"));
        // The option's name includes the line under it.
        await channels.GetByRole(AriaRole.Radio, new() { Name = "Every channel the app is in" }).ClickAsync();
        await channels.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();
        // "Saved" shows beside the setting's name, so the new value stands alone in its place.
        await Expect(Page.GetByRole(AriaRole.Term).Filter(new() { HasText = "Answers in" }).GetByRole(AriaRole.Status)).ToHaveTextAsync("Saved");
        await Expect(Page.GetByRole(AriaRole.Definition).Filter(new() { HasText = "every channel the app is in" }))
            .ToHaveTextAsync("Direct messages and every channel the app is in");

        await using (var db = Db())
            await db.AgentProfiles.IgnoreQueryFilters().Where(x => x.ProfileId == seed.Profile).ExecuteUpdateAsync(x => x.SetProperty(p => p.IsDeleted, true),
                TestContext.Current.CancellationToken);
        await Page.ReloadAsync();
        await Expect(Page.GetByText("This profile was deleted. Choose another. Until then, Corfedo can’t answer.")).ToBeVisibleAsync();

        // Suspending is in the menu and confirms what stops, naming the Slack workspace.
        await Page.GetByRole(AriaRole.Button, new() { Name = "More actions for " + seed.Workspace }).ClickAsync();
        await Page.GetByRole(AriaRole.Menuitem, new() { Name = "Suspend", Exact = true }).ClickAsync();
        var suspend = Page.GetByRole(AriaRole.Alertdialog);
        await Expect(suspend.GetByText($"People in the Slack workspace {seed.Workspace} get no answers until you resume it. Answers in progress stop."))
            .ToBeVisibleAsync();
        await suspend.GetByRole(AriaRole.Button, new() { Name = "Suspend", Exact = true }).ClickAsync();
        await Expect(Page.GetByText("People get no answers until it is resumed.")).ToBeVisibleAsync();

        // Removing takes the workspace's name, and the removed integration offers to add it again.
        await Page.GetByRole(AriaRole.Button, new() { Name = "More actions for " + seed.Workspace }).ClickAsync();
        await Page.GetByRole(AriaRole.Menuitem, new() { Name = "Remove", Exact = true }).ClickAsync();
        var remove = Page.GetByRole(AriaRole.Alertdialog);
        await Expect(remove.GetByText("The one linked account is removed.", new() { Exact = false })).ToBeVisibleAsync();
        var confirm = remove.GetByRole(AriaRole.Button, new() { Name = "Remove", Exact = true });
        await Expect(confirm).ToBeDisabledAsync();
        await remove.GetByLabel(new Regex("^Type .* to confirm$")).FillAsync(seed.Workspace);
        await confirm.ClickAsync();
        await Expect(Page.GetByText("Its linked accounts were removed.")).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Linked accounts" })).ToHaveCountAsync(0);
        await Expect(Page.GetByRole(AriaRole.Link, new() { Name = "Add again" })).ToBeVisibleAsync();

        // Removed integrations leave the integrations and are listed apart.
        await Page.GotoAsync("/settings/integrations");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 1, Name = "Integrations" })).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Table, new() { Name = "Removed integrations" }).GetByRole(AriaRole.Link,
            new() { Name = "Slack " + seed.Workspace, Exact = true })).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Table, new() { Name = "Integrations", Exact = true }).GetByRole(AriaRole.Link,
            new() { Name = "Slack " + seed.Workspace, Exact = true })).ToHaveCountAsync(0);
        await Page.ScreenshotAsync(Shot("list-removed"));

        // An app that an integration used, a removed one too, shows its settings and where it is used; used nowhere now, adding it is the
        // page's action, and the app cannot be removed.
        await Page.GotoAsync($"/settings/integrations/slack/apps/{seed.ReadyApp}");
        foreach (var section in new[] { "Used in", "Connection", "Values for Slack", "Credentials" })
            await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 2, Name = section })).ToBeVisibleAsync();
        await Expect(Page.GetByText("Not added to a Slack workspace yet.")).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Link, new() { Name = "Add to a Slack workspace" })).ToBeVisibleAsync();
        await Expect(Page.GetByText("Not verified yet.", new() { Exact = false })).ToBeVisibleAsync();
        // The manifest is shown on request.
        await Expect(Page.GetByText("manifest.json")).ToHaveCountAsync(0);
        await Page.ScreenshotAsync(Shot("app-ready"));
        await Page.GetByRole(AriaRole.Button, new() { Name = "Show", Exact = true }).ClickAsync();
        await Expect(Page.GetByText("manifest.json")).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "More actions for Corfedo", Exact = true }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Menuitem, new() { Name = "Disable" })).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Menuitem, new() { Name = "Remove app" })).ToHaveCountAsync(0);
        await Page.Keyboard.PressAsync("Escape");

        // An app no integration used shows its setup steps, numbered on from the two steps of the setup page.
        await Page.GotoAsync($"/settings/integrations/slack/apps/{seed.DraftApp}");
        await Expect(Page.GetByText("Setup not finished")).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 2 })).ToHaveTextAsync(
            ["Done: 1. Choose how Slack reaches Corfedo", "Done: 2. Name the app", "3. Create the app in Slack", "4. Enter the app’s credentials",
                "5. Add to a Slack workspace"]);
        await Page.ScreenshotAsync(Shot("app-draft"));

        // Setting up Slack saves the app and opens its steps.
        await Page.GotoAsync("/settings/integrations/slack/apps/new");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 1, Name = "Set up Slack" })).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Radio, new() { Name = "Socket Mode" }).ClickAsync();
        await Page.GetByLabel("Name", new() { Exact = true }).FillAsync("Corfedo Ops");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Continue" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex("/settings/integrations/slack/apps/[0-9a-f-]{36}$"));
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 1, Name = "Corfedo Ops" })).ToBeVisibleAsync();

        // An app no integration used is removed from its menu.
        await Page.GetByRole(AriaRole.Button, new() { Name = "More actions for Corfedo Ops" }).ClickAsync();
        await Page.GetByRole(AriaRole.Menuitem, new() { Name = "Remove app" }).ClickAsync();
        await Page.GetByRole(AriaRole.Alertdialog).GetByRole(AriaRole.Button, new() { Name = "Remove app" }).ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex("/settings/integrations$"));
        await Expect(Page.GetByRole(AriaRole.Table, new() { Name = "Not connected yet" }).GetByText("Corfedo Ops")).ToHaveCountAsync(0);

        // Adding to a Slack workspace hands over to Slack only at its last step.
        await Page.GotoAsync($"/settings/integrations/slack/apps/{seed.ReadyApp}/install");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 1, Name = "Add to a Slack workspace" })).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 2 })).ToHaveTextAsync(
            ["1. Choose the profile", "2. Choose the repositories", "3. Choose the Slack workspace"]);
        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Continue in Slack" })).ToBeVisibleAsync();
        // The seeded profile was deleted above, so the loaded step offers to create one.
        await Expect(Page.GetByText("No profile yet.")).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Continue in Slack" })).ToBeDisabledAsync();
        await Page.ScreenshotAsync(Shot("install"));

        await Page.SetViewportSizeAsync(390, 844);
        await Page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
        foreach (var (path, name) in new[] { ($"/settings/integrations/{seed.Installation}", "integration-mobile-dark"),
                     ($"/settings/integrations/slack/apps/{seed.DraftApp}", "app-draft-mobile-dark"), ("/settings/integrations", "list-mobile-dark"),
                     ($"/settings/integrations/slack/apps/{seed.ReadyApp}", "app-ready-mobile-dark") })
        {
            await Page.GotoAsync(path);
            await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 1 })).ToBeVisibleAsync();
            await Page.ScreenshotAsync(Shot(name));
            Assert.True(await Page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= window.innerWidth"), name);
        }
        Assert.Empty(errors);
    }

    [Fact(Explicit = true)]
    public async Task A_teams_installation_names_only_teams_its_own_app_connects_one_organization_and_a_forwarded_approval_request_can_be_cancelled()
    {
        List<string> errors = [];
        Page.PageError += (_, error) => errors.Add(error);
        var seed = await SeedTeamsAsync();
        await LoginAsync(Page);

        // The shared sections name Teams as where people ask; Teams' part names the organization, the Teams app, the tenant ID and Corfedo's
        // and the run's failures.
        await Page.GotoAsync($"/settings/integrations/{seed.Installation}");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 1, Name = seed.Tenant })).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 2, Name = "How people ask", Exact = true })).ToBeVisibleAsync();
        await Expect(Page.GetByText($"People find {seed.AppName} in the Teams app store and message it. The first time they ask, they link their Teams account."))
            .ToBeVisibleAsync();
        await Expect(Page.GetByText("The repositories Corfedo may use for answers in Teams. People only get what they can read themselves.")).ToBeVisibleAsync();
        await Expect(Page.GetByText("Teams app", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Term).Filter(new() { HasText = "Tenant ID" })).ToBeVisibleAsync();
        var questions = Page.GetByRole(AriaRole.Table, new() { Name = "Questions in the last 30 days" });
        await Expect(questions.GetByText("Corfedo can’t send answers to Microsoft Teams.", new() { Exact = false })).ToBeVisibleAsync();
        // A failure that names the AI provider ends with the link to the AI providers.
        var failed = questions.GetByRole(AriaRole.Row).Filter(new() { HasText = "The run failed" });
        await Expect(failed.GetByRole(AriaRole.Cell).Filter(new() { HasText = "The run failed" })).ToHaveTextAsync(
            new Regex(@"^The run failed\. The AI provider rejected the connection’s credentials\.\s*AI providers$"));
        await Expect(failed.GetByRole(AriaRole.Link, new() { Name = "AI providers", Exact = true })).ToHaveAttributeAsync("href", "/settings/ai/providers");
        var replied = questions.GetByRole(AriaRole.Row).Filter(new() { Has = Page.Locator("[data-slot=badge]", new() { HasText = "Reply sent" }) });
        await Expect(replied).ToBeVisibleAsync();
        await Expect(Page.GetByText("Slack", new() { Exact = false })).ToHaveCountAsync(0);
        // A question with a run links to the run's trace for someone who sees every run's trace, which the workspace's Every run level
        // decides; the other tests of the shared workspace see the default level.
        await Expect(questions.GetByRole(AriaRole.Link, new() { Name = "View trace" })).ToHaveCountAsync(0);
        await SetEveryRunTracesAsync(AgentTraceLevels.Structure);
        try
        {
            await Page.ReloadAsync();
            await Expect(failed.GetByRole(AriaRole.Link, new() { Name = "View trace", Exact = true }))
                .ToHaveAttributeAsync("href", $"/settings/traces/{seed.FailedRun}");
            await Expect(replied).ToBeVisibleAsync();
            await Expect(replied.GetByRole(AriaRole.Link, new() { Name = "View trace" })).ToHaveCountAsync(0);
        }
        finally { await SetEveryRunTracesAsync(AgentTraceLevels.None); }
        // Teams' own setting is in Answers, and the linked accounts name the Teams account.
        await Expect(Page.GetByRole(AriaRole.Switch, new() { Name = "Answer in threads in personal chats" })).ToBeCheckedAsync();
        await Expect(Page.GetByText("Each question and its follow-ups stay together in their own thread.")).ToBeVisibleAsync();
        await Expect(Page.GetByText("1 Teams account is linked.")).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Table, new() { Name = "Linked accounts" }).GetByText("Alex Tester")).ToBeVisibleAsync();
        await Page.ScreenshotAsync(Shot("teams-installation"));

        // The channel choice says what Teams needs, and the channels are picked inside their option, before the option that follows it.
        await Page.GetByRole(AriaRole.Button, new() { Name = "Change where it answers" }).ClickAsync();
        var channels = Page.GetByRole(AriaRole.Dialog);
        await Expect(channels.GetByText("To answer in a team, add the app to it in Teams.", new() { Exact = false })).ToBeVisibleAsync();
        var (chosen, every) = (channels.GetByRole(AriaRole.Radio, new() { Name = "Only the channels you choose" }),
            channels.GetByRole(AriaRole.Radio, new() { Name = "Every channel the app is in" }));
        await chosen.ClickAsync();
        var picker = channels.GetByRole(AriaRole.Group, new() { Name = "Channels", Exact = true });
        await Expect(picker.GetByRole(AriaRole.Button, new() { Name = "Add channels" })).ToBeVisibleAsync();
        Assert.True(await picker.EvaluateAsync<bool>(
            "(picker, [chosen, every]) => [chosen.compareDocumentPosition(picker), picker.compareDocumentPosition(every)].every(x => x & Node.DOCUMENT_POSITION_FOLLOWING)",
            new[] { await chosen.ElementHandleAsync(), await every.ElementHandleAsync() }));
        // The channel search opens under the button, inside the dialog, and Escape closes the search alone.
        await picker.GetByRole(AriaRole.Button, new() { Name = "Add channels" }).ClickAsync();
        await Expect(picker.GetByRole(AriaRole.Combobox)).ToBeFocusedAsync();
        await Page.ScreenshotAsync(Shot("teams-channels"));
        await Page.Keyboard.PressAsync("Escape");
        await Expect(picker.GetByRole(AriaRole.Combobox)).ToHaveCountAsync(0);
        await Expect(picker.GetByRole(AriaRole.Button, new() { Name = "Add channels" })).ToBeFocusedAsync();
        await Expect(channels).ToBeVisibleAsync();
        await Page.Keyboard.PressAsync("Escape");

        // The list names the integration by its provider and organization; the waiting approval request stands under Not connected yet.
        await Page.GotoAsync("/settings/integrations");
        await Expect(Page.GetByRole(AriaRole.Table, new() { Name = "Integrations" }).GetByRole(AriaRole.Link, new() { Name = $"Microsoft Teams {seed.Tenant}" }))
            .ToHaveAttributeAsync("href", $"/settings/integrations/{seed.Installation}");
        var request = Page.GetByRole(AriaRole.Table, new() { Name = "Not connected yet" }).GetByRole(AriaRole.Row).Filter(new() { HasText = "Customer" });
        await Expect(request.GetByText("Waiting for approval")).ToBeVisibleAsync();
        await Expect(request.GetByRole(AriaRole.Link, new() { Name = "Open request: Customer" }))
            .ToHaveAttributeAsync("href", $"/settings/integrations/teams/requests/{seed.Binding}");

        // An app the workspace registered connects one Microsoft organization: with it in use, the tile sets up another app, the app page
        // offers no second organization, and its add address shows the integration that uses it instead of the form.
        await Page.GotoAsync("/settings/integrations/new");
        await Page.GetByRole(AriaRole.Navigation, new() { Name = "Available integrations" }).GetByRole(AriaRole.Link, new() { Name = "Microsoft Teams" }).ClickAsync();
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 1, Name = "Set up Microsoft Teams" })).ToBeVisibleAsync();
        await Page.GotoAsync($"/settings/integrations/teams/apps/{seed.App}");
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 1, Name = seed.AppName })).ToBeVisibleAsync();
        await Expect(Page.GetByText("An app you register connects one Microsoft organization. To connect another, set up another app.")).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Link, new() { Name = "Add to another Microsoft organization" })).ToHaveCountAsync(0);
        // The connection shows the latest check of the app's credentials with Microsoft.
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Level = 2, Name = "Connection" })).ToBeVisibleAsync();
        await Expect(Page.GetByText("Credentials accepted", new() { Exact = false })).ToBeVisibleAsync();
        await Page.ScreenshotAsync(Shot("teams-app-in-use"));
        await Page.GotoAsync($"/settings/integrations/teams/apps/{seed.App}/install");
        await Expect(Page.GetByText($"{seed.AppName} is connected to {seed.Tenant}. An app you register connects one Microsoft organization. "
            + "To connect another, set up another app.")).ToBeVisibleAsync();
        await Expect(Page.GetByRole(AriaRole.Link, new() { Name = seed.Tenant, Exact = true })).ToHaveAttributeAsync("href", $"/settings/integrations/{seed.Installation}");
        await Expect(Page.GetByRole(AriaRole.Form, new() { Name = "Add to Microsoft Teams" })).ToHaveCountAsync(0);

        // A forwarded approval request is cancelled from its page, after its confirmation.
        await Page.GotoAsync($"/settings/integrations/teams/requests/{seed.Binding}");
        await Expect(Page.GetByText("Send this link to a Microsoft administrator", new() { Exact = false })).ToBeVisibleAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "Cancel request" }).ClickAsync();
        var cancel = Page.GetByRole(AriaRole.Alertdialog);
        await Expect(cancel.GetByText("The link stops working. Nothing is added.")).ToBeVisibleAsync();
        await cancel.GetByRole(AriaRole.Button, new() { Name = "Cancel request" }).ClickAsync();
        await Expect(Page.GetByText("You cancelled this request.")).ToBeVisibleAsync();
        Assert.Empty(errors);
    }

    private sealed record Seeded(Guid Installation, string Workspace, Guid Profile, Guid ReadyApp, Guid DraftApp);

    private sealed record TeamsSeeded(Guid Installation, string Tenant, Guid App, string AppName, Guid FailedRun, Guid Binding);

    /// <summary>
    /// A ready Teams app of the workspace with a client secret Microsoft accepted and an installation in a Microsoft tenant with one linked
    /// account, three questions (a link prompt sent, a delivery Corfedo could not send and a run that failed), and a forwarded approval request
    /// of the app waiting for approval.
    /// </summary>
    private async Task<TeamsSeeded> SeedTeamsAsync()
    {
        var tenant = Workspace.TenantId;
        var name = "Contoso " + Guid.NewGuid().ToString("N")[..6];
        using var encryption = SecretKeyDirectory.Load(Environment.Platform.Local("keys"));
        await using var db = Db();
        var developer = await db.Memberships.IgnoreQueryFilters().Where(x => x.TenantId == tenant && x.Role == MembershipRole.Administrator)
            .Select(x => x.ActorId).FirstAsync();
        var now = DateTimeOffset.UtcNow;
        var app = new IntegrationApp
        {
            AppId = Guid.NewGuid(), Provider = IntegrationProvider.Teams, TenantId = tenant, Name = "Corfedo Lab", State = IntegrationAppState.Ready, CreatedAt = now
        };
        var installation = new IntegrationInstallation
        {
            InstallationId = Guid.NewGuid(), TenantId = tenant, Provider = IntegrationProvider.Teams, AppId = app.AppId, ExternalWorkspaceId = Guid.NewGuid().ToString("D"),
            ExternalWorkspaceName = name, BotUserId = "28:" + Guid.NewGuid().ToString("D"), State = IntegrationInstallationState.Active, InstalledByActorId = developer,
            InstalledAt = now
        };
        IntegrationInboundRecord Request(TimeSpan age) => new()
        {
            InboundId = Guid.NewGuid(), AppId = app.AppId, Provider = IntegrationProvider.Teams, Kind = IntegrationInboundKind.Activity,
            DeduplicationKey = Guid.NewGuid().ToString("N"), TenantId = tenant, InstallationId = installation.InstallationId,
            Question = IntegrationQuestionSource.DirectMessage, ReceivedAt = now - age
        };
        IntegrationDelivery Delivery(IntegrationInboundRecord request) => new()
        {
            RunId = Guid.NewGuid(), TenantId = tenant, InstallationId = installation.InstallationId, InboundId = request.InboundId, ActorId = developer,
            ConversationId = Guid.NewGuid(), ExternalChannelId = "a:" + Guid.NewGuid().ToString("N"), Revision = 1, CreatedAt = now, UpdatedAt = now
        };
        var (replied, unsent, failed) = (Request(TimeSpan.FromMinutes(3)), Request(TimeSpan.FromMinutes(2)), Request(TimeSpan.FromMinutes(1)));
        var unsentDelivery = Delivery(unsent);
        (unsentDelivery.State, unsentDelivery.Attempts, unsentDelivery.LastErrorCode, unsentDelivery.LastFailedAt) =
            (IntegrationDeliveryState.Failed, 1, "provider_unavailable", now);
        var failedDelivery = Delivery(failed);
        (failedDelivery.State, failedDelivery.Answered, failedDelivery.RunEnding, failedDelivery.RunFailure) =
            (IntegrationDeliveryState.Delivered, false, IntegrationRunEnding.Failed, "provider_authentication");
        var binding = Guid.NewGuid();
        var credential = new SecretStorage(db, encryption).AddTenant(tenant, TeamsCredentials.ClientSecretPurpose, "client-secret"u8);
        db.IntegrationApps.Add(app);
        db.TeamsApps.Add(new TeamsApp
        {
            AppId = app.AppId, TenantId = tenant, Audience = TeamsAppAudience.SingleOrganization, ApplicationId = Guid.NewGuid(), HomeTenantId = Guid.NewGuid(),
            // Channels are listed only for an app with a credential; with the app in no team, nothing is asked of Microsoft.
            CredentialKind = TeamsCredentialKind.Secret, CredentialSecretId = credential
        });
        db.AddRange(installation, replied, unsent, failed, unsentDelivery, failedDelivery,
            new IntegrationAppCheck { AppId = app.AppId, CredentialId = credential, SucceededAt = now.AddMinutes(-5) },
            new IntegrationAccountLink
            {
                LinkId = Guid.NewGuid(), TenantId = tenant, InstallationId = installation.InstallationId, ExternalUserId = Guid.NewGuid().ToString("D"),
                ExternalDisplayName = "Alex Tester", ActorId = developer, CreatedAt = now
            },
            new IntegrationInboundReply { InboundId = replied.InboundId, TenantId = tenant, CreatedAt = now },
            new IntegrationPendingInstall
            {
                PendingId = binding, TenantId = tenant, ActorId = developer, SessionId = Guid.NewGuid(), AppId = app.AppId, CreatedAt = now,
                ExpiresAt = now + TeamsPendingBinding.ForwardedLifetime
            },
            new TeamsPendingBinding { PendingId = binding, TenantId = tenant, TenantName = "Customer", Forwarded = true });
        await db.SaveChangesAsync();
        return new(installation.InstallationId, name, app.AppId, app.Name, failedDelivery.RunId, binding);
    }

    private CorfedoDbContext Db() =>
        new(ProductDatabaseOptions.Create(Environment.Platform.MigratorConnection), new() { Kind = DatabaseAccessKind.System });

    /// <summary>Sets what the workspace's administrators see of every run; a workspace without stored AI settings gets the row.</summary>
    private async Task SetEveryRunTracesAsync(AgentTraceLevels levels)
    {
        await using var db = Db();
        if (await db.AiTenantSettings.IgnoreQueryFilters().Where(x => x.TenantId == Workspace.TenantId).ExecuteUpdateAsync(
                x => x.SetProperty(s => s.EveryRunTraces, levels).SetProperty(s => s.Revision, s => s.Revision + 1), TestContext.Current.CancellationToken) > 0) return;
        db.AiTenantSettings.Add(new() { TenantId = Workspace.TenantId, Revision = 1, EveryRunTraces = levels });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A ready HTTP app with an installation whose profile only the Support group may use, one linked account and two requests from Slack
    /// (one answered privately), and a draft Socket Mode app without credentials.
    /// </summary>
    private async Task<Seeded> SeedAsync()
    {
        var tenant = Workspace.TenantId;
        var workspace = "Acme " + Guid.NewGuid().ToString("N")[..6];
        using var encryption = SecretKeyDirectory.Load(Environment.Platform.Local("keys"));
        await using var db = Db();
        var secrets = new SecretStorage(db, encryption);
        var developer = await db.Memberships.IgnoreQueryFilters().Where(x => x.TenantId == tenant && x.Role == MembershipRole.Administrator)
            .Select(x => x.ActorId).FirstAsync();
        var group = new Group { GroupId = Guid.NewGuid(), TenantId = tenant, Name = "Support" };
        var profile = new AgentProfile { ProfileId = Guid.NewGuid(), TenantId = tenant, Name = "Support answers", Availability = AgentProfileAvailability.Groups,
            CreatedAt = DateTimeOffset.UtcNow };
        var ready = new SlackApp
        {
            AppId = Guid.NewGuid(), TenantId = tenant, Ingress = SlackAppIngress.Http,
            SlackAppId = "A" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant(), ClientId = "1.2",
            ClientSecretId = secrets.AddTenant(tenant, SlackAppHandlers.ClientSecretPurpose, "client-secret"u8),
            SigningSecretId = secrets.AddVerification(tenant, SlackAppHandlers.SigningSecretPurpose, "0123456789abcdef0123456789abcdef"u8)
        };
        var draft = new SlackApp { AppId = Guid.NewGuid(), TenantId = tenant, Ingress = SlackAppIngress.Socket };
        db.AddSlackApp(ready, state: IntegrationAppState.Ready);
        db.AddSlackApp(draft, "Behind the firewall");
        var installation = new IntegrationInstallation
        {
            InstallationId = Guid.NewGuid(), TenantId = tenant, Provider = IntegrationProvider.Slack, AppId = ready.AppId,
            ExternalWorkspaceId = "T" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant(), ExternalWorkspaceName = workspace, BotUserId = "U0BOT",
            Scopes = ["chat:write", "im:history"], ProfileId = profile.ProfileId, State = IntegrationInstallationState.Active, InstalledByActorId = developer,
            InstalledAt = DateTimeOffset.UtcNow
        };
        var now = DateTimeOffset.UtcNow;
        IntegrationInboundRecord Request(string key, TimeSpan age, IntegrationQuestionSource? question = IntegrationQuestionSource.DirectMessage) => new()
        {
            InboundId = Guid.NewGuid(), AppId = ready.AppId, Provider = IntegrationProvider.Slack, Kind = IntegrationInboundKind.Event, DeduplicationKey = key, TenantId = tenant,
            InstallationId = installation.InstallationId, Question = question, ReceivedAt = now - age
        };
        var replied = Request("Ev-replied", TimeSpan.FromMinutes(2));
        db.AddRange(group, profile, new AgentProfileGroup { TenantId = tenant, ProfileId = profile.ProfileId, GroupId = group.GroupId }, installation,
            new IntegrationAccountLink { LinkId = Guid.NewGuid(), TenantId = tenant, InstallationId = installation.InstallationId, ExternalUserId = "U0ADA",
                ExternalDisplayName = "ada", ActorId = developer, CreatedAt = now },
            replied, Request("Ev-new", TimeSpan.FromMinutes(1)), Request("Ev-thread", TimeSpan.FromSeconds(30), null), new IntegrationInboundReply { InboundId = replied.InboundId, TenantId = tenant, CreatedAt = now });
        await db.SaveChangesAsync();
        return new(installation.InstallationId, workspace, profile.ProfileId, ready.AppId, draft.AppId);
    }
}
