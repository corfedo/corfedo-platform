using System.Text.Json;
using System.Text.Json.Nodes;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Hosting;
using Microsoft.AspNetCore.Http;

namespace Corfedo.Features.Access.Scim.Endpoint;

/// <summary>SCIM error responses (RFC 7644 §3.12) and the media type of every SCIM response.</summary>
internal static class ScimErrors
{
    public const string MediaType = "application/scim+json";
    public const string ErrorSchema = "urn:ietf:params:scim:api:messages:2.0:Error";

    public static IResult Unauthenticated() => Error(StatusCodes.Status401Unauthorized, null, "The request is not authenticated.");

    public static IResult NotFound(string detail) => Error(StatusCodes.Status404NotFound, null, detail);

    /// <summary>The response of an operation failure.</summary>
    public static IResult From(OperationFailure failure) => failure.Code switch
    {
        FailureCode.Unauthenticated => Unauthenticated(),
        FailureCode.NotFound => NotFound(failure.Message),
        FailureCode.InvalidArgument => Error(StatusCodes.Status400BadRequest, "invalidValue", failure.Message),
        FailureCode.Unavailable or FailureCode.ResourceExhausted or FailureCode.DeadlineExceeded =>
            Error(StatusCodes.Status503ServiceUnavailable, null, "The service is temporarily unavailable."),
        _ => Error(StatusCodes.Status500InternalServerError, null, "The request failed.")
    };

    public static IResult Error(int status, string? scimType, string detail) => new ScimErrorResult(status, Body(status, scimType, detail));

    /// <summary>The ingress rejection of a request under <c>/scim</c>: an unknown host, a finder host or plain HTTP.</summary>
    public static IngressRejection Rejection(string code, string correlationId)
    {
        var (status, detail) = code switch
        {
            "not_found" => (StatusCodes.Status404NotFound, "Not found."),
            "https_required" => (StatusCodes.Status400BadRequest, "HTTPS is required."),
            "unavailable" => (StatusCodes.Status503ServiceUnavailable, "The service is temporarily unavailable."),
            _ => (StatusCodes.Status400BadRequest, "The request was rejected.")
        };
        return new() { Status = status, ContentType = MediaType, Body = JsonSerializer.SerializeToUtf8Bytes(Body(status, null, detail)) };
    }

    private static JsonObject Body(int status, string? scimType, string detail)
    {
        var body = new JsonObject { ["schemas"] = new JsonArray(ErrorSchema), ["status"] = status.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        if (scimType is not null) body["scimType"] = scimType;
        body["detail"] = detail;
        return body;
    }

    private sealed class ScimErrorResult(int status, JsonObject body) : IResult
    {
        public Task ExecuteAsync(HttpContext http)
        {
            http.Response.StatusCode = status;
            http.Response.Headers.CacheControl = "no-store";
            if (status == StatusCodes.Status401Unauthorized) http.Response.Headers.WWWAuthenticate = "Bearer";
            http.Response.ContentType = MediaType;
            return http.Response.WriteAsync(body.ToJsonString(), http.RequestAborted);
        }
    }
}
