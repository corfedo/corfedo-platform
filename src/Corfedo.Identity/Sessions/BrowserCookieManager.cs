using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;

namespace Corfedo.Identity.Sessions;

/// <summary>A validated OIDC completion issues a fresh ticket handle; it never renews another session's ticket.</summary>
internal sealed class BrowserCookieManager : ICookieManager
{
    private static readonly object NewSession = new();
    private readonly ChunkingCookieManager _cookies = new();

    internal static void BeginSession(HttpContext context) => context.Items[NewSession] = true;
    public string? GetRequestCookie(HttpContext context, string key) =>
        context.Items.ContainsKey(NewSession) ? null : _cookies.GetRequestCookie(context, key);
    public void AppendResponseCookie(HttpContext context, string key, string? value, CookieOptions options) =>
        _cookies.AppendResponseCookie(context, key, value, options);
    public void DeleteCookie(HttpContext context, string key, CookieOptions options) => _cookies.DeleteCookie(context, key, options);
}
