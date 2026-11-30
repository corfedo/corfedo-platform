using System.Net;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Identity;
using Corfedo.Identity.SignIn;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Transport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Identity.Tests.SignIn.Completion;

/// <summary>
/// The issuer completes every sign-in and admits the new session through its own Gateway client on the Issuer channel, with the flow that
/// started the sign-in as the origin, over mutual TLS to a remote Gateway that trusts the issuer's certificate.
/// </summary>
[Trait("Category", "Integration")]
public sealed class IssuerAdmissionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Slug = "team";

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task An_unknown_user_becomes_an_active_member_before_the_callback_redirects(bool authorizationPage)
    {
        var (first, second) = authorizationPage ? ("/authorize-login", "/login") : ("/login", "/authorize-login");
        AccessTransport gateway = null!;
        // Sign-in runs on the host of the workspace that admits the provider's connection.
        await using var fixture = await OidcTestWorkspace.CreateAsync(issuerGateway: _ => gateway.Remote, endpoints: (routes, workspace) =>
        {
            // The authorization page starts sign-ins with the Issuer flow; a sign-in without a flow is never started by the platform.
            routes.MapGet("/authorize-login", () => Results.Challenge(OidcAuthentication.ChallengeProperties("/me", InvocationChannel.Issuer),
                [SignInSchemes.Working(workspace.ConnectionId)]));
            routes.MapGet("/unstamped-login", () => Results.Challenge(new AuthenticationProperties { RedirectUri = "/me" },
                [SignInSchemes.Working(workspace.ConnectionId)]));
        }, prepareAsync: async workspace =>
        {
            await using var db = workspace.SystemDb();
            db.Tenants.Add(new() { TenantId = workspace.TenantId, Name = "Team", Slug = Slug });
            db.TenantSlugs.Add(new() { Slug = Slug, TenantId = workspace.TenantId, CreatedAt = DateTimeOffset.UtcNow });
            db.TenantAccessStates.Add(new() { TenantId = workspace.TenantId });
            db.Installations.Add(new() { DefaultTenantId = workspace.TenantId, SingleTenant = false, SetupCompletedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            // The Gateway runs before the replicas, whose startup checks resolve their Gateway client.
            gateway = await AccessTransport.StartAsync(workspace.Database, TestOperations.Register, channel: InvocationChannel.Issuer);
        });
        await using var transport = gateway;

        // A sign-in without a flow fails before a session exists.
        using (var unstamped = await fixture.CompleteAsync(await fixture.BeginAsync(Address(fixture.First, "/unstamped-login").AbsoluteUri)))
            Assert.Equal(SignInFailure.Failed, OidcTestWorkspace.FailureReason(unstamped));
        Assert.Empty(await AuditAsync(fixture));

        await SignInAsync(fixture, first);
        var actor = await MembershipAsync(fixture, MembershipState.Active);
        var revision = await RevisionAsync(fixture);
        Assert.Equal(["membership.admitted", "session.created"], await AuditAsync(fixture));
        // The issuer invoked admission; the origin is the flow that started the sign-in.
        Assert.Equal((AuditChannel.Issuer, authorizationPage ? AuditChannel.Issuer : AuditChannel.Browser), await AdmissionAsync(fixture));

        // Signing in again, through the other flow, confirms the membership without another change.
        await SignInAsync(fixture, second);
        Assert.Equal(actor, await MembershipAsync(fixture, MembershipState.Active));
        Assert.Equal(revision, await RevisionAsync(fixture));

        // A suspended member signs in and stays suspended.
        await using (var db = fixture.SystemDb())
        {
            (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.TenantId, Ct)).State = MembershipState.Suspended;
            await db.SaveChangesAsync(Ct);
        }
        await SignInAsync(fixture);
        Assert.Equal(actor, await MembershipAsync(fixture, MembershipState.Suspended));
        // Every sign-in creates a session in the workspace; only the first admits.
        Assert.Equal(["membership.admitted", "session.created", "session.created", "session.created"], await AuditAsync(fixture));
        await using var check = fixture.SystemDb();
        Assert.Equal(3, await check.AuthenticationSessions.IgnoreQueryFilters().CountAsync(x => x.ActorId == actor, Ct));
    }

    [Fact]
    public async Task Each_sign_in_places_the_member_in_exactly_the_claims_groups_its_groups_claim_names()
    {
        AccessTransport gateway = null!;
        await using var fixture = await OidcTestWorkspace.CreateAsync(issuerGateway: _ => new LocalGateway(gateway.Destination, Workloads.Caller(PlatformRole.Issuer)!),
            prepareAsync: async workspace =>
            {
                await using var db = workspace.SystemDb();
                db.Tenants.Add(new() { TenantId = workspace.TenantId, Name = "Team", Slug = Slug });
                db.TenantSlugs.Add(new() { Slug = Slug, TenantId = workspace.TenantId, CreatedAt = DateTimeOffset.UtcNow });
                db.TenantAccessStates.Add(new() { TenantId = workspace.TenantId });
                db.Installations.Add(new() { DefaultTenantId = workspace.TenantId, SingleTenant = false, SetupCompletedAt = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync();
                gateway = await AccessTransport.StartAsync(workspace.Database, TestOperations.Register, channel: InvocationChannel.Issuer);
            });
        await using var transport = gateway;
        Guid visitors = Guid.NewGuid(), engineering = Guid.NewGuid();
        await using (var db = fixture.SystemDb())
        {
            await db.SignInConnectionRevisions.IgnoreQueryFilters().Where(x => x.ConnectionId == fixture.ConnectionId)
                .ExecuteUpdateAsync(x => x.SetProperty(revision => revision.GroupsClaim, "groups").SetProperty(revision => revision.GroupsClaimAbsent, SignInGroupsAbsence.Error), Ct);
            db.Groups.AddRange(
                new Group { GroupId = visitors, TenantId = fixture.TenantId, Name = "AI visitors", SourceKind = GroupSourceKind.SignInClaims, SourceConnectionId = fixture.ConnectionId },
                new Group { GroupId = engineering, TenantId = fixture.TenantId, Name = "Engineering", SourceKind = GroupSourceKind.SignInClaims, SourceConnectionId = fixture.ConnectionId });
            await db.SaveChangesAsync(Ct);
            db.GroupClaimValues.AddRange(new GroupClaimValue { TenantId = fixture.TenantId, GroupId = visitors, ClaimValue = "ai-visitors" },
                new GroupClaimValue { TenantId = fixture.TenantId, GroupId = engineering, ClaimValue = "engineering" });
            await db.SaveChangesAsync(Ct);
        }

        // A new member joins the groups whose values the token carries; the session keeps only mapped values.
        fixture.Provider.Claims["groups"] = new[] { "ai-visitors", "unmapped" };
        await SignInAsync(fixture);
        var actor = await MembershipAsync(fixture, MembershipState.Active);
        Assert.Equal([visitors], await GroupsAsync(fixture, actor));
        await using (var db = fixture.SystemDb())
            Assert.Equal(["ai-visitors"], (await db.AuthenticationSessions.IgnoreQueryFilters().SingleAsync(x => x.ActorId == actor, Ct)).GroupClaimValues!);
        // A confirmed member moves between groups, and an empty list leaves them all.
        fixture.Provider.Claims["groups"] = new[] { "engineering" };
        await SignInAsync(fixture);
        Assert.Equal([engineering], await GroupsAsync(fixture, actor));
        fixture.Provider.Claims["groups"] = Array.Empty<string>();
        await SignInAsync(fixture);
        Assert.Empty(await GroupsAsync(fixture, actor));
        Assert.Equal(["group.member.added", "group.member.added", "group.member.removed", "group.member.removed", "membership.admitted"],
            (await AuditAsync(fixture)).Where(x => x != "session.created"));

        // A claim the connection cannot read fails the sign-in without a session, and memberships stay as they were.
        fixture.Provider.Claims.Clear();
        fixture.Provider.Claims["hasgroups"] = true;
        using (var overage = await fixture.CompleteAsync(await fixture.BeginAsync(Address(fixture.First, "/login").AbsoluteUri)))
            Assert.Equal(SignInFailure.Groups, OidcTestWorkspace.FailureReason(overage));
        fixture.Provider.Claims.Clear();
        using (var missing = await fixture.CompleteAsync(await fixture.BeginAsync(Address(fixture.First, "/login").AbsoluteUri)))
            Assert.Equal(SignInFailure.Groups, OidcTestWorkspace.FailureReason(missing));
        await using var check = fixture.SystemDb();
        Assert.Equal(3, await check.AuthenticationSessions.IgnoreQueryFilters().CountAsync(x => x.ActorId == actor, Ct));
    }

    private static async Task<List<Guid>> GroupsAsync(OidcTestWorkspace fixture, Guid actor)
    {
        await using var db = fixture.SystemDb();
        return await db.GroupMembers.IgnoreQueryFilters().Where(x => x.ActorId == actor).Select(x => x.GroupId).ToListAsync(Ct);
    }

    private static async Task SignInAsync(OidcTestWorkspace fixture, string path = "/login")
    {
        using var response = await fixture.CompleteAsync(await fixture.BeginAsync(Address(fixture.First, path).AbsoluteUri));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/me", response.Headers.Location!.ToString());
    }

    private static Uri Address(HttpsTestServer server, string path) => new($"https://{Slug}.{WorkspaceHostRouting.BaseDomain}:{server.Address.Port}{path}");

    private static async Task<Guid> MembershipAsync(OidcTestWorkspace fixture, MembershipState state)
    {
        await using var db = fixture.SystemDb();
        var member = await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.TenantId, Ct);
        Assert.Equal((MembershipRole.Member, state, (DateTimeOffset?)null), (member.Role, member.State, member.RemovedAt));
        return member.ActorId;
    }

    private static async Task<long> RevisionAsync(OidcTestWorkspace fixture)
    {
        await using var db = fixture.SystemDb();
        return (await db.TenantAccessStates.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.TenantId, Ct)).Revision;
    }

    private static async Task<(AuditChannel?, AuditChannel?)> AdmissionAsync(OidcTestWorkspace fixture)
    {
        await using var db = fixture.SystemDb();
        var admitted = await db.AuditEvents.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.TenantId && x.Action == "membership.admitted", Ct);
        return (admitted.Channel, admitted.Origin);
    }

    private static async Task<List<string>> AuditAsync(OidcTestWorkspace fixture)
    {
        await using var db = fixture.SystemDb();
        return await db.AuditEvents.IgnoreQueryFilters().Where(x => x.TenantId == fixture.TenantId).Select(x => x.Action).OrderBy(x => x).ToListAsync(Ct);
    }
}
