using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Links;
using Corfedo.Features.Integrations.Teams.Client;
using Corfedo.Runtime.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Corfedo.Features.Integrations.Teams;

/// <summary>
/// A Microsoft sign-in through the installation's Teams app (https://learn.microsoft.com/entra/identity-platform/v2-oauth2-auth-code-flow): the
/// authorization code flow with PKCE against the installation's Entra tenant, asking for <c>openid profile</c>, which the binding's admin consent
/// granted every user, returns to <c>/link/callback</c> of the workspace, where the session is (<see cref="TeamsAddresses"/>). The code is
/// redeemed with the app's credential, and the ID token's <c>oid</c> and <c>tid</c> name the user and the tenant. A link records how the app
/// reaches its user in a 1:1 chat (<see cref="TeamsUserAddress"/>) from the prompt of the request it was made from, for the notice when it is
/// removed.
/// </summary>
public sealed class TeamsAccountLinkProvider(CorfedoDbContext db, ICurrentActor caller, TeamsCredentials credentials, TeamsEntra entra, HostingOptions hosting,
    ILogger<TeamsAccountLinkProvider> logger) : IAccountLinkProvider
{
    public IntegrationProvider Provider => IntegrationProvider.Teams;

    public async ValueTask<Uri> AuthorizationUrlAsync(AccountLinkInstallation installation, Guid state, string codeChallenge, CancellationToken cancellationToken)
    {
        var app = await AppAsync(installation.AppId, cancellationToken);
        var slug = await SlugAsync(cancellationToken);
        var query = new Dictionary<string, string>
        {
            ["client_id"] = app.ApplicationId!.Value.ToString("D"), ["response_type"] = "code", ["response_mode"] = "query",
            ["redirect_uri"] = Redirect(app, slug).AbsoluteUri, ["scope"] = TeamsAddresses.ConsentScopes,
            ["state"] = TeamsAddresses.State(hosting, slug, app.TenantId is null, state.ToString("D")),
            ["code_challenge"] = codeChallenge, ["code_challenge_method"] = "S256",
            // Entra would otherwise sign in silently with whichever account the browser is signed in to, which may not be the one that asked.
            ["prompt"] = "select_account"
        };
        return new Uri($"{TeamsAddresses.EntraOrigin}/{Uri.EscapeDataString(installation.ExternalWorkspaceId)}/oauth2/v2.0/authorize?"
            + string.Join('&', query.Select(x => x.Key + "=" + Uri.EscapeDataString(x.Value))));
    }

    public async ValueTask<AccountLinkIdentity?> ConfirmAsync(AccountLinkInstallation installation, string code, string codeVerifier,
        CancellationToken cancellationToken)
    {
        var app = await AppAsync(installation.AppId, cancellationToken);
        if (await credentials.LoadAsync(app, cancellationToken) is not { } credential || !Guid.TryParse(installation.ExternalWorkspaceId, out var tenant)) return null;
        try
        {
            var (user, signedIn) = await entra.SignInAsync(credential, tenant, code, codeVerifier, Redirect(app, await SlugAsync(cancellationToken)), cancellationToken);
            return new AccountLinkIdentity { ExternalUserId = user, ExternalWorkspaceId = signedIn };
        }
        catch (TeamsEntraFailure failure)
        {
            logger.LogWarning("The Microsoft sign-in for installation {InstallationId} failed: {ErrorCode}.", installation.InstallationId, failure.Code);
            return null;
        }
    }

    // The request's prompt names the requester's Teams user ID and its conversation's serviceUrl; a request without one records nothing.
    public async Task LinkedAsync(CorfedoDbContext db, IntegrationAccountLink link, Guid requestId, CancellationToken cancellationToken) =>
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO channels.teams_user_addresses ("TenantId", "InstallationId", "ExternalUserId", "UserId", "ServiceUrl", "RecordedAt")
            SELECT {link.TenantId}, {link.InstallationId}, {link.ExternalUserId}, "UserId", "ServiceUrl", {link.CreatedAt}
            FROM channels.teams_link_prompts WHERE "TenantId" = {link.TenantId} AND "RequestId" = {requestId}
            ON CONFLICT ("InstallationId", "ExternalUserId") DO UPDATE
                SET "UserId" = excluded."UserId", "ServiceUrl" = excluded."ServiceUrl", "RecordedAt" = excluded."RecordedAt"
            """, cancellationToken);

    private async Task<TeamsApp> AppAsync(Guid appId, CancellationToken cancellationToken) =>
        await db.TeamsApps.AsNoTracking().SingleOrDefaultAsync(x => x.AppId == appId, cancellationToken) is { ApplicationId: not null } app ? app
            : throw new InvalidOperationException("An installation's app exists with its application ID.");

    private Uri Redirect(TeamsApp app, string slug) => LinkAddresses.Callback(TeamsAddresses.CallbackOrigin(hosting, slug, app.TenantId is null));

    private Task<string> SlugAsync(CancellationToken cancellationToken) =>
        db.Tenants.AsNoTracking().Where(x => x.TenantId == caller.TenantId).Select(x => x.Slug).SingleAsync(cancellationToken);
}
