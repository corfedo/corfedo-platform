using Corfedo.Contracts.Identity;
using Corfedo.Identity.Pages;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace Corfedo.Identity.OAuth.Issuer.Interaction;

/// <summary>
/// Starts the upstream sign-in of a browser on a workspace host. Only connections the workspace admits sessions of are offered; the
/// sign-in returns to the current local request path and query. A <c>corfedo_login</c> query parameter selects one connection.
/// </summary>
public sealed class BrowserSignIn(IAuthenticationSessions sessions)
{
    /// <summary>Shown when the request's address is too long to return to after the upstream sign-in.</summary>
    public const string TooLong = "This sign-in request is too long to continue. Sign in to Corfedo in this browser first, then start again from the application.";

    private const string LoginParameter = "corfedo_login";

    /// <summary>The scheme to challenge, or none when the person chooses one of several connections on the sign-in page.</summary>
    public sealed record Start
    {
        public required string? Scheme { get; init; }
        public required string ReturnPath { get; init; }
        /// <summary>Whether the upstream sign-in can return to <see cref="ReturnPath"/> (<see cref="BrowserReturnPath"/>).</summary>
        public bool Returnable => BrowserReturnPath.IsValid(ReturnPath);
        /// <summary>The sign-in page offering the workspace's connections, each returning to <see cref="ReturnPath"/>.</summary>
        public string ChoicePath => QueryHelpers.AddQueryString(SignInModel.PagePath, SignInModel.ReturnParameter, ReturnPath);
    }

    /// <summary>The sign-in for <paramref name="request"/>, or null when the workspace admits no configured connection.</summary>
    public async Task<Start?> PrepareAsync(HttpRequest request, Guid tenant, CancellationToken cancellationToken)
    {
        var available = (await sessions.GetSignInAsync(tenant, cancellationToken))?.Connections ?? [];
        if (available.Count == 0) return null;
        var current = request.Query.TryGetValue(LoginParameter, out var chosen) && Guid.TryParse(chosen, out var connection)
            ? available.Where(x => x.ConnectionId == connection).ToArray() : available;
        var query = request.Query.Where(x => x.Key is not (LoginParameter or "prompt")).Select(x => KeyValuePair.Create<string, string?>(x.Key, x.Value.ToString()));
        var path = QueryHelpers.AddQueryString(request.Path, query);
        return new() { Scheme = current.Count == 1 ? SignInSchemes.Working(current[0].ConnectionId) : null, ReturnPath = path };
    }

    /// <summary>The address that returns to <paramref name="returnPath"/> and signs in through <paramref name="connection"/>.</summary>
    public static string ChoiceUrl(string returnPath, Guid connection) =>
        QueryHelpers.AddQueryString(returnPath, LoginParameter, connection.ToString("D"));
}
