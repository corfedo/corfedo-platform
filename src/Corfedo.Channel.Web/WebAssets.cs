using System.Security.Cryptography;
using Corfedo.Contracts.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Web;

public static class WebAssets
{
    /// <summary>The client build writes this value (Vite <c>html.cspNonce</c>) wherever the document needs its CSP nonce.</summary>
    public const string NoncePlaceholder = "CORFEDO_CSP_NONCE";

    private static readonly string[] ReservedPrefixes =
        ["/web-api", "/api", "/mcp", "/health", IssuerPaths.Prefix, "/.well-known",
            "/assets", "/branding", "/code-icons", "/licenses"];

    /// <summary>Answers every plain-HTTP request except health checks with 400 before it reaches the assets or the client fallback.</summary>
    internal static void UseHttpsGuard(IApplicationBuilder app) =>
        app.UseWhen(context => !context.Request.IsHttps && !context.Request.Path.StartsWithSegments("/health"),
            branch => branch.Run(context => { context.Response.StatusCode = 400; return Task.CompletedTask; }));

    /// <summary>Maps the client build's static assets and the client fallback, which owns every path no server endpoint or static folder owns.</summary>
    internal static void MapWebAssets(IEndpointRouteBuilder app)
    {
        var environment = app.ServiceProvider.GetRequiredService<IWebHostEnvironment>();
        // Publish adds brotli and gzip variants; MapStaticAssets negotiates them by Accept-Encoding. The cache policy and
        // security headers replace the defaults it would otherwise send.
        app.MapStaticAssets().Add(endpoint =>
        {
            var route = (endpoint as RouteEndpointBuilder)?.RoutePattern.RawText ?? "";
            // The document carries a per-response nonce, so none of its static variants is served as stored.
            if (route.StartsWith("index.html", StringComparison.Ordinal)) { endpoint.RequestDelegate = context => Document(environment, context); return; }
            var cache = route == "index.html" ? "no-store" : route.StartsWith("assets/", StringComparison.Ordinal) ? "public,max-age=31536000,immutable" : "public,max-age=3600";
            var serve = endpoint.RequestDelegate!;
            endpoint.RequestDelegate = context =>
            {
                context.Response.OnStarting(() => { Headers(context, cache); return Task.CompletedTask; });
                return serve(context);
            };
        });
        // Server endpoints and the static folders own their paths, so a miss there is a 404. Every other path is a client route,
        // whatever its shape: package names, versions and file names in routes contain dots. The explicit pattern replaces the
        // default fallback pattern, whose nonfile constraint excludes them.
        app.MapFallback("{*path}", async context =>
        {
            if (!context.Request.IsHttps || !(HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
                || ReservedPrefixes.Any(prefix => context.Request.Path.StartsWithSegments(prefix)))
            { context.Response.StatusCode = 404; return; }
            await Document(environment, context);
        });
    }

    /// <summary>
    /// Serves the client document with a fresh nonce in <c>style-src</c>, which libraries that insert style elements read from
    /// the document. Style elements and attributes are also allowed inline (<c>style-src-elem</c>, <c>style-src-attr</c>):
    /// Mermaid inserts its diagram styles and style attributes without a nonce. Browsers that support those two directives do
    /// not consult <c>style-src</c> for styles; the nonce stays so they can be removed without client changes. Scripts stay
    /// limited to the origin.
    /// </summary>
    private static async Task Document(IWebHostEnvironment environment, HttpContext context)
    {
        var index = Path.Combine(environment.WebRootPath ?? Path.Combine(environment.ContentRootPath, "wwwroot"), "index.html");
        if (!File.Exists(index)) { context.Response.StatusCode = 503; return; }
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        var html = (await File.ReadAllTextAsync(index, context.RequestAborted)).Replace(NoncePlaceholder, nonce, StringComparison.Ordinal);
        Headers(context, "no-store", nonce);
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.WriteAsync(html, context.RequestAborted);
    }

    private static void Headers(HttpContext context, string cache, string? nonce = null)
    {
        context.Response.Headers.CacheControl = cache;
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        var styles = nonce is null ? "'self'" : $"'self' 'nonce-{nonce}'";
        context.Response.Headers["Content-Security-Policy"] = $"default-src 'self'; script-src 'self'; style-src {styles}; style-src-elem 'self' 'unsafe-inline'; style-src-attr 'unsafe-inline'; img-src 'self' data:; font-src 'self'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'; object-src 'none'";
    }
}
