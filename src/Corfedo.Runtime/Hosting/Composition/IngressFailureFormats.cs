using Corfedo.Contracts.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Runtime.Hosting.Composition;

/// <summary>
/// Ingress rejection bodies: the <see cref="IngressFailureFormat"/> registrations of the channels, one per path prefix, and the default JSON body
/// elsewhere. <see cref="PublicIngress"/> allows the several registrations.
/// </summary>
public static class IngressFailureFormats
{
    /// <summary>
    /// Writes a rejection with the registered format whose prefix matches the request path, otherwise <c>{"error": code}</c> with the status
    /// already set.
    /// </summary>
    public static Func<HttpContext, string, Task> For(IServiceProvider services)
    {
        var formats = services.GetServices<IngressFailureFormat>().ToArray();
        return (http, code) =>
        {
            if (formats.FirstOrDefault(format => http.Request.Path.StartsWithSegments(format.PathPrefix)) is not { } format)
                return http.Response.WriteAsJsonAsync(new { error = code == "unavailable" ? "temporarily_unavailable" : code }, http.RequestAborted);
            var rejection = format.Rejection(code, http.TraceIdentifier);
            http.Response.StatusCode = rejection.Status;
            http.Response.ContentType = rejection.ContentType;
            return http.Response.Body.WriteAsync(rejection.Body, http.RequestAborted).AsTask();
        };
    }
}
