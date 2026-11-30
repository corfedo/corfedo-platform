using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Corfedo.Identity.OAuth.Validation;

/// <summary>
/// Public listeners serve plain HTTP behind a trusted TLS-terminating reverse proxy, or terminate TLS themselves. Trusted
/// forwarding and host resolution are applied first (PublicHosting); forwarded headers do not encrypt the proxy-to-Kestrel hop,
/// so restrict that network path.
/// </summary>
public static class OAuthIngress
{
    /// <summary>
    /// Rejects, rather than redirects, bearer traffic whose effective scheme is not HTTPS. Redirecting would send a
    /// credential over the plaintext hop first.
    /// </summary>
    public static IApplicationBuilder RequireProxiedHttps(this IApplicationBuilder app, params string[] pathPrefixes) =>
        app.RequireProxiedHttps(null, pathPrefixes);

    public static IApplicationBuilder RequireProxiedHttps(this IApplicationBuilder app, Func<HttpContext, string, Task>? failure,
        params string[] pathPrefixes) => app.Use(async (context, next) =>
    {
        if (!context.Request.IsHttps && pathPrefixes.Any(x => context.Request.Path.StartsWithSegments(x, StringComparison.OrdinalIgnoreCase)))
        {
            await RejectPlainHttpAsync(context, failure);
            return;
        }
        await next(context);
    });

    /// <summary>Answers a request whose effective scheme is not HTTPS: 400, not cached, with <paramref name="failure"/>'s body or <c>{
    /// error }</c>.</summary>
    internal static Task RejectPlainHttpAsync(HttpContext context, Func<HttpContext, string, Task>? failure)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        context.Response.Headers.CacheControl = "no-store";
        return failure is not null ? failure(context, HttpsRequired) : context.Response.WriteAsJsonAsync(new { error = HttpsRequired }, context.RequestAborted);
    }

    internal const string HttpsRequired = "https_required";
}
