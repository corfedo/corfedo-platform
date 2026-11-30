using Corfedo.Testing.Identity;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Entities.Identity;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.Tests.Sessions;

[Trait("Category", "Integration")]
public sealed class BrowserContextTests
{
    [Fact]
    public async Task Context_lists_the_actors_memberships_by_name_and_only_on_the_sessions_workspace()
    {
        await using var f = await IdentityFixture.CreateAsync();
        await using (var db = f.SystemDb())
        {
            (await db.Installations.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).SingleTenant = false;
            var unrelated = Guid.NewGuid();
            db.Tenants.Add(new() { TenantId = unrelated, Name = "Unrelated", Slug = "unrelated" });
            db.Memberships.Add(new() { TenantId = unrelated, ActorId = f.OtherActor });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await using var host = await AuthenticationTestHost.StartAsync(f.Database);
        var context = await host.Sessions.GetBrowserContextAsync(Reference(f), f.Tenant, TestContext.Current.CancellationToken);
        Assert.NotNull(context);
        Assert.False(context.SingleTenant);
        Assert.Equal([f.Tenant, f.OtherTenant], context.Workspaces.Select(x => x.TenantId));
        Assert.Equal(["tenant-a", "tenant-b"], context.Workspaces.Select(x => x.Slug));
        // The session belongs to its own workspace's host only.
        Assert.Null(await host.Sessions.GetBrowserContextAsync(Reference(f), f.OtherTenant, TestContext.Current.CancellationToken));
        // A workspace without an allowed connection on this issuer is still listed: the browser signs in there on its own host.
        await using (var db = f.TenantDb(f.OtherTenant))
        {
            db.TenantSignInConnections.RemoveRange(await db.TenantSignInConnections.ToListAsync(TestContext.Current.CancellationToken));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var current = await host.Sessions.GetBrowserContextAsync(Reference(f), f.Tenant, TestContext.Current.CancellationToken);
        Assert.Equal([f.Tenant, f.OtherTenant], current!.Workspaces.Select(x => x.TenantId));
    }

    [Fact]
    public async Task Single_tenant_context_hides_other_memberships_and_suspension_removes_the_workspace()
    {
        await using var f = await IdentityFixture.CreateAsync();
        await using (var db = f.SystemDb())
        {
            (await db.Installations.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).SingleTenant = true;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await using var host = await AuthenticationTestHost.StartAsync(f.Database);
        var context = await host.Sessions.GetBrowserContextAsync(Reference(f), f.Tenant, TestContext.Current.CancellationToken);
        Assert.True(context!.SingleTenant);
        Assert.Equal(f.Tenant, Assert.Single(context.Workspaces).TenantId);
        await using (var db = f.TenantDb())
        {
            (await db.Memberships.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State = MembershipState.Suspended;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var suspended = (await host.Sessions.GetBrowserContextAsync(Reference(f), f.Tenant, TestContext.Current.CancellationToken))!;
        Assert.Equal((0, MemberStanding.Suspended), (suspended.Workspaces.Count, suspended.Standing));
    }

    [Fact]
    public async Task Context_reports_a_member_that_the_managing_directory_deactivated_and_then_deleted()
    {
        await using var f = await IdentityFixture.CreateAsync();
        await using var host = await AuthenticationTestHost.StartAsync(f.Database);
        Assert.Equal(MemberStanding.Active, (await host.Sessions.GetBrowserContextAsync(Reference(f), f.Tenant, TestContext.Current.CancellationToken))!.Standing);
        await using (var db = f.SystemDb())
        {
            var (directory, now) = (Guid.NewGuid(), DateTimeOffset.UtcNow);
            db.ScimDirectories.Add(new()
            {
                TenantId = f.Tenant, DirectoryId = directory, ConnectionId = f.Connection, Preset = SignInTemplate.Okta, State = ScimDirectoryState.Syncing,
                Issuer = IdentityFixture.Issuer, SubjectMapping = SignInSubjectMapping.Subject, CreatedAt = now, CreatedByActorId = f.Actor, ProvenAt = now,
                ProvenByActorId = f.Actor, ProvenIdentityRevision = 1, ProvenUserId = Guid.NewGuid()
            });
            db.ScimDirectoryUsers.Add(new()
            {
                TenantId = f.Tenant, DirectoryId = directory, UserId = Guid.NewGuid(), UserName = "member", UserNameKey = "member", ExternalId = "member",
                Subject = "member", ActorId = f.Actor, Active = false, CreatedAt = now, UpdatedAt = now
            });
            (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == f.Tenant && x.ActorId == f.Actor, TestContext.Current.CancellationToken))
                .SourceDirectoryId = directory;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        // The workspace switcher lists only workspaces the member can use.
        var deactivated = (await host.Sessions.GetBrowserContextAsync(Reference(f), f.Tenant, TestContext.Current.CancellationToken))!;
        Assert.Equal(MemberStanding.DirectoryDeactivated, deactivated.Standing);
        Assert.DoesNotContain(deactivated.Workspaces, x => x.TenantId == f.Tenant);
        // The directory deleted the user and removed the membership: the readmission barrier keeps the person out.
        await using (var db = f.SystemDb())
        {
            var now = DateTimeOffset.UtcNow;
            (await db.ScimDirectoryUsers.IgnoreQueryFilters().SingleAsync(x => x.ActorId == f.Actor, TestContext.Current.CancellationToken)).DeletedAt = now;
            (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == f.Tenant && x.ActorId == f.Actor, TestContext.Current.CancellationToken))
                .RemovedAt = now;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var removed = (await host.Sessions.GetBrowserContextAsync(Reference(f), f.Tenant, TestContext.Current.CancellationToken))!;
        Assert.Equal((MemberStanding.RemovedByDirectory, (string?)null), (removed.Standing, removed.DisplayName));
        // A removed member kept out by a local suspension, as after detachment, is suspended, as admission answers.
        await using (var db = f.SystemDb())
        {
            (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == f.Tenant && x.ActorId == f.Actor, TestContext.Current.CancellationToken))
                .State = MembershipState.Suspended;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        Assert.Equal(MemberStanding.Suspended, (await host.Sessions.GetBrowserContextAsync(Reference(f), f.Tenant, TestContext.Current.CancellationToken))!.Standing);
    }

    [Theory]
    [InlineData("revoked")] [InlineData("expired")] [InlineData("disabled")]
    [InlineData("connection")] [InlineData("forged")]
    public async Task Warm_context_cannot_survive_changed_or_forged_session_authority(string change)
    {
        await using var f = await IdentityFixture.CreateAsync();
        await using var host = await AuthenticationTestHost.StartAsync(f.Database);
        Assert.NotNull(await host.Sessions.GetBrowserContextAsync(Reference(f), f.Tenant, TestContext.Current.CancellationToken));
        await using (var db = f.SystemDb())
        {
            if (change == "revoked") (await db.AuthenticationSessions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).RevokedAt = DateTimeOffset.UtcNow;
            if (change == "expired") (await db.AuthenticationSessions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1);
            if (change == "disabled") (await db.Actors.SingleAsync(x => x.ActorId == f.Actor, cancellationToken: TestContext.Current.CancellationToken)).State = ActorState.Disabled;
            if (change == "connection") (await db.SignInConnections.IgnoreQueryFilters().SingleAsync(x => x.ConnectionId == f.Connection,
                cancellationToken: TestContext.Current.CancellationToken)).State = SignInConnectionState.Disabled;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var reference = change == "forged" ? Reference(f) with { ActorId = f.OtherActor } : Reference(f);
        Assert.Null(await host.Sessions.GetBrowserContextAsync(reference, f.Tenant, TestContext.Current.CancellationToken));
    }

    private static SessionReference Reference(IdentityFixture f) => new() { ActorId = f.Actor, SessionId = f.Session, ConnectionId = f.Connection };
}
