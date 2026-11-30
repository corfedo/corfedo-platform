using Corfedo.Features.Integrations.Ingress;
using Corfedo.Runtime.Hosting;

namespace Corfedo.Features.Integrations.Teams;

/// <summary>
/// The addresses Microsoft calls for a Teams app, and Microsoft's own. Entra returns browsers only to redirect URLs registered in the app, so a
/// tenant app's callbacks are on its workspace's origin. A deployment app serves every workspace: its messaging endpoint and forwarded consent
/// callback are on the deployment's base origin, and in a multi-tenant deployment its consent and link callbacks are on the finder origin,
/// which forwards the browser to the workspace named in the state (<see cref="Ingress.CallbackForwarding"/>).
/// </summary>
public static class TeamsAddresses
{
    public const string MessagingPathPrefix = "/webhooks/teams/";
    public const string ConsentCallbackPath = "/integrations/teams/consent/callback";
    public const string ForwardedConsentPathPrefix = "/webhooks/teams/consent/";
    public const string ForwardedConsentCallbackPath = "/webhooks/teams/consent/callback";

    public const string EntraOrigin = "https://login.microsoftonline.com";
    /// <summary>The scope of an app token for the Bot Connector.</summary>
    public const string BotConnectorScope = "https://api.botframework.com/.default";
    /// <summary>The issuer of the Bot Connector's tokens on activities it sends.</summary>
    public const string BotConnectorIssuer = "https://api.botframework.com";
    public const string BotFrameworkMetadata = "https://login.botframework.com/v1/.well-known/openidconfiguration";
    /// <summary>What admin consent grants every user of the tenant: the sign-in an account link needs.</summary>
    public const string ConsentScopes = "openid profile";

    /// <summary>The messaging endpoint of an app: the app ID selects its Entra application.</summary>
    public static Uri Messaging(Uri origin, Guid appId) => new(origin, MessagingPathPrefix + appId.ToString("N"));

    /// <summary>The consent link a Microsoft administrator opens for a forwarded binding.</summary>
    public static Uri ForwardedConsent(Uri origin, Guid pendingId) => new(origin, ForwardedConsentPathPrefix + pendingId.ToString("N"));

    public static Uri ForwardedConsentCallback(Uri origin) => new(origin, ForwardedConsentCallbackPath);
    public static Uri ConsentCallback(Uri origin) => new(origin, ConsentCallbackPath);

    /// <summary>The origin of the endpoints the webhooks role serves for an app: its messaging endpoint and forwarded consent.</summary>
    public static Uri WebhooksOrigin(HostingOptions hosting, string slug, bool deploymentApp) =>
        deploymentApp ? DeploymentOrigin(hosting) : hosting.WorkspaceOrigin(slug);

    /// <summary>The origin of a deployment app's endpoints, which every workspace shares.</summary>
    public static Uri DeploymentOrigin(HostingOptions hosting) => hosting.FinderOrigin ?? hosting.PublicOrigin!;

    /// <summary>The origin of an app's consent and link callbacks for a workspace.</summary>
    public static Uri CallbackOrigin(HostingOptions hosting, string slug, bool deploymentApp) =>
        deploymentApp && hosting.Mode == HostingMode.MultiTenant ? hosting.FinderOrigin! : hosting.WorkspaceOrigin(slug);

    /// <summary>The state of a direct binding's consent request: on the finder origin it names the workspace too.</summary>
    public static string State(HostingOptions hosting, string slug, bool deploymentApp, Guid pendingId) =>
        State(hosting, slug, deploymentApp, pendingId.ToString("D"));

    /// <summary>The state of a consent request or a sign-in for an account link: on the finder origin it names the workspace too.</summary>
    public static string State(HostingOptions hosting, string slug, bool deploymentApp, string attempt) =>
        CallbackForwarding.State(deploymentApp && hosting.Mode == HostingMode.MultiTenant, slug, attempt);

    /// <summary>
    /// Entra's admin consent address (https://learn.microsoft.com/entra/identity-platform/v2-admin-consent): <c>organizations</c> lets the
    /// administrator's own tenant consent, a tenant ID only that tenant.
    /// </summary>
    public static Uri AdminConsent(string tenant, Guid applicationId, Uri redirect, string state) => new(EntraOrigin + "/" + tenant + "/v2.0/adminconsent?" +
        string.Join('&', new Dictionary<string, string>
        {
            ["client_id"] = applicationId.ToString("D"), ["scope"] = ConsentScopes, ["redirect_uri"] = redirect.AbsoluteUri, ["state"] = state
        }.Select(x => x.Key + "=" + Uri.EscapeDataString(x.Value))));

    /// <summary>The Entra tenant whose administrator may consent: a tenant app's home tenant, any organisation for a deployment app.</summary>
    public static string ConsentTenant(Guid? homeTenant, bool deploymentApp) => deploymentApp ? "organizations" : homeTenant!.Value.ToString("D");

    /// <summary>The bot's ID in Teams activities.</summary>
    public static string BotId(Guid applicationId) => "28:" + applicationId.ToString("D");
}
