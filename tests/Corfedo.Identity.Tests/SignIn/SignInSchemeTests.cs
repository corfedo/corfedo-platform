using System.Net;
using System.Text.Json;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Changes;
using Corfedo.Identity.Sessions;
using Corfedo.Identity.SignIn;
using System.Runtime.CompilerServices;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Testing.Processes;
using Corfedo.Testing.Transport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ChangeKind = Corfedo.Data.Entities.System.ChangeKind;

namespace Corfedo.Identity.Tests.SignIn;

/// <summary>Connection schemes resolved from stored revisions: reloads without restart and test sign-ins through the one callback URL.</summary>
[Trait("Category", "Integration")]
public sealed class SignInSchemeTests
{
    private const string Slug = "team";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_rotated_client_secret_is_used_by_every_replica_without_restart_and_keeps_sessions()
    {
        await using var f = await CreateAsync(new());
        using (var first = await f.CompleteAsync(await BeginAsync(f), secondReplica: true)) Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        f.Provider.ClientSecret = "rotated-secret";
        await using (var db = f.SystemDb())
        {
            var connection = await db.SignInConnections.IgnoreQueryFilters().SingleAsync(Ct);
            (await db.SignInConnectionRevisions.IgnoreQueryFilters().SingleAsync(Ct)).SecretId = f.AddSecret(db, "rotated-secret");
            connection.Revision++;
            ChangeFeed.Record(db, ChangeKind.ConnectionConfiguration, connection.TenantId, connection.ConnectionId, connection.Revision);
            await db.SaveChangesAsync(Ct);
        }
        // The old secret no longer redeems codes; both replicas pick up the new one from the change feed.
        await Eventual.UntilAsync(async () =>
        {
            using var completed = await f.CompleteAsync(await BeginAsync(f), secondReplica: true);
            return completed.StatusCode == HttpStatusCode.Redirect;
        }, "the rotated secret");
        await Eventual.UntilAsync(async () =>
        {
            using var completed = await f.CompleteAsync(await BeginAsync(f));
            return completed.StatusCode == HttpStatusCode.Redirect;
        }, "the rotated secret on the first replica");
        // Rotation is not an identity migration: the first session is still admitted.
        await using var check = f.SystemDb();
        var session = (await check.AuthenticationSessions.OrderBy(x => x.CreatedAt).ToListAsync(Ct))[0];
        Assert.NotNull(await f.First.Application.Services.GetRequiredService<AuthenticationSessions>().RequireTenantSessionAsync(
            new() { ActorId = session.ActorId, SessionId = session.SessionId, ConnectionId = session.ConnectionId }, f.TenantId, null, Ct));
    }

    [Fact]
    public async Task A_test_sign_in_records_the_candidate_result_creates_no_session_and_a_forged_marker_fails()
    {
        var tester = new StrongBox<SessionReference>();
        await using var f = await CreateAsync(tester);
        // The issuer records a test sign-in as the admitted session that started it.
        using (var signedIn = await f.CompleteAsync(await BeginAsync(f))) Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
        await using (var db = f.SystemDb())
        {
            var started = await db.AuthenticationSessions.SingleAsync(Ct);
            tester.Value = new() { ActorId = started.ActorId, SessionId = started.SessionId, ConnectionId = started.ConnectionId };
            // A sign-in proves the identity; the test sign-in below proves it again.
            var identity = await db.ExternalIdentities.SingleAsync(Ct);
            Assert.NotNull(identity.VerifiedAt);
            identity.VerifiedAt = null;
            await db.SaveChangesAsync(Ct);
        }
        f.IssuerInvocations.Clear();
        await using (var db = f.SystemDb())
        {
            var connection = await db.SignInConnections.IgnoreQueryFilters().SingleAsync(Ct);
            var working = await db.SignInConnectionRevisions.IgnoreQueryFilters().AsNoTracking().SingleAsync(Ct);
            db.SignInConnectionRevisions.Add(new()
            {
                TenantId = working.TenantId, ConnectionId = working.ConnectionId, Revision = 2, Issuer = working.Issuer, ClientId = working.ClientId,
                SecretId = working.SecretId, DisplayNameClaim = "email", CreatedAt = DateTimeOffset.UtcNow,
                AdmissionConditions = [new() { Claim = "email", Kind = SignInConditionKind.Equals, Value = "user@example.test" }]
            });
            connection.CandidateRevision = 2;
            connection.LastConfigurationRevision = 2;
            connection.Revision++;
            ChangeFeed.Record(db, ChangeKind.ConnectionConfiguration, connection.TenantId, connection.ConnectionId, connection.Revision);
            await db.SaveChangesAsync(Ct);
        }
        OidcCallback test = null!;
        // The candidate scheme exists once the replica's connection snapshot follows the change.
        await Eventual.UntilAsync(async () =>
        {
            try { test = await BeginAsync(f, "/test-login"); }
            catch (InvalidOperationException) { return false; }
            return true;
        }, "the candidate scheme");
        Assert.StartsWith("test.", test.Fields["state"]);
        // Without the marker the state reaches the working scheme, which cannot unprotect it.
        using (var stripped = await f.CompleteAsync(test with { Fields = new Dictionary<string, string>(test.Fields) { ["state"] = test.Fields["state"]["test.".Length..] } }))
            Assert.Equal(SignInFailure.Failed, OidcTestWorkspace.FailureReason(stripped));
        var signIn = await BeginAsync(f);
        using (var marked = await f.CompleteAsync(signIn with { Fields = new Dictionary<string, string>(signIn.Fields) { ["state"] = "test." + signIn.Fields["state"] } }))
            Assert.Equal(SignInFailure.Failed, OidcTestWorkspace.FailureReason(marked));
        Assert.Empty(TestResults(f));

        using var completed = await f.CompleteAsync(test, secondReplica: true);
        Assert.Equal(HttpStatusCode.Redirect, completed.StatusCode);
        Assert.Equal("/tested", completed.Headers.Location!.ToString());
        Assert.False(completed.Headers.TryGetValues("Set-Cookie", out var cookies) && cookies.Any(x => x.StartsWith("__Host-corfedo=", StringComparison.Ordinal)));
        var (recorded, authority) = Assert.Single(TestResults(f));
        var result = (RecordSignInTestRequest)recorded;
        Assert.Equal((f.ConnectionId, 2L, f.TenantId, f.Provider.Subject, "user@example.test", true, tester.Value.ActorId, tester.Value.SessionId),
            (result.ConnectionId, result.CandidateRevision, authority.TenantId, result.Subject, result.DisplayName, result.Admitted, authority.ActorId,
                authority.ContinuityId));
        Assert.Equal((InvocationChannel.Issuer, InvocationChannel.Browser), (authority.Provenance.Channel, authority.Provenance.Origin));
        await using var check = f.SystemDb();
        Assert.Equal(tester.Value.SessionId, Assert.Single(await check.AuthenticationSessions.ToListAsync(Ct)).SessionId);
        Assert.NotNull((await check.ExternalIdentities.SingleAsync(Ct)).VerifiedAt);
    }

    [Fact]
    public async Task A_directory_proof_verifies_through_the_working_revision_for_the_browser_session_that_started_it()
    {
        var tester = new StrongBox<SessionReference>();
        await using var f = await CreateAsync(tester);
        using (var signedIn = await f.CompleteAsync(await BeginAsync(f))) Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
        await using (var db = f.SystemDb())
        {
            var started = await db.AuthenticationSessions.SingleAsync(Ct);
            tester.Value = new() { ActorId = started.ActorId, SessionId = started.SessionId, ConnectionId = started.ConnectionId };
        }
        f.IssuerInvocations.Clear();
        // A browser session verifies through the working revision only to prove a directory.
        var unproven = await BeginAsync(f, "/verify-login");
        Assert.StartsWith("verify.", unproven.Fields["state"]);
        using (var refused = await f.CompleteAsync(unproven)) Assert.Equal(SignInFailure.Failed, OidcTestWorkspace.FailureReason(refused));
        Assert.DoesNotContain(f.IssuerInvocations, x => x.Operation is RecordScimProofRequest or RecordSignInTestRequest);

        using var proved = await f.CompleteAsync(await BeginAsync(f, "/prove-login"));
        Assert.Equal(HttpStatusCode.Redirect, proved.StatusCode);
        Assert.Equal("/proved", proved.Headers.Location!.ToString());
        var (recorded, authority) = Assert.Single(f.IssuerInvocations, x => x.Operation is RecordScimProofRequest);
        var proof = (RecordScimProofRequest)recorded;
        Assert.Equal((ProvedDirectory, f.ConnectionId, 1L, f.Provider.Subject, tester.Value.ActorId, tester.Value.SessionId),
            (proof.DirectoryId, proof.ConnectionId, proof.Revision, proof.Subject, authority.ActorId, authority.ContinuityId));
        await using var check = f.SystemDb();
        Assert.Single(await check.AuthenticationSessions.ToListAsync(Ct));
    }

    private static readonly Guid ProvedDirectory = Guid.NewGuid();

    private static IEnumerable<(object Operation, InvocationAuthority Authority)> TestResults(OidcTestWorkspace f) =>
        f.IssuerInvocations.Where(x => x.Operation is RecordSignInTestRequest);

    // The test sign-in endpoint starts the candidate revision's scheme as the session in tester.
    private static Task<OidcTestWorkspace> CreateAsync(StrongBox<SessionReference> tester) => OidcTestWorkspace.CreateAsync(
        endpoints: (routes, workspace) =>
        {
            routes.MapGet("/test-login", () =>
            {
                var properties = OidcAuthentication.ChallengeProperties("/tested", InvocationChannel.Browser);
                properties.Items[SignInSchemes.TesterProperty] = JsonSerializer.Serialize(tester.Value);
                properties.Items[SignInSchemes.TestRevisionProperty] = "2";
                return Results.Challenge(properties, [SignInSchemes.Test(workspace.ConnectionId)]);
            });
            routes.MapGet("/verify-login", () => Verify(workspace, tester.Value!, null));
            routes.MapGet("/prove-login", () => Verify(workspace, tester.Value!, ProvedDirectory));
        },
        prepareAsync: async workspace =>
        {
            await using var db = workspace.SystemDb();
            db.Tenants.Add(new() { TenantId = workspace.TenantId, Name = "Team", Slug = Slug });
            db.TenantSlugs.Add(new() { Slug = Slug, TenantId = workspace.TenantId, CreatedAt = DateTimeOffset.UtcNow });
            db.TenantAccessStates.Add(new() { TenantId = workspace.TenantId });
            await db.SaveChangesAsync();
        });

    // A verification sign-in through the working revision as the session in tester, proving the directory when one is given.
    private static IResult Verify(OidcTestWorkspace workspace, SessionReference tester, Guid? directory)
    {
        var properties = OidcAuthentication.ChallengeProperties("/proved", InvocationChannel.Browser);
        properties.Items[SignInSchemes.TesterProperty] = JsonSerializer.Serialize(tester);
        properties.Items[SignInSchemes.TestRevisionProperty] = "1";
        if (directory is { } proved) properties.Items[SignInSchemes.ProofProperty] = proved.ToString("N");
        return Results.Challenge(properties, [SignInSchemes.Verify(workspace.ConnectionId)]);
    }

    private static Uri Address(HttpsTestServer server, string path) => new($"https://{Slug}.{WorkspaceHostRouting.BaseDomain}:{server.Address.Port}{path}");

    private static Task<OidcCallback> BeginAsync(OidcTestWorkspace f, string path = "/login") => f.BeginAsync(Address(f.First, path).AbsoluteUri);
}
