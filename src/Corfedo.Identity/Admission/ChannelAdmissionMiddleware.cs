using Corfedo.Contracts.Execution;
using Corfedo.Identity.OAuth.Validation;
using Corfedo.Runtime.Execution;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Validation.AspNetCore;

namespace Corfedo.Identity.Admission;

/// <summary>
/// Admits requests whose endpoint carries a <see cref="ChannelAdmission"/> label before the handler runs, and sets the
/// <see cref="InvocationAuthority"/> feature. A failure sets <see cref="ChannelAdmissionFailure"/> with its code and message, and the
/// code's status without a body; the channel's error stage writes the body in its format. An unauthenticated request is challenged through
/// the label's scheme or, on Api and Mcp, the token validation scheme, with the label's scopes and any DPoP challenge in
/// <c>WWW-Authenticate</c>; on other channels it gets a plain 401. An <see cref="ChannelAdmission.Optional"/> label lets an unauthenticated
/// request continue without an authority.
/// </summary>
/// <remarks>Runs after routing, host resolution and authentication, so the matched endpoint and the request host are known.</remarks>
internal sealed class ChannelAdmissionMiddleware(RequestDelegate next, Func<HttpContext, string, Task>? httpsFailure)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<ChannelAdmission>() is not { } label)
        {
            await next(context);
            return;
        }
        // Rejected, not redirected: a redirect would send the credential over the plaintext hop first. The effective scheme is the one
        // trusted forwarding applied.
        if (!context.Request.IsHttps)
        {
            await OAuthIngress.RejectPlainHttpAsync(context, httpsFailure);
            return;
        }
        // Client credentials are evaluated as tenant-free identity operations with explicit predicates.
        var identity = label.Channel is InvocationChannel.Api or InvocationChannel.Mcp;
        if (identity) IdentityOperationScope.Begin(context.RequestServices);
        var admission = context.RequestServices.GetKeyedService<IChannelAdmission>(ChannelAdmissions.Key(label.Channel, label.Credential))
            ?? throw new InvalidOperationException($"No admission is registered for the {label.Channel} channel with the {label.Credential} credential.");
        ChannelAdmissionFailure? failure = null;
        try
        {
            context.Features.Set(await admission.AdmitAsync(context, label.Channel));
        }
        catch (OperationFailure error) when (error.Code == FailureCode.Unauthenticated && label.Optional)
        {
            // The handler runs anonymously, without an authority.
        }
        catch (OperationFailure error) when (error.Code == FailureCode.Unauthenticated)
        {
            await ChallengeAsync(context, label);
            failure = new() { Code = error.Code, Message = error.Message };
        }
        catch (OperationFailure error)
        {
            failure = new() { Code = error.Code, Message = error.Message };
        }
        catch (Npgsql.NpgsqlException error) when (error.IsTransient)
        {
            failure = TemporarilyUnavailable;
        }
        catch (InvalidOperationException error) when (error.InnerException is Npgsql.NpgsqlException { IsTransient: true })
        {
            failure = TemporarilyUnavailable;
        }
        if (failure is not null)
        {
            Fail(context, failure);
            return;
        }
        try
        {
            await next(context);
        }
        catch (Exception error) when (identity && !context.Response.HasStarted
            && (error is Npgsql.NpgsqlException { IsTransient: true } || error is InvalidOperationException { InnerException: Npgsql.NpgsqlException { IsTransient: true } }))
        {
            Unavailable(context);
        }
    }

    // A label's scheme, or the token validation scheme on Api and Mcp, challenges; a DPoP failure replaces the challenge, otherwise the
    // label's scopes name the initial scope. Other labels answer 401 without a challenge and their channel writes the body.
    private static async Task ChallengeAsync(HttpContext context, ChannelAdmission label)
    {
        var token = label.Channel is InvocationChannel.Api or InvocationChannel.Mcp;
        if (label.ChallengeScheme is null && !token)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        var presented = context.Request.Headers.Authorization.Count > 0;
        var properties = new AuthenticationProperties();
        if (presented && label.ChallengeScheme is null)
            properties.Items[OpenIddictValidationAspNetCoreConstants.Properties.Error] = "invalid_token";
        await context.ChallengeAsync(label.ChallengeScheme ?? OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme, properties);
        if (!token) return;
        if (context.Features.Get<DpopAdmissionFailure>() is { } dpop)
        {
            context.Response.Headers.WWWAuthenticate = dpop.Challenge;
            return;
        }
        if (label.ChallengeScopes is { Count: > 0 } scopes) context.Response.Headers.WWWAuthenticate += $", scope=\"{string.Join(' ', scopes)}\"";
        if (presented && label.ChallengeScheme is not null) context.Response.Headers.WWWAuthenticate += ", error=\"invalid_token\"";
    }

    private static readonly ChannelAdmissionFailure TemporarilyUnavailable =
        new() { Code = FailureCode.Unavailable, Message = "The service is temporarily unavailable. Please try again." };

    private static void Fail(HttpContext context, ChannelAdmissionFailure failure)
    {
        context.Features.Set(failure);
        // The challenge has set the status of an unauthenticated request.
        if (failure.Code == FailureCode.Unavailable) Unavailable(context);
        else if (failure.Code != FailureCode.Unauthenticated) context.Response.StatusCode = failure.Code.HttpStatus();
    }

    private static void Unavailable(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.Headers.RetryAfter = "1";
    }
}
