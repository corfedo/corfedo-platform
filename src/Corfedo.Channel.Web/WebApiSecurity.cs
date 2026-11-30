using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Hosting;
using Corfedo.Contracts.Identity;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Web;

internal static class WebApiSecurity
{
    internal const string CsrfCookie = "__Host-corfedo-csrf";
    internal const string CsrfHeader = "X-Corfedo-CSRF";

    internal static SessionReference Session(HttpContext context) => new()
    {
        ActorId = AuthenticationIdentity.Identifier(context.User, AuthenticationIdentity.ActorClaim),
        SessionId = AuthenticationIdentity.Identifier(context.User, AuthenticationIdentity.SessionClaim),
        ConnectionId = AuthenticationIdentity.Identifier(context.User, AuthenticationIdentity.ConnectionClaim)
    };

    /// <summary>The workspace of the request host; host resolution admits Web API requests only on a canonical workspace host.</summary>
    internal static Guid Workspace(HttpContext context) =>
        context.Features.Get<RequestHost>() is { Kind: RequestHostKind.Workspace, TenantId: { } tenant } ? tenant
            : throw new OperationFailure(FailureCode.NotFound, "The workspace is not available.");

    /// <summary>The origin ingress recorded for the request.</summary>
    internal static RequestOrigin Origin(HttpContext context) =>
        context.Features.Get<RequestOrigin>() ?? throw new InvalidOperationException("Public requests receive their origin at ingress.");

    /// <summary>A sign-in Web starts, returning to <paramref name="returnPath"/>; the issuer completes it with Browser as the origin.</summary>
    internal static AuthenticationProperties SignIn(string returnPath)
    {
        var properties = new AuthenticationProperties { RedirectUri = returnPath };
        properties.Items[SignInSchemes.FlowProperty] = SignInSchemes.Flow(InvocationChannel.Browser);
        return properties;
    }

    /// <summary>The authority channel admission set for the request; the endpoint carries a <see cref="ChannelAdmission"/> label.</summary>
    internal static InvocationAuthority Authority(HttpContext context) => context.Features.Get<InvocationAuthority>()
        ?? throw new InvalidOperationException("The endpoint carries no channel admission label.");

    /// <summary>The setup session channel admission admitted for the request; the endpoint carries a setup <see cref="ChannelAdmission"/> label.</summary>
    internal static SetupCredential SetupCredential(HttpContext context) => context.Features.Get<SetupCredential>()
        ?? throw new InvalidOperationException("The endpoint carries no setup admission label.");

    internal static async ValueTask<object?> Filter(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        try
        {
            if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
                await context.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context);
            return await next(invocation);
        }
        catch (AntiforgeryValidationException) { return Failure("antiforgery_failed", "Refresh the session before submitting this request.", 400); }
        catch (OperationFailure error) { return Failure(context, error); }
    }

    internal static IResult Failure(HttpContext context, OperationFailure error)
    {
        if (error.Code.RetryAfterSeconds() is { } seconds)
            context.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Failure(context, error.Code, error.Message);
    }

    /// <summary>
    /// The failure body; a refused network carries the address Corfedo sees, so the person can give it to their administrator.
    /// </summary>
    internal static IResult Failure(HttpContext context, FailureCode code, string message) => Results.Json(new BrowserFailure
    {
        Error = code.PublicName(), Message = Message(code, message),
        Address = code == FailureCode.NetworkNotAllowed && context.Features.Get<RequestOrigin>()?.NetworkAddress is { } address
            ? (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString() : null
    }, statusCode: code.HttpStatus());

    /// <summary>The browser message of a failure: a standard message for internal, unavailable and deadline failures, otherwise its own.</summary>
    internal static string Message(FailureCode code, string message) => code switch
    {
        FailureCode.Internal => "The operation failed.",
        FailureCode.Unavailable => "The service is temporarily unavailable. Please try again.",
        FailureCode.DeadlineExceeded => "The operation took too long. Please try again.",
        _ => message
    };

    internal static IResult Failure(FailureCode code, string message) => Failure(code.PublicName(), message, code.HttpStatus());

    internal static IResult Failure(string code, string message, int status) =>
        Results.Json(new BrowserFailure { Error = code, Message = message }, statusCode: status);
}
