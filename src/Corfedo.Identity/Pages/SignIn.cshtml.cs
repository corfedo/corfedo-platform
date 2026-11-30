using Corfedo.Contracts.Hosting;
using Corfedo.Contracts.Identity;
using Corfedo.Identity.OAuth.Issuer.Interaction;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.WebUtilities;
using OpenIddict.Abstractions;

namespace Corfedo.Identity.Pages;

/// <summary>
/// The choice of connection for an authorization request of a browser without a session, when the workspace admits several. Each
/// connection returns to the authorization request with it selected (<see cref="BrowserSignIn"/>). The page names the requesting client
/// by its catalogue or registered name, else by its client ID URL's host, and grants nothing itself: the authorization request is
/// validated again when the browser returns.
/// </summary>
[AllowAnonymous]
public sealed class SignInModel(IAuthenticationSessions sessions, IOpenIddictApplicationManager applications) : PageModel
{
    public const string PagePath = IssuerPaths.Authorize + "/sign-in";
    /// <summary>The query parameter holding the authorization request to return to.</summary>
    public const string ReturnParameter = "returnUrl";

    public string? Error { get; private set; }
    public string Workspace { get; private set; } = "";
    /// <summary>Who asks to connect, for example "Claude Code"; null when the request names no client.</summary>
    public string? Requester { get; private set; }
    /// <summary>The workspace's connections, the preferred one first.</summary>
    public IReadOnlyList<(string Name, string Url)> Connections { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        AuthorizeModel.SecurityHeaders(Response);
        Response.Headers.CacheControl = "no-store";
        if (HttpContext.Features.Get<RequestHost>() is not { IsWorkspace: true } host) return NotFound();
        var returnPath = Request.Query[ReturnParameter] is [{ } single] ? single : null;
        if (!BrowserReturnPath.IsValid(returnPath) || !returnPath!.StartsWith(IssuerPaths.Authorize + "?", StringComparison.Ordinal))
            return Failed("This sign-in link is not valid. Start again from the application.");
        if (await sessions.GetSignInAsync(host.Tenant, cancellationToken) is not { Connections.Count: > 0 } workspace)
            return Failed("No sign-in method is available for this workspace.");
        Workspace = workspace.Name;
        Requester = await RequesterAsync(returnPath, cancellationToken);
        Connections = workspace.Connections.Select(x => (x.Name, BrowserSignIn.ChoiceUrl(returnPath, x.ConnectionId))).ToArray();
        return Page();
    }

    private IActionResult Failed(string error)
    {
        Error = error;
        Response.StatusCode = StatusCodes.Status400BadRequest;
        return Page();
    }

    private async Task<string?> RequesterAsync(string returnPath, CancellationToken cancellationToken)
    {
        var query = QueryHelpers.ParseQuery(returnPath[returnPath.IndexOf('?')..]);
        if (!query.TryGetValue(OpenIddictConstants.Parameters.ClientId, out var values) || values is not [{ Length: > 0 and <= ClientIdentifiers.MaximumLength } clientId])
            return null;
        var application = await applications.FindByClientIdAsync(clientId, cancellationToken);
        var registered = application is null ? null : await applications.GetDisplayNameAsync(application, cancellationToken);
        return ClientCatalogue.DisplayName(clientId, registered)
            ?? (ClientIdentifiers.IsClientIdUrl(clientId) ? $"An app from {new Uri(clientId).Host}" : null);
    }
}
