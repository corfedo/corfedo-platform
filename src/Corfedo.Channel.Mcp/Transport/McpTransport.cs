using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Corfedo.Channel.Mcp;

/// <summary>The HTTP rules of the MCP endpoints: failure bodies, caching, the request body limit and the browser origin check.</summary>
public static class McpTransport
{
    internal const string HttpsRequired = "https_required";

    /// <summary>
    /// The MCP error stage. Every MCP response is not cached. A request that ends with an admission failure, or with an admission status and
    /// nothing written, gets a <c>{ error, correlationId }</c> body. Place it before channel admission so that it wraps it.
    /// </summary>
    internal static IApplicationBuilder UseMcpErrors(this IApplicationBuilder app) => app.Use(async (http, next) =>
    {
        if (!http.Request.Path.StartsWithSegments(McpEndpoints.Path)) { await next(http); return; }
        http.Response.Headers.CacheControl = "no-store";
        await next(http);
        if (http.Response.HasStarted) return;
        FailureCode? code = http.Features.Get<ChannelAdmissionFailure>()?.Code ?? http.Response.StatusCode switch
        {
            StatusCodes.Status401Unauthorized => FailureCode.Unauthenticated,
            StatusCodes.Status403Forbidden => FailureCode.PermissionDenied,
            StatusCodes.Status503ServiceUnavailable => FailureCode.Unavailable,
            _ => null
        };
        if (code is { } failure) await WriteFailureAsync(http, failure.PublicName(), http.Response.StatusCode);
    });

    /// <summary>
    /// The MCP transport rules for admitted requests to endpoints labelled for the Mcp channel, before the SDK reads any MCP message or tool
    /// arguments: the request body limit and, for browser requests, the workspace origin. Place it after channel admission and host resolution.
    /// </summary>
    internal static IApplicationBuilder UseMcpTransport(this IApplicationBuilder app) => app.Use(async (http, next) =>
    {
        if (http.GetEndpoint()?.Metadata.GetMetadata<ChannelAdmission>() is not { Channel: InvocationChannel.Mcp }) { await next(http); return; }
        if (http.Request.ContentLength > McpEndpoints.MaximumRequestBytes)
        {
            await WriteFailureAsync(http, "request_too_large", StatusCodes.Status413PayloadTooLarge);
            return;
        }
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } body)
            body.MaxRequestBodySize = McpEndpoints.MaximumRequestBytes;
        // Native clients have no Origin. Browser access is confined to the request's workspace origin.
        if (http.Request.Headers.Origin.Count > 0)
        {
            var workspace = http.Features.Get<RequestHost>()!.Origin;
            if (http.Request.Headers.Origin.Count != 1 || !Uri.TryCreate(http.Request.Headers.Origin.ToString(), UriKind.Absolute, out var origin)
                || origin.GetLeftPart(UriPartial.Authority) != workspace.GetLeftPart(UriPartial.Authority)
                || origin.AbsolutePath != "/" || origin.Query.Length != 0 || origin.Fragment.Length != 0 || origin.UserInfo.Length != 0)
            {
                await WriteFailureAsync(http, "invalid_origin", StatusCodes.Status403Forbidden);
                return;
            }
        }
        await next(http);
    });

    internal static Task WriteFailureAsync(HttpContext http, string code, int status)
    {
        http.Response.StatusCode = status;
        http.Response.Headers.CacheControl = "no-store";
        if (status == StatusCodes.Status503ServiceUnavailable) http.Response.Headers.RetryAfter = "1";
        return http.Response.WriteAsJsonAsync(new { error = code, correlationId = http.TraceIdentifier }, http.RequestAborted);
    }
}
