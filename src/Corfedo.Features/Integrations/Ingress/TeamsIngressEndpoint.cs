using Corfedo.Contracts.Hosting;
using Corfedo.Features.Integrations.Teams;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;

namespace Corfedo.Features.Integrations.Ingress;

/// <summary>
/// The webhooks role's Teams messaging endpoints. A recorded or acknowledged activity gets an empty <c>200</c>, within the Bot Connector's
/// delivery deadline; one that is not verified, is rejected or is malformed gets an error, and a failed inbox commit a server error, so Teams
/// delivers it once more. The Bot Connector's bearer token is verified here, so the platform's authentication, whose default scheme would read
/// it as a Corfedo token, is not run (<see cref="AnonymousEndpoint"/>).
/// </summary>
internal static class TeamsIngressEndpoint
{
    internal static void Map(IEndpointRouteBuilder app) =>
        app.MapPost(TeamsAddresses.MessagingPathPrefix + "{appId:guid}", HandleAsync).WithMetadata(AnonymousEndpoint.Instance);

    private static async Task<IResult> HandleAsync(Guid appId, HttpContext http, TeamsIngress ingress, CancellationToken cancellationToken)
    {
        if (http.Request.ContentLength > TeamsIngress.MaximumBodyBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        using var body = new MemoryStream();
        var buffer = new byte[16 * 1024];
        for (int read; (read = await http.Request.Body.ReadAsync(buffer, cancellationToken)) > 0;)
        {
            if (body.Length + read > TeamsIngress.MaximumBodyBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            body.Write(buffer, 0, read);
        }
        var status = await ingress.HandleAsync(appId, http.Request.Headers[HeaderNames.Authorization].ToString() is { Length: > 0 } header ? header : null,
            body.ToArray(), cancellationToken);
        return status switch
        {
            TeamsIngressStatus.Recorded or TeamsIngressStatus.Acknowledged => Results.Ok(),
            TeamsIngressStatus.UnknownApp => Results.NotFound(),
            TeamsIngressStatus.Unverified => Results.Unauthorized(),
            TeamsIngressStatus.Rejected => Results.StatusCode(StatusCodes.Status403Forbidden),
            _ => Results.BadRequest()
        };
    }
}
