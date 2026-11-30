using Corfedo.Testing.Identity;
using Corfedo.Testing.Processes;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Identity.Sessions;
using Corfedo.Identity.SignIn;
using Corfedo.Testing.Transport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Identity.Tests.SignIn;

[Trait("Category", "Integration")]
public sealed class OidcMiddlewareTests
{
    private const string Slug = "team";

    // Sign-in runs on the host of a workspace that admits the provider's connection.
    private static Task<OidcTestWorkspace> CreateAsync() => OidcTestWorkspace.CreateAsync(prepareAsync: async workspace =>
    {
        await using var db = workspace.SystemDb();
        db.Tenants.Add(new() { TenantId = workspace.TenantId, Name = "Team", Slug = Slug });
        db.TenantSlugs.Add(new() { Slug = Slug, TenantId = workspace.TenantId, CreatedAt = DateTimeOffset.UtcNow });
        db.TenantAccessStates.Add(new() { TenantId = workspace.TenantId });
        await db.SaveChangesAsync();
    });

    private static Uri Address(HttpsTestServer server, string path) => new($"https://{Slug}.{WorkspaceHostRouting.BaseDomain}:{server.Address.Port}{path}");

    private static Task<OidcCallback> BeginAsync(OidcTestWorkspace f, string path = "/login") => f.BeginAsync(Address(f.First, path).AbsoluteUri);

    [Fact]
    public async Task Code_PKCE_and_cookie_session_work_across_two_replicas_and_revoke_without_affinity()
    {
        await using var f = await CreateAsync();
        using var anonymous = await f.Browser.GetAsync(Address(f.First, "/me"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Null(anonymous.Headers.Location);
        var callback = await BeginAsync(f);
        using var completed = await f.CompleteAsync(callback, secondReplica: true);
        Assert.Equal(HttpStatusCode.Redirect, completed.StatusCode);
        Assert.Equal("/me", completed.Headers.Location!.ToString());
        Assert.Equal(1, f.Provider.RedeemedCodes);
        var cookies = string.Join(';', completed.Headers.GetValues("Set-Cookie"));
        Assert.Contains("__Host-corfedo=", cookies);
        Assert.Contains("secure", cookies, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", cookies, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("test-access-token", cookies);
        using var first = await f.Browser.GetAsync(Address(f.First, "/me"), TestContext.Current.CancellationToken);
        using var second = await f.Browser.GetAsync(Address(f.Second, "/me"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var body = await first.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: TestContext.Current.CancellationToken);
        var reference = new SessionReference { ActorId = body.GetProperty("actor").GetGuid(), SessionId = body.GetProperty("session").GetGuid(), ConnectionId = body.GetProperty("connection").GetGuid() };
        Assert.Equal(f.ConnectionId, reference.ConnectionId);
        // The completed sign-in is admitted once, through the issuer's Gateway client on the Issuer channel with the flow that started it.
        var (admission, authority) = Assert.Single(f.IssuerInvocations);
        Assert.IsType<Corfedo.Contracts.Access.AdmitMembershipRequest>(admission);
        Assert.Equal((reference.ActorId, reference.SessionId, f.TenantId, InvocationChannel.Issuer, InvocationChannel.Browser),
            (authority.ActorId, authority.ContinuityId, authority.TenantId, authority.Provenance.Channel, authority.Provenance.Origin));
        await f.Second.Application.Services.GetRequiredService<AuthenticationSessions>().RevokeAsync(reference, new() { CorrelationId = Guid.NewGuid() }, TestContext.Current.CancellationToken);
        // The warm replica drops the revoked session once its change feed applies the announcement.
        await Eventual.UntilAsync(async () =>
        {
            using var revoked = await f.Browser.GetAsync(Address(f.First, "/me"), TestContext.Current.CancellationToken);
            return revoked.StatusCode == HttpStatusCode.Unauthorized;
        }, "the revocation on the warm replica");
        await using var db = f.SystemDb();
        Assert.Single(await db.ExternalIdentities.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(await db.AuthenticationSessions.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await db.Memberships.IgnoreQueryFilters([CorfedoQueryFilters.TenantIsolation]).ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Verified_upstream_authentication_evidence_is_stored_and_never_invented()
    {
        await using var f = await CreateAsync();
        var authenticated = DateTimeOffset.UtcNow.AddMinutes(-3);
        f.Provider.AuthTime = authenticated; f.Provider.Acr = "urn:example:mfa"; f.Provider.Amr = ["pwd", "otp", "pwd"];
        using var withEvidence = await f.CompleteAsync(await BeginAsync(f));
        Assert.Equal(HttpStatusCode.Redirect, withEvidence.StatusCode);
        f.Provider.AuthTime = null; f.Provider.Acr = null; f.Provider.Amr = [];
        using var without = await f.CompleteAsync(await BeginAsync(f));
        Assert.Equal(HttpStatusCode.Redirect, without.StatusCode);
        await using var db = f.SystemDb();
        var sessions = await db.AuthenticationSessions.OrderBy(x => x.CreatedAt).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, sessions.Count);
        Assert.Equal(authenticated.ToUnixTimeSeconds(), sessions[0].UpstreamAuthenticatedAt!.Value.ToUnixTimeSeconds());
        Assert.Equal("urn:example:mfa", sessions[0].UpstreamAcr);
        Assert.Equal(["pwd", "otp"], sessions[0].UpstreamAmr);
        // Local login completion time is not evidence of upstream authentication.
        Assert.Null(sessions[1].UpstreamAuthenticatedAt);
        Assert.Null(sessions[1].UpstreamAcr);
        Assert.Empty(sessions[1].UpstreamAmr);
    }

    [Fact]
    public async Task A_fresh_authentication_request_sends_max_age_and_requires_the_provider_to_supply_auth_time()
    {
        await using var f = await CreateAsync();
        f.Provider.AuthTime = DateTimeOffset.UtcNow.AddSeconds(-20);
        using var withEvidence = await f.CompleteAsync(await BeginAsync(f, "/fresh"));
        Assert.Equal("60", f.Provider.LastMaxAge);
        Assert.Equal(HttpStatusCode.Redirect, withEvidence.StatusCode);
        f.Provider.AuthTime = null;
        using var missing = await f.CompleteAsync(await BeginAsync(f, "/fresh"));
        Assert.Equal(SignInFailure.Failed, OidcTestWorkspace.FailureReason(missing));
        Assert.Equal("/me?signin=failed", missing.Headers.Location!.OriginalString);
        await using var db = f.SystemDb();
        Assert.Single(await db.AuthenticationSessions.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(OidcFault.WrongNonce)]
    [InlineData(OidcFault.WrongIssuer)]
    [InlineData(OidcFault.WrongAudience)]
    [InlineData(OidcFault.Expired)]
    public async Task Invalid_protocol_response_creates_no_actor_identity_or_session(OidcFault fault)
    {
        await using var f = await CreateAsync();
        f.Provider.Fault = fault;
        using var completed = await f.CompleteAsync(await BeginAsync(f));
        Assert.Equal(SignInFailure.Failed, OidcTestWorkspace.FailureReason(completed));
        await using var db = f.SystemDb();
        Assert.Empty(await db.Actors.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await db.ExternalIdentities.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await db.AuthenticationSessions.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await db.BrowserTickets.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_provider_error_returns_to_the_started_page_as_refused_without_redeeming_a_code()
    {
        await using var f = await CreateAsync();
        var callback = await BeginAsync(f);
        using var refused = await f.CompleteAsync(callback with
        {
            Fields = new Dictionary<string, string> { ["state"] = callback.Fields["state"], ["error"] = "access_denied" }
        });
        Assert.Equal(SignInFailure.Refused, OidcTestWorkspace.FailureReason(refused));
        Assert.Equal("/me?signin=refused", refused.Headers.Location!.OriginalString);
        Assert.Equal(0, f.Provider.RedeemedCodes);
        await using var db = f.SystemDb();
        Assert.Empty(await db.AuthenticationSessions.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Disabled_connection_during_authentication_cannot_commit_a_session()
    {
        await using var f = await CreateAsync();
        var callback = await BeginAsync(f);
        await using (var db = f.SystemDb())
        {
            (await db.SignInConnections.IgnoreQueryFilters().SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State =
                Corfedo.Data.Entities.Identity.SignInConnectionState.Disabled;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        using var completed = await f.CompleteAsync(callback);
        Assert.Equal(SignInFailure.Failed, OidcTestWorkspace.FailureReason(completed));
        await using var check = f.SystemDb();
        Assert.Empty(await check.AuthenticationSessions.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Mismatched_discovery_issuer_is_rejected_before_authorization_redirect()
    {
        await using var f = await CreateAsync();
        f.Provider.Fault = OidcFault.WrongMetadata;
        using var challenge = await f.Browser.GetAsync(Address(f.First, "/login"), TestContext.Current.CancellationToken);
        Assert.Equal(SignInFailure.Unavailable, OidcTestWorkspace.FailureReason(challenge));
        Assert.Equal(0, f.Provider.RedeemedCodes);
    }

    [Fact]
    public async Task Missing_correlation_and_replayed_callback_cannot_create_a_session()
    {
        await using var f = await CreateAsync();
        var callback = await BeginAsync(f);
        using var stranger = f.NewBrowser();
        using var rejected = await stranger.PostAsync(callback.Address, new FormUrlEncodedContent(callback.Fields), TestContext.Current.CancellationToken);
        Assert.Equal(SignInFailure.Failed, OidcTestWorkspace.FailureReason(rejected));
        Assert.Equal(0, f.Provider.RedeemedCodes);
        using var first = await f.CompleteAsync(callback);
        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        using var replay = await f.CompleteAsync(callback, secondReplica: true);
        Assert.Equal(SignInFailure.Failed, OidcTestWorkspace.FailureReason(replay));
        Assert.Equal(1, f.Provider.RedeemedCodes);
        await using var db = f.SystemDb();
        Assert.Single(await db.AuthenticationSessions.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("https://evil.example")]
    [InlineData("//evil.example")]
    [InlineData("/\\evil.example")]
    [InlineData("/\r\nevil")]
    public void Challenge_rejects_nonlocal_or_ambiguous_return_paths(string path) =>
        Assert.Throws<ArgumentException>(() => OidcAuthentication.ChallengeProperties(path, InvocationChannel.Browser));

    [Theory]
    [InlineData(InvocationChannel.Api)] [InlineData(InvocationChannel.Mcp)] [InlineData(InvocationChannel.Unspecified)]
    public void Only_Web_and_the_issuer_start_sign_ins(InvocationChannel flow) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => OidcAuthentication.ChallengeProperties("/", flow));
}
