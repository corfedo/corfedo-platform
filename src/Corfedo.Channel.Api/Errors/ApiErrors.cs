using System.Text.Json;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Corfedo.Channel.Api;

public static class ApiErrors
{
    public const string HttpsRequired = "https_required";

    public static IResult Failure(HttpContext http, FailureCode code, int? status = null, IReadOnlyList<string>? candidates = null)
    {
        var failure = Describe(code, candidates);
        return Write(http, failure.Code, failure.Message, status ?? failure.Status, failure.Retry, failure.Candidates);
    }

    /// <summary>
    /// A failure with the Gateway's own message. Search uses it for <c>invalid_argument</c>: its messages are written for the person or agent
    /// who wrote the search text and name the problem and its rewrite.
    /// </summary>
    internal static IResult Explained(HttpContext http, OperationFailure failure)
    {
        var description = Describe(failure.Code, failure.Candidates);
        return Write(http, description.Code, failure.Message, description.Status, description.Retry, description.Candidates);
    }

    /// <summary>An ingress rejection: a channel-only code or the public name of a <see cref="FailureCode"/>.</summary>
    public static IResult Failure(HttpContext http, string code)
    {
        var failure = Ingress(code);
        return Write(http, failure.Code, failure.Message, failure.Status, failure.Retry, failure.Candidates);
    }

    /// <summary>
    /// The response <see cref="Failure(HttpContext, string)"/> gives an ingress rejection, for ingress that rejects the public API's paths
    /// before the API runs. Ingress codes carry no response headers.
    /// </summary>
    public static IngressRejection Rejection(string code, string correlationId)
    {
        var failure = Ingress(code);
        return new()
        {
            Status = failure.Status, ContentType = "application/json; charset=utf-8",
            Body = JsonSerializer.SerializeToUtf8Bytes(Body(failure.Code, failure.Message, correlationId, failure.Retry, failure.Candidates), ApiJson.Options)
        };
    }

    private sealed record Description
    {
        public required string Code { get; init; }
        public required string Message { get; init; }
        public required int Status { get; init; }
        public int? Retry { get; init; }
        public IReadOnlyList<string>? Candidates { get; init; }
    }

    private static Description Describe(FailureCode code, IReadOnlyList<string>? candidates) => new()
    {
        Code = code.PublicName(), Status = code.HttpStatus(), Retry = code.RetryAfterSeconds(),
        Candidates = code is FailureCode.AmbiguousRepository or FailureCode.RepositoryNotFound ? candidates ?? [] : null,
        Message = code switch
        {
            FailureCode.Unauthenticated => "A valid API credential is required.",
            FailureCode.PermissionDenied => "Current access does not permit this operation.",
            FailureCode.InvalidArgument => "The request contains an invalid value.",
            FailureCode.ContinuationExpired => "The continuation has expired. Start a new request.",
            FailureCode.NotFound or FailureCode.ConversationDeleted => "The requested resource is unavailable.",
            FailureCode.RepositoryNotFound => "No repository with this name is available.",
            FailureCode.AmbiguousRepository => "Several repositories have this name; use a canonical name.",
            FailureCode.Conflict => "The request conflicts with current state.",
            FailureCode.RevisionChanged => "The resource changed after it was read. Read it again before changing it.",
            FailureCode.AlreadyExists => "Another resource already has this name.",
            FailureCode.ResourceExhausted => "The operation exceeds available capacity.",
            FailureCode.Unavailable => "The operation is temporarily unavailable.",
            FailureCode.DeadlineExceeded => "The operation deadline was exceeded.",
            FailureCode.NetworkNotAllowed => "This network is not allowed for this workspace.",
            FailureCode.FailedPrecondition => "The installation's configuration does not allow this operation.",
            _ => "The operation failed."
        }
    };

    private static Description Ingress(string code) => code switch
    {
        HttpsRequired => new() { Code = code, Message = "HTTPS is required.", Status = 400 },
        _ => Describe(Enum.GetValues<FailureCode>().FirstOrDefault(x => x.PublicName() == code), null)
    };

    private static ApiFailure Body(string code, string message, string correlationId, int? retry, IReadOnlyList<string>? candidates,
        string? scope = null, ApiSpendingLimit? limit = null) =>
        new() { Code = code, Message = message, CorrelationId = correlationId, RetryAfterSeconds = retry, Candidates = candidates, Scope = scope, Limit = limit };

    /// <summary>A channel-only failure: <c>missing_scope</c> naming its scope, or a typed AI conflict, with its spending limit when one blocked it.</summary>
    internal static IResult Typed(HttpContext http, string code, string message, int status, string? scope = null, ApiSpendingLimit? limit = null) =>
        Write(http, code, message, status, null, null, scope, limit);

    private static IResult Write(HttpContext http, string code, string message, int status, int? retry, IReadOnlyList<string>? candidates,
        string? scope = null, ApiSpendingLimit? limit = null)
    {
        if (status == 401 && !http.Response.Headers.ContainsKey("WWW-Authenticate"))
            http.Response.Headers.WWWAuthenticate = http.Request.Headers.Authorization.Count > 0 ? "Bearer error=\"invalid_token\"" : "Bearer";
        if (retry is { } seconds) http.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Results.Json(Body(code, message, http.TraceIdentifier, retry, candidates, scope, limit), ApiJson.Options, statusCode: status);
    }

    internal static IApplicationBuilder UsePublicApi(this IApplicationBuilder app) => app.UseWhen(
        http => http.Request.Path.StartsWithSegments("/api/v1"), branch =>
    {
        // An admission failure names its code; other statuses map to the closest code.
        branch.UseStatusCodePages(context => Failure(context.HttpContext, context.HttpContext.Features.Get<ChannelAdmissionFailure>()?.Code
            ?? context.HttpContext.Response.StatusCode switch
        {
            401 => FailureCode.Unauthenticated, 403 => FailureCode.PermissionDenied, 404 => FailureCode.NotFound, 409 => FailureCode.Conflict,
            410 => FailureCode.ContinuationExpired, 429 => FailureCode.ResourceExhausted, 503 => FailureCode.Unavailable,
            504 => FailureCode.DeadlineExceeded, 400 or 405 or 413 or 415 => FailureCode.InvalidArgument, _ => FailureCode.Internal
        }, context.HttpContext.Response.StatusCode).ExecuteAsync(context.HttpContext));
        branch.Use(async (http, next) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers["X-Content-Type-Options"] = "nosniff";
            if (http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } body)
                body.MaxRequestBodySize = ApiEndpoints.MaximumRequestBytes;
            try { await next(http); }
            catch (OperationFailure failure) when (!http.Response.HasStarted)
            { await Failure(http, failure.Code, candidates: failure.Candidates).ExecuteAsync(http); }
            catch (System.Text.Json.JsonException) when (!http.Response.HasStarted)
            { await Failure(http, FailureCode.InvalidArgument).ExecuteAsync(http); }
            catch (BadHttpRequestException failure) when (!http.Response.HasStarted)
            { await Failure(http, FailureCode.InvalidArgument, failure.StatusCode).ExecuteAsync(http); }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
            { http.Abort(); }
            catch (Exception) when (!http.Response.HasStarted)
            { await Failure(http, FailureCode.Internal).ExecuteAsync(http); }
        });
    });
}
