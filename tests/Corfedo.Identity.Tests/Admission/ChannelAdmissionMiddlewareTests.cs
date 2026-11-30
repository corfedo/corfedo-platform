using System.Security.Claims;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Hosting;
using Corfedo.Contracts.Identity;
using Corfedo.Identity.Admission;
using Corfedo.Identity.OAuth.Validation;
using Corfedo.Runtime.Execution;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Identity.Tests.Admission;

/// <summary>
/// <see cref="ChannelAdmissionMiddleware"/> invoked directly on a request whose endpoint carries a label, with an admission scripted per
/// request, a fake authentication service and a handler that records what it saw.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ChannelAdmissionMiddlewareTests
{
    private const string Scheme = "test-challenge";

    private static readonly InvocationAuthority Admitted = new()
    {
        ActorId = Guid.NewGuid(), TenantId = Guid.NewGuid(), ContinuityId = Guid.NewGuid(), Selection = ResourceSelection.All,
        Permissions = DelegatedPermissions.None, ValidUntil = DateTimeOffset.UtcNow.AddMinutes(5),
        Provenance = new() { Channel = InvocationChannel.Browser, Origin = InvocationChannel.Browser, CorrelationId = Guid.NewGuid() }
    };

    // Admits or fails as the request's X-Test-Outcome header says, counting the requests it saw.
    private sealed class ScriptedAdmission : IChannelAdmission
    {
        public int Calls;

        public Task<InvocationAuthority> AdmitAsync(HttpContext context, InvocationChannel channel)
        {
            Interlocked.Increment(ref Calls);
            return context.Request.Headers["X-Test-Outcome"].ToString() switch
            {
                "unauthenticated" => throw new OperationFailure(FailureCode.Unauthenticated, "No credential."),
                "dpop" => throw DpopFailure(context),
                "denied" => throw new OperationFailure(FailureCode.PermissionDenied, "Denied."),
                "unavailable" => throw new OperationFailure(FailureCode.Unavailable, "Unavailable."),
                "finder" => new BrowserSessionAdmission().AdmitAsync(context, channel),
                "transient" => throw new Npgsql.NpgsqlException("Connection lost.", new TimeoutException()),
                "wrapped" => throw new InvalidOperationException("Query failed.", new Npgsql.NpgsqlException("Connection lost.", new TimeoutException())),
                _ => Task.FromResult(Admitted with { Provenance = Admitted.Provenance with { Channel = channel, Origin = channel } })
            };
        }

        private static OperationFailure DpopFailure(HttpContext context)
        {
            context.Features.Set(new DpopAdmissionFailure { Error = "invalid_dpop_proof" });
            return new(FailureCode.Unauthenticated, "Invalid proof.");
        }
    }

    // Every scheme challenges with 401 and a fixed challenge, like the token validation and MCP schemes; the browser scheme authenticates a
    // current session.
    private sealed class FakeAuthentication : IAuthenticationService
    {
        public List<string?> Challenged { get; } = [];

        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) => Task.FromResult(scheme == AuthenticationIdentity.BrowserScheme
            ? AuthenticateResult.Success(new(AuthenticationIdentity.Principal(new() { ActorId = Guid.NewGuid(), SessionId = Guid.NewGuid(), ConnectionId = Guid.NewGuid() },
                scheme), scheme))
            : AuthenticateResult.NoResult());

        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
        {
            Challenged.Add(scheme);
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate = "Bearer resource_metadata=\"/meta\"";
            return Task.CompletedTask;
        }

        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => throw new NotSupportedException();
        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties) => throw new NotSupportedException();
        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => throw new NotSupportedException();
    }

    // The request's services: the scripted admission for the default credential of every channel and the setup session admission, the
    // request's invocation context and the fake authentication.
    private sealed class RequestServices(ScriptedAdmission admission, FakeAuthentication authentication) : IServiceProvider, IKeyedServiceProvider
    {
        private readonly InvocationContext _invocation = new();
        private readonly SetupSessionAdmission _setup = new();

        public object? GetService(Type serviceType) => serviceType == typeof(InvocationContext) ? _invocation
            : serviceType == typeof(IAuthenticationService) ? authentication : null;

        public object? GetKeyedService(Type serviceType, object? serviceKey)
        {
            if (serviceType != typeof(IChannelAdmission)) return null;
            foreach (var channel in new[] { InvocationChannel.Api, InvocationChannel.Mcp, InvocationChannel.Browser })
                if (Equals(serviceKey, ChannelAdmissions.Key(channel, ChannelCredential.Default))) return admission;
            return Equals(serviceKey, ChannelAdmissions.Key(InvocationChannel.Browser, ChannelCredential.Setup)) ? _setup : null;
        }

        public object GetRequiredKeyedService(Type serviceType, object? serviceKey) =>
            GetKeyedService(serviceType, serviceKey) ?? throw new InvalidOperationException($"No {serviceType.Name} for {serviceKey}.");
    }

    private sealed class Request
    {
        public required DefaultHttpContext Context { get; init; }
        public bool HandlerRan { get; set; }
        public string? HttpsFailure { get; set; }
        public bool IdentityBound { get; set; }
        public InvocationAuthority? Authority { get; set; }
        public HttpResponse Response => Context.Response;
        public ChannelAdmissionFailure? Failure => Context.Features.Get<ChannelAdmissionFailure>();
    }

    private sealed record Run(ScriptedAdmission Admission, FakeAuthentication Authentication);

    private static Run New() => new(new(), new());

    // Invokes the middleware for a request to an endpoint labelled with label (or none) that the handler completes, or fails as fails says.
    private static async Task<Request> InvokeAsync(Run run, ChannelAdmission? label, string? outcome = null, bool https = true, string? authorization = null,
        RequestHost? host = null, Exception? fails = null)
    {
        var context = new DefaultHttpContext { RequestServices = new RequestServices(run.Admission, run.Authentication) };
        context.Request.Scheme = https ? "https" : "http";
        if (outcome is not null) context.Request.Headers["X-Test-Outcome"] = outcome;
        if (authorization is not null) context.Request.Headers.Authorization = authorization;
        if (host is not null) context.Features.Set(host);
        var request = new Request { Context = context };
        RequestDelegate handler = http =>
        {
            request.HandlerRan = true;
            request.Authority = http.Features.Get<InvocationAuthority>();
            request.IdentityBound = IdentityScopeBound(http);
            if (fails is not null) throw fails;
            return Task.CompletedTask;
        };
        context.SetEndpoint(new Endpoint(handler, label is null ? EndpointMetadataCollection.Empty : new EndpointMetadataCollection(label), "probe"));
        var middleware = new ChannelAdmissionMiddleware(handler, (_, code) =>
        {
            request.HttpsFailure = code;
            return Task.CompletedTask;
        });
        await middleware.InvokeAsync(context);
        return request;
    }

    // The identity operation scope binds once per request; a second bind fails.
    private static bool IdentityScopeBound(HttpContext http)
    {
        try { IdentityOperationScope.Begin(http.RequestServices); return false; }
        catch (InvalidOperationException) { return true; }
    }

    private static readonly ChannelAdmission Browser = new() { Channel = InvocationChannel.Browser };
    private static readonly ChannelAdmission Api = new() { Channel = InvocationChannel.Api };

    [Fact]
    public async Task A_labelled_endpoint_runs_with_the_admitted_authority_and_an_unlabelled_one_is_not_admitted()
    {
        var run = New();
        var labelled = await InvokeAsync(run, Browser);
        Assert.True(labelled.HandlerRan);
        Assert.Equal(InvocationChannel.Browser, labelled.Authority!.Provenance.Channel);
        Assert.False(labelled.IdentityBound);
        Assert.Equal(1, run.Admission.Calls);
        var api = await InvokeAsync(run, Api);
        Assert.Equal(InvocationChannel.Api, api.Authority!.Provenance.Channel);
        Assert.True(api.IdentityBound);
        var open = await InvokeAsync(run, null, outcome: "denied", https: false);
        Assert.True(open.HandlerRan);
        Assert.Null(open.Authority);
        Assert.Equal(2, run.Admission.Calls);
        // A label without a registered admission for its pair is a composition error, not an anonymous request.
        await Assert.ThrowsAsync<InvalidOperationException>(() => InvokeAsync(run, new ChannelAdmission { Channel = InvocationChannel.Api, Credential = ChannelCredential.Setup }));
    }

    [Fact]
    public async Task A_labelled_endpoint_over_plain_http_is_rejected_before_admission_with_the_ingress_body()
    {
        var run = New();
        var plain = await InvokeAsync(run, Api, https: false, authorization: "Bearer token");
        Assert.Equal(StatusCodes.Status400BadRequest, plain.Response.StatusCode);
        Assert.Equal("no-store", plain.Response.Headers.CacheControl.ToString());
        Assert.Equal("https_required", plain.HttpsFailure);
        Assert.False(plain.HandlerRan);
        Assert.Equal(0, run.Admission.Calls);
    }

    [Theory]
    [InlineData("denied", StatusCodes.Status403Forbidden, FailureCode.PermissionDenied, "Denied.")]
    [InlineData("unavailable", StatusCodes.Status503ServiceUnavailable, FailureCode.Unavailable, "Unavailable.")]
    [InlineData("transient", StatusCodes.Status503ServiceUnavailable, FailureCode.Unavailable, "The service is temporarily unavailable. Please try again.")]
    [InlineData("wrapped", StatusCodes.Status503ServiceUnavailable, FailureCode.Unavailable, "The service is temporarily unavailable. Please try again.")]
    [InlineData("finder", StatusCodes.Status404NotFound, FailureCode.NotFound, "The workspace is not available.")]
    public async Task Admission_failures_set_the_status_and_the_failure_feature(string outcome, int status, FailureCode code, string message)
    {
        var failed = await InvokeAsync(New(), Browser, outcome, host: new RequestHost { Kind = RequestHostKind.Finder, Origin = new("https://corfedo.test/") });
        Assert.Equal(status, failed.Response.StatusCode);
        Assert.Equal((code, message), (failed.Failure!.Code, failed.Failure.Message));
        Assert.Equal(status == StatusCodes.Status503ServiceUnavailable ? "1" : "", failed.Response.Headers.RetryAfter.ToString());
        Assert.False(failed.HandlerRan);
    }

    [Fact]
    public async Task Unauthenticated_requests_are_challenged_by_the_label_scheme_with_its_scopes_and_the_dpop_challenge()
    {
        var run = New();
        var challenged = new ChannelAdmission { Channel = InvocationChannel.Mcp, ChallengeScheme = Scheme, ChallengeScopes = ["scope:a", "scope:b"] };
        var anonymous = await InvokeAsync(run, challenged, "unauthenticated");
        Assert.Equal(StatusCodes.Status401Unauthorized, anonymous.Response.StatusCode);
        Assert.Equal("Bearer resource_metadata=\"/meta\", scope=\"scope:a scope:b\"", anonymous.Response.Headers.WWWAuthenticate.ToString());
        Assert.Equal(FailureCode.Unauthenticated, anonymous.Failure!.Code);
        var presented = await InvokeAsync(run, challenged, "unauthenticated", authorization: "Bearer token");
        Assert.Equal("Bearer resource_metadata=\"/meta\", scope=\"scope:a scope:b\", error=\"invalid_token\"", presented.Response.Headers.WWWAuthenticate.ToString());
        var dpop = await InvokeAsync(run, challenged, "dpop", authorization: "DPoP token");
        Assert.Equal(StatusCodes.Status401Unauthorized, dpop.Response.StatusCode);
        Assert.Equal("DPoP algs=\"ES256\", error=\"invalid_dpop_proof\"", dpop.Response.Headers.WWWAuthenticate.ToString());
        Assert.Equal([Scheme, Scheme, Scheme], run.Authentication.Challenged);
    }

    [Fact]
    public async Task A_transient_database_failure_after_client_admission_answers_unavailable()
    {
        var failed = await InvokeAsync(New(), Api, fails: new Npgsql.NpgsqlException("Connection lost.", new TimeoutException()));
        Assert.True(failed.HandlerRan);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, failed.Response.StatusCode);
        Assert.Equal("1", failed.Response.Headers.RetryAfter.ToString());
    }

    [Fact]
    public async Task Unauthenticated_browser_requests_get_a_plain_401_without_a_challenge()
    {
        var run = New();
        var session = await InvokeAsync(run, Browser, "unauthenticated", authorization: "Bearer token");
        Assert.Equal(StatusCodes.Status401Unauthorized, session.Response.StatusCode);
        Assert.Equal(0, session.Response.Headers.WWWAuthenticate.Count);
        Assert.Equal(FailureCode.Unauthenticated, session.Failure!.Code);
        // The setup session admission finds no setup cookie.
        var setup = await InvokeAsync(run, new ChannelAdmission { Channel = InvocationChannel.Browser, Credential = ChannelCredential.Setup });
        Assert.Equal(StatusCodes.Status401Unauthorized, setup.Response.StatusCode);
        Assert.Equal(0, setup.Response.Headers.WWWAuthenticate.Count);
        Assert.Equal(FailureCode.Unauthenticated, setup.Failure!.Code);
        Assert.Empty(run.Authentication.Challenged);
    }

    [Fact]
    public async Task An_optional_label_runs_anonymously_without_a_credential_and_fails_on_other_admission_failures()
    {
        var run = New();
        var optional = new ChannelAdmission { Channel = InvocationChannel.Browser, Optional = true };
        var anonymous = await InvokeAsync(run, optional, "unauthenticated");
        Assert.True(anonymous.HandlerRan);
        Assert.Null(anonymous.Authority);
        var admitted = await InvokeAsync(run, optional);
        Assert.Equal(InvocationChannel.Browser, admitted.Authority!.Provenance.Channel);
        var transient = await InvokeAsync(run, optional, "transient");
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, transient.Response.StatusCode);
        Assert.Equal("1", transient.Response.Headers.RetryAfter.ToString());
        Assert.Equal(FailureCode.Unavailable, transient.Failure!.Code);
        Assert.Equal(3, run.Admission.Calls);
    }
}
