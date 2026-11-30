using System.Text.Json;
using System.Text.Json.Nodes;
using Corfedo.Contracts.Hosting;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Ingress;
using Corfedo.Runtime.Hosting;

namespace Corfedo.Features.Integrations.Slack;

/// <summary>
/// The addresses Slack calls for an app. Slack returns browsers only to redirect URLs registered in the app, so a tenant app's install and
/// link callbacks are on its workspace's origin. A deployment app serves every workspace: in a multi-tenant deployment its callbacks are on
/// the finder origin, and the OAuth state is the workspace slug, a dot and the attempt's ID, from which the finder forwards the browser to the
/// same path on that workspace's origin with the attempt's ID alone (<see cref="Forward"/>).
/// </summary>
public static class SlackAddresses
{
    public const string RequestPathPrefix = "/webhooks/slack/";
    public const string InstallCallbackPath = "/integrations/slack/install/callback";

    /// <summary>The events, interactivity and slash command request URL of an app: the app ID selects its signing secret.</summary>
    public static Uri Request(Uri origin, Guid appId) => new(origin, RequestPathPrefix + appId.ToString("N"));
    public static Uri InstallCallback(Uri origin) => new(origin, InstallCallbackPath);

    /// <summary>The origin of an app's install and link callbacks for a workspace.</summary>
    public static Uri CallbackOrigin(HostingOptions hosting, string slug, bool deploymentApp) =>
        Shared(hosting, deploymentApp) ? hosting.FinderOrigin! : hosting.WorkspaceOrigin(slug);

    /// <summary>The OAuth state of an install or link attempt of a workspace.</summary>
    public static string State(HostingOptions hosting, string slug, bool deploymentApp, string attempt) =>
        CallbackForwarding.State(Shared(hosting, deploymentApp), slug, attempt);

    /// <summary>
    /// Where the finder sends a browser that Slack returned to the install callback with this query: the same path on the workspace origin the
    /// state names, with the state reduced to the attempt's ID. Null when the state names no workspace.
    /// </summary>
    public static Uri? ForwardInstall(IWorkspaceOrigins workspaces, IEnumerable<KeyValuePair<string, string>> query) =>
        CallbackForwarding.Forward(workspaces, InstallCallbackPath, query);

    private static bool Shared(HostingOptions hosting, bool deploymentApp) => deploymentApp && hosting.Mode == HostingMode.MultiTenant;
}

/// <summary>
/// The manifest a tenant administrator creates a Slack app from (https://docs.slack.dev/reference/app-manifest): an agent with the bot
/// scopes and events the integration uses, the Messages tab, interactivity, the install and link redirect URLs, and the request URLs for
/// HTTP ingress or Socket Mode. Organisation-wide deployment and token rotation are off.
/// </summary>
public static class SlackManifest
{
    /// <summary>The bot scopes of each use of the bot token, and of the events requests arrive as; <see cref="BotScopes"/> is their union.</summary>
    public static readonly IReadOnlyList<string> SuggestedPromptScopes = ["assistant:write"], ReplyScopes = ["chat:write"],
        EventScopes = ["im:history", "app_mentions:read"], AnswerScopes = ["chat:write", "files:write"], LinkPromptScopes = ["chat:write", "users:read"],
        ChannelListScopes = ["channels:read", "groups:read"];
    public static readonly IReadOnlyList<string> BotScopes =
        [.. new[] { SuggestedPromptScopes, ReplyScopes, EventScopes, AnswerScopes, LinkPromptScopes, ChannelListScopes }.SelectMany(x => x).Distinct()];
    public static readonly IReadOnlyList<string> BotEvents =
    [
        "message.im", "app_mention", "app_home_opened", "app_context_changed", "agent_session_stopped", "app_uninstalled", "tokens_revoked"
    ];
    public const string AgentDescription = "Answers questions about your organisation's code with the access of the person who asks.";

    public static string Create(string name, SlackAppIngress ingress, Uri origin, Guid appId)
    {
        var socket = ingress == SlackAppIngress.Socket;
        var request = SlackAddresses.Request(origin, appId).AbsoluteUri;
        var events = new JsonObject { ["bot_events"] = new JsonArray([.. BotEvents.Select(x => JsonValue.Create(x))]) };
        var interactivity = new JsonObject { ["is_enabled"] = true };
        if (!socket)
        {
            events["request_url"] = request;
            interactivity["request_url"] = request;
        }
        var manifest = new JsonObject
        {
            ["display_information"] = new JsonObject { ["name"] = name, ["description"] = "Code questions answered with your Corfedo access." },
            ["features"] = new JsonObject
            {
                ["app_home"] = new JsonObject { ["home_tab_enabled"] = false, ["messages_tab_enabled"] = true, ["messages_tab_read_only_enabled"] = false },
                ["bot_user"] = new JsonObject { ["display_name"] = BotName(name), ["always_online"] = true },
                ["agent_view"] = new JsonObject { ["agent_description"] = AgentDescription }
            },
            ["oauth_config"] = new JsonObject
            {
                ["redirect_urls"] = new JsonArray(SlackAddresses.InstallCallback(origin).AbsoluteUri, Links.LinkAddresses.Callback(origin).AbsoluteUri),
                ["scopes"] = new JsonObject { ["bot"] = new JsonArray([.. BotScopes.Select(x => JsonValue.Create(x))]) }
            },
            ["settings"] = new JsonObject
            {
                ["event_subscriptions"] = events, ["interactivity"] = interactivity, ["org_deploy_enabled"] = false,
                ["socket_mode_enabled"] = socket, ["token_rotation_enabled"] = false
            }
        };
        return manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    // Slack shows the bot under its display name, which keeps the app name's case and spaces but allows no punctuation other than
    // apostrophes and periods; Slack derives the bot's lowercase username from it.
    private static string BotName(string name)
    {
        var display = string.Join(' ', new string([.. name.Select(c => char.IsLetterOrDigit(c) || c is '\'' or '.' ? c : ' ')])
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return display.Length == 0 ? "Corfedo" : display;
    }
}
