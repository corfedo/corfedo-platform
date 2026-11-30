using Corfedo.Contracts.Hosting;
using Corfedo.Features.Integrations.Slack;
using Corfedo.Features.Integrations.Slack.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Corfedo.Features.Integrations.Ingress;

/// <summary>
/// The webhooks role's Slack request URLs. The response is an empty acknowledgement, or the challenge of a URL verification; a request that
/// is not verified, is rejected or is malformed receives an error, and a failed inbox commit a server error, so Slack retries. Slack's signature
/// is the request's only credential, so the platform's authentication is not run (<see cref="AnonymousEndpoint"/>).
/// </summary>
internal static class SlackIngressEndpoint
{
    internal static void Map(IEndpointRouteBuilder app) =>
        app.MapPost(SlackAddresses.RequestPathPrefix + "{appId:guid}", HandleAsync).WithMetadata(AnonymousEndpoint.Instance);

    private static async Task<IResult> HandleAsync(Guid appId, HttpContext http, SlackIngress ingress, CancellationToken cancellationToken)
    {
        if (http.Request.ContentLength > SlackIngress.MaximumBodyBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        using var body = new MemoryStream();
        var buffer = new byte[16 * 1024];
        for (int read; (read = await http.Request.Body.ReadAsync(buffer, cancellationToken)) > 0;)
        {
            if (body.Length + read > SlackIngress.MaximumBodyBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            body.Write(buffer, 0, read);
        }
        var result = await ingress.HandleAsync(appId, http.Request.Headers[SlackRequestSignature.TimestampHeader].ToString(),
            http.Request.Headers[SlackRequestSignature.SignatureHeader].ToString(), http.Request.ContentType, body.ToArray(), cancellationToken);
        return result.Status switch
        {
            SlackIngressStatus.Acknowledged => Results.Ok(),
            SlackIngressStatus.Challenge => Results.Ok(new { challenge = result.Challenge }),
            SlackIngressStatus.UnknownApp => Results.NotFound(),
            SlackIngressStatus.Unverified => Results.Unauthorized(),
            SlackIngressStatus.Rejected => Results.StatusCode(StatusCodes.Status403Forbidden),
            _ => Results.BadRequest()
        };
    }
}
