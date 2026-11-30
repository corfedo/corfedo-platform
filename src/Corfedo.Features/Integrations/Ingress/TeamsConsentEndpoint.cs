using System.Net;
using Corfedo.Features.Integrations.Teams;
using Corfedo.Features.Integrations.Teams.Binding;
using Corfedo.Runtime.Execution;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Corfedo.Features.Integrations.Ingress;

/// <summary>
/// The webhooks role's forwarded consent link and its callback, which a Microsoft administrator opens without a Corfedo session. The link
/// redirects to Entra's admin consent for a forwarded binding that waits for consent; the callback records Entra's answer. Both answer with a
/// plain page otherwise. Neither creates an installation.
/// </summary>
internal static class TeamsConsentEndpoint
{
    public const string Expired = "This link no longer works. Ask your Corfedo administrator for a new one.";
    public const string Recorded = "Consent recorded. Your Corfedo administrator finishes the setup.";
    public const string Declined = "Nothing was granted.";

    internal static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet(TeamsAddresses.ForwardedConsentCallbackPath, CallbackAsync);
        app.MapGet(TeamsAddresses.ForwardedConsentPathPrefix + "{requestId:guid}", ForwardAsync);
    }

    private static async Task<IResult> ForwardAsync(Guid requestId, HttpContext http, OperationInvoker destination, CancellationToken cancellationToken)
    {
        var target = await destination.InvokeSystemAsync(new ForwardTeamsConsentRequest { PendingBindingId = requestId }, cancellationToken);
        Secure(http);
        return target is null ? Page(Expired, StatusCodes.Status404NotFound) : Results.Redirect(target);
    }

    private static async Task<IResult> CallbackAsync(HttpContext http, OperationInvoker destination, CancellationToken cancellationToken)
    {
        Secure(http);
        var query = http.Request.Query;
        if (!Guid.TryParse(query["state"], out var requestId) || query["state"].Count != 1) return Page(Expired, StatusCodes.Status400BadRequest);
        var granted = string.Equals(query["admin_consent"], "True", StringComparison.OrdinalIgnoreCase) && query["error"].Count == 0;
        Guid? tenant = Guid.TryParse(query["tenant"], out var parsed) ? parsed : null;
        var outcome = await destination.InvokeSystemAsync(new RecordTeamsConsentRequest
        {
            PendingBindingId = requestId, AdminConsent = granted && tenant is not null, Tenant = tenant
        }, cancellationToken);
        return outcome switch
        {
            ForwardedConsentOutcome.Recorded => Page(Recorded, StatusCodes.Status200OK),
            ForwardedConsentOutcome.Declined => Page(Declined, StatusCodes.Status200OK),
            _ => Page(Expired, StatusCodes.Status404NotFound)
        };
    }

    private static void Secure(HttpContext http)
    {
        var headers = http.Response.Headers;
        headers.CacheControl = "no-store";
        headers["Referrer-Policy"] = "no-referrer";
        headers["X-Content-Type-Options"] = "nosniff";
        headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'none'";
    }

    private static IResult Page(string text, int status) => Results.Content($$"""
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>Corfedo</title>
        <style>body{font-family:system-ui,sans-serif;margin:0;min-height:100vh;display:grid;place-items:center;background:#F7F7F2;color:#1E1A1D}
        main{max-width:28rem;padding:2rem;text-align:center}svg{width:48px;height:48px}p{font-size:1.05rem;line-height:1.5}</style></head>
        <body><main><svg viewBox="0 0 64 64" aria-label="Corfedo" role="img"><rect width="64" height="64" rx="12" fill="#783B56"/><path fill="#F7F7F2" d="M50 14H24C14.1 14 6 22.1 6 32s8.1 18 18 18h26v-8H24c-5.5 0-10-4.5-10-10s4.5-10 10-10h18l8-8Z" transform="translate(-1.090909 -5.818182) scale(1.181818)"/></svg>
        <p>{{WebUtility.HtmlEncode(text)}}</p></main></body></html>
        """, "text/html; charset=utf-8", statusCode: status);
}
