using Corfedo.Contracts.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;

namespace Corfedo.Identity.OAuth.Issuer.Interaction;

/// <summary>Reads the validated browser session the issuer pages act for; nothing comes from request fields.</summary>
public static class BrowserSessions
{
    public static async Task<SessionReference?> ReadAsync(HttpContext context)
    {
        var result = await context.AuthenticateAsync(AuthenticationIdentity.BrowserScheme);
        if (!result.Succeeded || result.Principal is not { } user) return null;
        try
        {
            return new() { ActorId = AuthenticationIdentity.Identifier(user, AuthenticationIdentity.ActorClaim),
                SessionId = AuthenticationIdentity.Identifier(user, AuthenticationIdentity.SessionClaim),
                ConnectionId = AuthenticationIdentity.Identifier(user, AuthenticationIdentity.ConnectionClaim) };
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
