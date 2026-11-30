using System.Globalization;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Hosting;
using Corfedo.Contracts.Identity;
using Corfedo.Identity.OAuth.Issuer.Interaction;
using Corfedo.Identity.ClientConnections;
using Corfedo.Identity.SignIn;
using Corfedo.Runtime.Hosting;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.WebUtilities;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;

namespace Corfedo.Identity.Pages;

/// <summary>
/// The authorization endpoint page on a workspace host: upstream sign-in and consent for that workspace. Posts are protected by
/// antiforgery validation and a single-use protected interaction; the posted form carries the original request, never authority.
/// Choosing Allow is the user's consent to the checked capabilities, which start all checked.
/// </summary>
[AllowAnonymous]
public sealed class AuthorizeModel(AuthorizationInteraction interaction, BrowserSignIn signIn) : PageModel
{
    [BindProperty] public string Interaction { get; set; } = "";
    [BindProperty] public string Decision { get; set; } = "";
    [BindProperty] public string[] Capabilities { get; set; } = [];
    [BindProperty] public string RepositoryMode { get; set; } = "All";
    [BindProperty] public string? SelectedRepositories { get; set; } = "";
    [BindProperty] public long[] PageRepositories { get; set; } = [];
    [BindProperty] public string? RepositoryCursor { get; set; }
    public RepositorySelectionPage? RepositoryPage { get; private set; }
    public ResourceKindSelection RepositorySelection { get; private set; } = ResourceKindSelection.All;
    public string CarriedRepositories => string.Join(',', RepositorySelection.Ids.Except(RepositoryPage?.Repositories.Select(x => x.RepositoryId) ?? []));
    public AuthorizationOffer? Offer { get; private set; }
    public string? Error { get; private set; }
    /// <summary>Why the checked capabilities cannot be granted; the form is shown again with them.</summary>
    public string? CapabilityError { get; private set; }
    private bool posted;
    /// <summary>Whether a capability's box is checked: every one at first, then as posted.</summary>
    public bool Checked(string capability) => !posted || Capabilities.Contains(capability, StringComparer.Ordinal);
    /// <summary>The cached request's reference (<c>client_id</c>, <c>request_uri</c>); the issuer restores its parameters from the cache.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Parameters { get; private set; } = [];

    /// <summary>The path of the page's stylesheets, font and images (<see cref="OAuthServices.MapCorfedoOAuthPages"/>).</summary>
    public const string AssetPath = IssuerPaths.Authorize + "/assets";

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken) => await RunAsync(post: false, cancellationToken);
    public async Task<IActionResult> OnPostAsync(CancellationToken cancellationToken) => await RunAsync(post: true, cancellationToken);

    private async Task<IActionResult> RunAsync(bool post, CancellationToken cancellationToken)
    {
        SecurityHeaders(Response);
        var request = HttpContext.GetOpenIddictServerRequest() ?? throw new InvalidOperationException("The OAuth request could not be read.");
        // Authorization request caching passes only cached requests through to the page.
        if (string.IsNullOrEmpty(request.RequestUri) || string.IsNullOrEmpty(request.ClientId))
            throw new InvalidOperationException("The authorization request was not cached.");
        Parameters = [KeyValuePair.Create(OpenIddictConstants.Parameters.ClientId, request.ClientId),
            KeyValuePair.Create(OpenIddictConstants.Parameters.RequestUri, request.RequestUri)];
        var host = HttpContext.Features.Get<RequestHost>() is { IsWorkspace: true } workspace ? workspace
            : throw new InvalidOperationException("Authorization runs on a workspace host.");
        var session = await BrowserSessions.ReadAsync(HttpContext);
        if (session is null)
        {
            if (request.HasPromptValue(OpenIddictConstants.PromptValues.None))
            {
                return Forbid(Properties(OpenIddictConstants.Errors.LoginRequired), OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
            }

            return await BeginLoginAsync(host, cancellationToken);
        }

        try
        {
            if (post && Decision == "deny") return Forbid(Properties(OpenIddictConstants.Errors.AccessDenied), OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
            if (post && Decision == "authenticate")
            {
                if (request.HasPromptValue(OpenIddictConstants.PromptValues.None))
                    return Forbid(Properties(OpenIddictConstants.Errors.LoginRequired), OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
                var transition = await interaction.AuthenticateAsync(session, request, host, Interaction, cancellationToken);
                // The session's own connection when the workspace still allows it, otherwise the preferred one.
                var provider = transition.Connections.Contains(session.ConnectionId) ? session.ConnectionId
                    : transition.Connections.Count > 0 ? transition.Connections[0]
                    : throw new OperationFailure(FailureCode.PermissionDenied, "No configured sign-in provider satisfies the workspace policy.");
                var path = QueryHelpers.AddQueryString(Request.Path, Parameters.Select(x => KeyValuePair.Create<string, string?>(x.Key, x.Value)));
                path = QueryHelpers.AddQueryString(path, "corfedo_transition", transition.State);
                return Challenge(OidcAuthentication.FreshAuthenticationProperties(path, InvocationChannel.Issuer, transition.MaxAgeSeconds,
                    session, transition.Acr, transition.Amr),
                    SignInSchemes.Working(provider));
            }

            if (post)
            {
                if (!ModelState.IsValid) throw new OperationFailure(FailureCode.InvalidArgument, "The authorization form is invalid.");
                posted = true;
                RepositorySelection = ReadSelection();
                if (Decision is "repositories" or "first")
                {
                    RepositoryMode = "Only";
                    RepositorySelection = RepositorySelection with { Mode = ResourceSelectionMode.Only };
                    (Offer, RepositoryPage) = await interaction.RepositoriesAsync(session, request, host, Interaction, Capabilities,
                        Decision == "first" ? null : RepositoryCursor, cancellationToken);
                    return Page();
                }

                if (Decision != "allow") throw new OperationFailure(FailureCode.InvalidArgument, "Choose Allow or Deny.");
                try
                {
                    ConsentCapabilities.Grant(request.GetScopes().Distinct().ToArray(), Capabilities);
                }
                catch (OperationFailure failure)
                {
                    // An unusable choice is shown with the form again; nothing was consumed.
                    CapabilityError = failure.Message;
                    Offer = await interaction.OfferAsync(session, request, host, cancellationToken);
                    Response.StatusCode = StatusCodes.Status400BadRequest;
                    return Page();
                }

                var principal = await interaction.CompleteAsync(session, request, host, Interaction, Capabilities, RepositorySelection,
                    HttpContext.RequestOrigin(), cancellationToken);
                return SignIn(principal, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
            }

            Offer = await interaction.OfferAsync(session, request, host, cancellationToken, Request.Query["corfedo_transition"].FirstOrDefault());
            if (request.HasPromptValue(OpenIddictConstants.PromptValues.None))
            {
                var error = Offer.Workspace is not { } workspaceOffer ? OpenIddictConstants.Errors.AccessDenied
                    : workspaceOffer.RequiresAuthentication ? OpenIddictConstants.Errors.LoginRequired
                    : !workspaceOffer.ConsentReusable ? OpenIddictConstants.Errors.ConsentRequired
                    : OpenIddictConstants.Errors.InteractionRequired;
                return Forbid(Properties(error), OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
            }

            return Page();
        }
        catch (OperationFailure failure)
        {
            // Nothing committed: the request transaction is abandoned with the scope.
            Error = failure.Code switch
            {
                FailureCode.Unauthenticated => "Your sign-in is no longer current. Start again from the application.",
                FailureCode.Conflict => "This authorization was already completed. Start again from the application.",
                _ => failure.Message
            };
            Offer = null;
            Response.StatusCode = StatusCodes.Status400BadRequest;
            return Page();
        }
    }

    private ResourceKindSelection ReadSelection()
    {
        var selected = SelectedRepositories ?? "";
        if (RepositoryMode == "All") return ResourceKindSelection.All;
        if (RepositoryMode != "Only" || selected.Length > 200_000 || PageRepositories.Length > 100)
            throw new OperationFailure(FailureCode.InvalidArgument, "Choose All or at most 10,000 repositories.");
        var values = selected.Length == 0 ? [] : selected.Split(',');
        if (values.Length + PageRepositories.Length > ResourceKindSelection.MaximumResources)
            throw new OperationFailure(FailureCode.InvalidArgument, "Choose at most 10,000 repositories.");
        var ids = new List<long>();
        foreach (var value in values)
        {
            if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
                throw new OperationFailure(FailureCode.InvalidArgument, "The repository selection is invalid.");
            ids.Add(id);
        }
        ids.AddRange(PageRepositories);
        return new() { Mode = ResourceSelectionMode.Only, Ids = ids };
    }

    private async Task<IActionResult> BeginLoginAsync(RequestHost host, CancellationToken cancellationToken)
    {
        var start = await signIn.PrepareAsync(Request, host.Tenant, cancellationToken);
        if (start is null)
        {
            Error = "No sign-in method is available for this workspace.";
            Response.StatusCode = StatusCodes.Status400BadRequest;
            return Page();
        }
        if (!start.Returnable)
        {
            Error = BrowserSignIn.TooLong;
            Response.StatusCode = StatusCodes.Status400BadRequest;
            return Page();
        }
        return start.Scheme is { } scheme ? Challenge(OidcAuthentication.ChallengeProperties(start.ReturnPath, InvocationChannel.Issuer), scheme)
            : LocalRedirect(start.ChoicePath);
    }

    /// <summary>
    /// The issuer's pages run no script and load styles, fonts and images only from their own origin; the check mark of a checked box is
    /// a <c>data:</c> image. No other site may frame them. <c>form-action</c> stays unset: browsers apply it to the redirects that
    /// follow a post, which go to the client's redirect URI and to the upstream sign-in.
    /// </summary>
    internal static void SecurityHeaders(HttpResponse response)
    {
        response.Headers["Content-Security-Policy"] = "default-src 'none'; style-src 'self'; img-src 'self' data:; font-src 'self'; base-uri 'none'; frame-ancestors 'none'; object-src 'none'";
        response.Headers["X-Frame-Options"] = "DENY";
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
    }

    private static AuthenticationProperties Properties(string error) => new(new Dictionary<string, string?>
    {
        [OpenIddictServerAspNetCoreConstants.Properties.Error] = error,
        [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = "The authorization request was not completed."
    });
}
