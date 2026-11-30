using System.Text;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Links;
using Corfedo.Features.Integrations.Slack.Client;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Corfedo.Features.Integrations.Slack;

/// <summary>
/// Sign in with Slack (https://docs.slack.dev/authentication/sign-in-with-slack) through the installation's app: the OpenID Connect
/// authorization with PKCE, restricted to the installation's workspace, returns to <c>/link/callback</c> of the workspace, where the
/// session is (<see cref="SlackAddresses"/>); the code is exchanged with <c>openid.connect.token</c> and the ID token names the Slack user
/// and team.
/// </summary>
public sealed class SlackAccountLinkProvider(CorfedoDbContext db, ICurrentActor caller, SlackWebApi slack, SlackDeploymentApps deployment,
    SecretStorage secrets, HostingOptions hosting, TimeProvider time, ILogger<SlackAccountLinkProvider> logger) : IAccountLinkProvider
{
    public const string AuthorizeUrl = "https://slack.com/openid/connect/authorize";

    public IntegrationProvider Provider => IntegrationProvider.Slack;

    public async ValueTask<Uri> AuthorizationUrlAsync(AccountLinkInstallation installation, Guid state, string codeChallenge, CancellationToken cancellationToken)
    {
        var app = await AppAsync(installation.AppId, cancellationToken);
        var slug = await SlugAsync(cancellationToken);
        var query = new Dictionary<string, string>
        {
            ["response_type"] = "code", ["scope"] = "openid", ["client_id"] = app.ClientId!,
            ["state"] = SlackAddresses.State(hosting, slug, app.TenantId is null, state.ToString("D")),
            ["redirect_uri"] = Redirect(app, slug).AbsoluteUri, ["team"] = installation.ExternalWorkspaceId,
            ["code_challenge"] = codeChallenge, ["code_challenge_method"] = "S256"
        };
        return new Uri(AuthorizeUrl + "?" + string.Join('&', query.Select(x => x.Key + "=" + Uri.EscapeDataString(x.Value))));
    }

    public async ValueTask<AccountLinkIdentity?> ConfirmAsync(AccountLinkInstallation installation, string code, string codeVerifier,
        CancellationToken cancellationToken)
    {
        var app = await AppAsync(installation.AppId, cancellationToken);
        var clientSecret = app.TenantId is null ? deployment.Find(app.AppId)?.ClientSecret
            : app.ClientSecretId is { } secret
                ? Encoding.UTF8.GetString(await secrets.ReadTenantAsync(secret, SlackAppHandlers.ClientSecretPurpose, cancellationToken)) : null;
        if (app.ClientId is not { } clientId || clientSecret is null) return null;
        try
        {
            var identity = await slack.ExchangeSignInCodeAsync(clientId, clientSecret, code, codeVerifier,
                Redirect(app, await SlugAsync(cancellationToken)).AbsoluteUri, time.GetUtcNow(), cancellationToken);
            return new AccountLinkIdentity { ExternalUserId = identity.UserId, ExternalWorkspaceId = identity.TeamId };
        }
        catch (SlackCallFailure failure)
        {
            logger.LogWarning("Sign in with Slack for installation {InstallationId} failed: {ErrorCode}.", installation.InstallationId, failure.ErrorCode);
            return null;
        }
    }

    private async Task<SlackApp> AppAsync(Guid appId, CancellationToken cancellationToken) =>
        await db.SlackApps.AsNoTracking().SingleOrDefaultAsync(x => x.AppId == appId, cancellationToken)
        ?? throw new InvalidOperationException("An installation's app exists.");

    private Uri Redirect(SlackApp app, string slug) => LinkAddresses.Callback(SlackAddresses.CallbackOrigin(hosting, slug, app.TenantId is null));

    // Slack reaches a linked user by their user ID alone.
    public Task LinkedAsync(CorfedoDbContext db, IntegrationAccountLink link, Guid requestId, CancellationToken cancellationToken) => Task.CompletedTask;

    private Task<string> SlugAsync(CancellationToken cancellationToken) =>
        db.Tenants.AsNoTracking().Where(x => x.TenantId == caller.TenantId).Select(x => x.Slug).SingleAsync(cancellationToken);
}
