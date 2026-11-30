using System.Security.Claims;

namespace Corfedo.Contracts.Identity;

public static class AuthenticationIdentity
{
    public const string BrowserScheme = "corfedo-browser";
    public const string ActorClaim = "corfedo:actor";
    public const string SessionClaim = "corfedo:session";
    public const string ConnectionClaim = "corfedo:connection";

    public static ClaimsPrincipal Principal(SessionReference reference, string scheme) => new(new ClaimsIdentity([
        new(ActorClaim, reference.ActorId.ToString("D")), new(SessionClaim, reference.SessionId.ToString("D")),
        new(ConnectionClaim, reference.ConnectionId.ToString("D")),
        new(ClaimTypes.NameIdentifier, reference.SessionId.ToString("D"))], scheme));

    public static Guid Identifier(ClaimsPrincipal principal, string claim)
    {
        var values = principal.FindAll(claim).ToArray();
        return values.Length == 1 && Guid.TryParseExact(values[0].Value, "D", out var id) && id != Guid.Empty
            ? id : throw new InvalidOperationException("A unique bound authentication identity is required.");
    }
}
