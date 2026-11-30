using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Runtime.Execution;
using Corfedo.Identity.OAuth.Validation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.FileProviders;

namespace Corfedo.Identity.OAuth;

/// <summary>The issuer's ingress stage and the authorization page endpoints.</summary>
internal static class OAuthServices
{
    /// <summary>
    /// The issuer's protocol endpoints and discovery documents: rejects requests whose effective scheme is not HTTPS and runs them as identity
    /// operations. Place after host resolution and before authentication; <paramref name="failure"/> writes the body of a rejected request.
    /// </summary>
    internal static IApplicationBuilder UseCorfedoOAuthIssuerIngress(this IApplicationBuilder app, Func<HttpContext, string, Task>? failure)
    {
        string[] paths = [.. IssuerPaths.Protocol, "/.well-known"];
        return app.RequireProxiedHttps(failure, paths).UseCorfedoOAuthIdentityScope(failure, paths);
    }

    /// <summary>
    /// Runs the matching requests as trusted identity operations (tenant-free), so protocol handlers and token validation use
    /// the canonical context with explicit predicates. Place before authentication.
    /// </summary>
    internal static IApplicationBuilder UseCorfedoOAuthIdentityScope(this IApplicationBuilder app, params string[] pathPrefixes) =>
        app.UseCorfedoOAuthIdentityScope(null, pathPrefixes);

    internal static IApplicationBuilder UseCorfedoOAuthIdentityScope(this IApplicationBuilder app,
        Func<HttpContext, string, Task>? failureResult, params string[] pathPrefixes) => app.Use(async (context, next) =>
    {
        var identityRequest = pathPrefixes.Any(x => context.Request.Path.StartsWithSegments(x, StringComparison.OrdinalIgnoreCase));
        if (identityRequest) IdentityOperationScope.Begin(context.RequestServices);
        try
        {
            await next(context);
        }
        catch (Exception failure) when (identityRequest && !context.Response.HasStarted
            && (failure is Npgsql.NpgsqlException { IsTransient: true }
                || failure is InvalidOperationException { InnerException: Npgsql.NpgsqlException { IsTransient: true } }))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.Headers.CacheControl = "no-store";
            if (failureResult is not null) await failureResult(context, FailureCode.Unavailable.PublicName());
            else await context.Response.WriteAsJsonAsync(new { error = "temporarily_unavailable" }, context.RequestAborted);
        }
    });

    private static readonly EmbeddedFileProvider PageAssets = new(typeof(OAuthServices).Assembly, "Corfedo.Identity.Pages.Assets");
    private static readonly Dictionary<string, string> PageAssetTypes = new(StringComparer.Ordinal)
    { [".css"] = "text/css; charset=utf-8", [".svg"] = "image/svg+xml", [".woff2"] = "font/woff2" };

    /// <summary>
    /// Maps the host's Razor Pages and the authorization page's assets, which are embedded in this assembly so that the issuer
    /// serves them whether or not the web client runs in the same process.
    /// </summary>
    internal static void MapCorfedoOAuthPages(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapRazorPages();
        endpoints.MapGet(Pages.AuthorizeModel.AssetPath + "/{name}", (string name, HttpResponse response) =>
        {
            if (!PageAssetTypes.TryGetValue(Path.GetExtension(name), out var type) || PageAssets.GetFileInfo(name) is not { Exists: true } file)
                return Results.NotFound();
            response.Headers.CacheControl = "public,max-age=3600";
            response.Headers["X-Content-Type-Options"] = "nosniff";
            return Results.Stream(file.CreateReadStream(), type, lastModified: file.LastModified);
        }).AllowAnonymous();
    }
}
